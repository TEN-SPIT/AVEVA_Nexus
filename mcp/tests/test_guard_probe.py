"""A new MCP must not fail open against an old Nexus DLL that has no write guard."""

import nexus_client
import ops
import pml_dev
import pytest
from mcp.server.mcpserver.exceptions import ToolError

@pytest.fixture(autouse=True)
def real_probe(monkeypatch):
    monkeypatch.setattr(pml_dev, "ensure_guard", pml_dev._ensure_guard)
    pml_dev._GUARD_OK.clear()
    yield
    pml_dev._GUARD_OK.clear()


def fake(monkeypatch, info):
    sent = []

    def call(method, path, **kwargs):
        sent.append((method, path))
        if path == "/api/Session/Info":
            return info
        return {"Ok": True, "Errors": [], "Values": {}, "Log": "", "saved": "x", "Path": "p", "Files": []}

    monkeypatch.setattr(nexus_client, "call", call)
    return sent


OLD = {"Project": "P", "ReadOnly": True}
NEW = {"Project": "P", "ReadOnly": True, "GuardLocked": False}

CALLS = {
    "run_pml": lambda: pml_dev.run_with_log("!!a = 1"),
    "pml_eval": lambda: ops.pml_eval(["1 + 2"]),
    "call_pml_function": lambda: ops.call_pml_function("mcpecho", []),
    "save_work": lambda: pml_dev.save_work("A/DESI"),
    "save_pml": lambda: pml_dev.save("function", "mcpx", "define function !!mcpx()\nendfunction"),
    "delete_pml": lambda: pml_dev.delete("function", "mcpx"),
    "list_pml": lambda: pml_dev.listing(),
}


@pytest.mark.parametrize("name", sorted(CALLS))
def test_old_nexus_without_guardlocked_is_refused_before_anything_else(monkeypatch, name):
    sent = fake(monkeypatch, OLD)
    with pytest.raises(ToolError, match="no write guard"):
        CALLS[name]()
    assert set(sent) == {("GET", "/api/Session/Info")}   # only probes; nothing else was sent


@pytest.mark.parametrize("name", sorted(CALLS))
def test_nexus_with_the_guard_passes(monkeypatch, name):
    sent = fake(monkeypatch, NEW)
    CALLS[name]()
    assert sent[0] == ("GET", "/api/Session/Info") and len(sent) > 1


def test_a_positive_check_is_cached_per_url_and_a_negative_one_is_not(monkeypatch):
    sent = fake(monkeypatch, NEW)
    pml_dev.run_with_log("!!a = 1")
    pml_dev.run_with_log("!!a = 2")
    assert sent.count(("GET", "/api/Session/Info")) == 1
    with nexus_client.override_url("http://other:5002"):
        pml_dev.run_with_log("!!a = 3")
    assert sent.count(("GET", "/api/Session/Info")) == 2

    pml_dev._GUARD_OK.clear()
    sent2 = fake(monkeypatch, OLD)
    for _ in range(2):
        with pytest.raises(ToolError):
            pml_dev.run_with_log("!!a = 1")
    assert sent2.count(("GET", "/api/Session/Info")) == 2   # re-checked after a failed check


def test_unreadable_info_is_refused_too(monkeypatch):
    fake(monkeypatch, None)
    with pytest.raises(ToolError, match="no write guard"):
        pml_dev.run_with_log("!!a = 1")


def test_read_only_query_tools_do_not_probe(monkeypatch):
    sent = fake(monkeypatch, OLD)
    nexus_client.call("GET", "/api/Element/AttributeList", params={"type": "PIPE"})
    assert ("GET", "/api/Session/Info") not in sent[:0] and len(sent) == 1
