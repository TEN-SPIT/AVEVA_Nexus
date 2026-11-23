"""The MCP holds no rules: PML, saving and sandbox calls are forwarded to Nexus and its refusals come back unchanged."""

import importlib

import pytest
from mcp.server.mcpserver.exceptions import ToolError

import nexus_client
import server
from nexus_client import NexusError


@pytest.fixture
def nexus(monkeypatch):
    """Fake nexus_client.call recording every request; `reply` is the next answer (value or exception)."""
    sent = []
    state = {"reply": {"Ok": True, "Errors": [], "Values": {}, "Log": ""}}

    def call(method, path, *, params=None, body=None):
        sent.append({"method": method, "path": path, "params": params, "body": body})
        if isinstance(state["reply"], Exception):
            raise state["reply"]
        return state["reply"]

    monkeypatch.setattr(nexus_client, "call", call)
    call.sent, call.state = sent, state
    return call


def test_run_pml_posts_to_pml_run_with_log_true_and_returns_nexus_data(nexus):
    nexus.state["reply"] = {"Ok": True, "Errors": [], "Values": {"a": 1}, "Log": "hi"}
    out = server.run_pml("CE /A", ["a"])
    assert nexus.sent == [{"method": "POST", "path": "/api/PML/Run", "params": None,
                           "body": {"script": "CE /A", "log": True, "return": ["a"]}}]
    assert out == {"Ok": True, "Errors": [], "Values": {"a": 1}, "Log": "hi"}


def test_run_pml_does_no_local_check(nexus):
    # SAVEWORK would have been refused by the old Python guard; now only Nexus decides.
    server.run_pml("SAVEWORK EQ/DESI/X")
    assert nexus.sent[0]["body"]["script"] == "SAVEWORK EQ/DESI/X"


def test_a_nexus_refusal_becomes_a_tool_error_with_the_same_message(nexus):
    message = "Nexus 403: Database 'EQ/DESI/X' is not open for writing (open it in the Nexus panel)."
    nexus.state["reply"] = NexusError(message, 403)
    with pytest.raises(ToolError) as caught:
        server.run_pml("CE /A")
    assert str(caught.value) == message


def test_save_work_posts_the_database_to_work_save(nexus):
    nexus.state["reply"] = {"saved": "PI/DESI/X", "claimsReleased": True}
    out = server.save_work("PI/DESI/X")
    assert nexus.sent == [{"method": "POST", "path": "/api/Work/Save", "params": None, "body": {"db": "PI/DESI/X"}}]
    assert out == {"saved": "PI/DESI/X", "claimsReleased": True}


def test_save_work_refusal_is_unchanged(nexus):
    nexus.state["reply"] = NexusError("Nexus 403: not allowed", 403)
    with pytest.raises(ToolError) as caught:
        server.save_work("PI/DESI/X")
    assert str(caught.value) == "Nexus 403: not allowed"


def test_sandbox_tools_post_to_the_sandbox_routes(nexus):
    server.save_pml("function", "mcpecho", "define function !!mcpecho()\nendfunction")
    server.delete_pml("function", "mcpecho")
    server.list_pml()
    assert [(r["method"], r["path"]) for r in nexus.sent] == [
        ("POST", "/api/Sandbox/Save"), ("POST", "/api/Sandbox/Delete"), ("GET", "/api/Sandbox/List")]
    assert nexus.sent[0]["body"] == {"kind": "function", "name": "mcpecho",
                                     "content": "define function !!mcpecho()\nendfunction"}
    assert nexus.sent[1]["body"] == {"kind": "function", "name": "mcpecho"}


def test_pml_eval_and_call_function_go_through_pml_run_with_log(nexus):
    nexus.state["reply"] = {"Ok": True, "Errors": [], "Values": {}, "Log": ""}
    server.pml_eval(["1 + 2"])
    server.call_pml_function("mcpecho", ["x"])
    paths = {r["path"] for r in nexus.sent}
    assert paths == {"/api/PML/Run"} and all(r["body"]["log"] is True for r in nexus.sent)


def test_the_helper_scripts_contain_nothing_nexus_refuses(nexus):
    # Nexus' scan refuses SAVEWORK, $M, $S, $!x as a command, file I/O, ALPHA LOG, DELETE of SITE/ZONE/WORLD...
    # The cleanup `!!x.delete()` is a method call, not a DELETE command, and has no `$!`.
    server.pml_eval(["1 + 2"])
    server.call_pml_function("mcpecho", ["x"])
    for request in nexus.sent:
        script = request["body"]["script"]
        assert "$!" not in script and "ALPHA" not in script.upper() and "SAVE" not in script.upper()


def test_write_guard_is_gone():
    with pytest.raises(ModuleNotFoundError):
        importlib.import_module("write_guard")
