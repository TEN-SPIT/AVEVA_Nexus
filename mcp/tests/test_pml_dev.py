"""pml_dev: PML runs and sandbox calls are forwarded to Nexus (no local rules), with Nexus simulated."""

import nexus_client
import pml_dev


def fake_nexus(monkeypatch, data=None):
    sent = []

    def call(method, path, **kwargs):
        sent.append((method, path, kwargs.get("body")))
        return data

    monkeypatch.setattr(nexus_client, "call", call)
    return sent


def test_script_is_sent_unchanged_with_log_true_and_the_log_is_returned(monkeypatch):
    sent = fake_nexus(monkeypatch, {"Ok": True, "Errors": [], "Values": {"x": 1}, "Log": "hello"})
    result = pml_dev.run_with_log("!!x = 1", ["x"])
    assert sent == [("POST", "/api/PML/Run", {"script": "!!x = 1", "log": True, "return": ["x"]})]
    assert result == {"Ok": True, "Errors": [], "Values": {"x": 1}, "Log": "hello"}


def test_no_variables_means_no_return_key(monkeypatch):
    sent = fake_nexus(monkeypatch, {"Ok": True, "Log": ""})
    pml_dev.run_with_log("$P hi", None)
    assert "return" not in sent[0][2]


def test_real_script_errors_are_kept(monkeypatch):
    fake_nexus(monkeypatch, {"Ok": False, "Errors": ["PML command failed: !b = 1 +"], "Log": "(47,62) CP: Incomplete command line"})
    result = pml_dev.run_with_log("!b = 1 +", None)
    assert result["Ok"] is False
    assert result["Errors"] == ["PML command failed: !b = 1 +"]
    assert "Incomplete command line" in result["Log"]


def test_missing_log_says_not_captured(monkeypatch):
    fake_nexus(monkeypatch, {"Ok": True, "Errors": [], "Values": {}})
    assert "not captured" in pml_dev.run_with_log("!!x = 1", None)["Log"]


def test_warnings_and_violations_are_passed_through_only_when_present(monkeypatch):
    fake_nexus(monkeypatch, {"Ok": True, "Log": "", "Warnings": ["parked at WORLD"], "Violations": [{"Db": "A/B/C"}]})
    result = pml_dev.run_with_log("x", None)
    assert result["Warnings"] == ["parked at WORLD"] and result["Violations"] == [{"Db": "A/B/C"}]
    fake_nexus(monkeypatch, {"Ok": True, "Log": "", "Warnings": [], "Violations": []})
    assert "Warnings" not in pml_dev.run_with_log("x", None)


def test_sandbox_calls_forward_to_the_sandbox_routes(monkeypatch):
    sent = fake_nexus(monkeypatch, {"ok": 1})
    pml_dev.save("function", "mcpecho", "src")
    pml_dev.delete("function", "mcpecho")
    pml_dev.listing()
    assert sent == [
        ("POST", "/api/Sandbox/Save", {"kind": "function", "name": "mcpecho", "content": "src"}),
        ("POST", "/api/Sandbox/Delete", {"kind": "function", "name": "mcpecho"}),
        ("GET", "/api/Sandbox/List", None),
    ]
