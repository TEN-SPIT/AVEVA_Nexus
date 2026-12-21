"""Forwarding of PML work to Nexus. Every rule (what may run, what may be written, where files may go)
lives in Nexus; this module only builds requests and hands Nexus' answers back, refusals included.

- `run_with_log` sends a script to POST /api/PML/Run with `log: true`: Nexus captures what E3D prints
  (output of `$P`, the real error text) and returns it as `Log`.
- `claims_pending` asks the session which elements it still holds claimed (used by stop_e3d; not a guard).
- `save_work`, `save`, `delete` and `listing` forward to the Work and Sandbox routes.
"""

import nexus_client
from mcp.server.mcpserver.exceptions import ToolError

NOT_CAPTURED = "(not captured: this Nexus returned no log)"

NO_GUARD = "This Nexus has no write guard (old DLL): update the Nexus DLL before running PML or saving."

_GUARD_OK: set[str] = set()   # base URLs already seen with a guard (only a POSITIVE answer is cached)


def _ensure_guard() -> None:
    """Refuse to forward PML or saves to a Nexus without the write guard. The guard shows itself by the
    `GuardLocked` key of GET /api/Session/Info. Checked once per Nexus URL; a failed check is not cached."""
    url = nexus_client.base_url()
    if url in _GUARD_OK:
        return
    info = nexus_client.call("GET", "/api/Session/Info")
    if not isinstance(info, dict) or "GuardLocked" not in info:
        raise ToolError(NO_GUARD)
    _GUARD_OK.add(url)


ensure_guard = _ensure_guard   # the tests replace this name; the real check stays in _ensure_guard


def run_with_log(script: str, variables: list[str] | None = None) -> dict:
    """Run a PML script through Nexus and return {Ok, Errors, Values, Log} (+ Warnings, Violations when Nexus sends them)."""
    ensure_guard()
    body = {"script": script, "log": True}
    if variables is not None:
        body["return"] = variables
    data = nexus_client.call("POST", "/api/PML/Run", body=body) or {}
    errors = list(data.get("Errors") or [])
    log = data.get("Log")
    result = {
        "Ok": data.get("Ok", not errors),
        "Errors": errors,
        "Values": data.get("Values") or {},
        "Log": NOT_CAPTURED if log is None else log,
    }
    for key in ("Warnings", "Violations"):
        if data.get(key):
            result[key] = data[key]
    return result


def _read_only_from_the_start(url: str | None) -> bool:
    """True only if Nexus says it is read-only and `GuardLocked` is false. GuardLocked means "read-only
    while claims may remain" (a writable run or a violation happened and no save released the claims
    since; acknowledging, panic or a manual switch do not clear it). An unreadable or unclear answer
    means False."""
    try:
        with nexus_client.override_url(url):
            info = nexus_client.call("GET", "/api/Session/Info")
    except ToolError:
        return False
    return isinstance(info, dict) and info.get("GuardLocked") is False


def claims_pending(port: int | None = None) -> list[str] | None:
    """Elements the session still holds claimed (on the Nexus of `port`, default the active one).

    [] if there are none, or if it cannot be asked because Nexus is not reachable or read-only
    (nothing can be claimed there; a read-only Nexus locked by a guard violation is UNKNOWN, see
    _read_only_from_the_start). None means UNKNOWN: Nexus answered but the log did not carry
    the answer, so the caller must not assume "no claims".
    """
    url = nexus_client.url_for_port(port) if port else None
    if port and url is None:
        return None   # remote Nexus: the port of a local project says nothing about which session this is
    try:
        with nexus_client.override_url(url):
            log = run_with_log("$P NXMARKclaims\nQ CLAIMLIST", None)["Log"]
    except nexus_client.NexusError as error:
        if error.unreachable:
            return []   # nothing is running: nothing is claimed
        if error.status == 403:
            return [] if _read_only_from_the_start(url) else None
        return None   # a timeout, a 500 or a lost connection: we do not know
    except ToolError:
        return None
    lines = [line.strip() for line in log.splitlines() if line.strip()]
    if "NXMARKclaims" not in lines:
        return None
    after = lines[lines.index("NXMARKclaims") + 1:]
    return [] if not after or after[0].lower() == "none" else after


def save_work(db: str) -> dict:
    ensure_guard()
    return nexus_client.call("POST", "/api/Work/Save", body={"db": db})


def save(kind: str, name: str, content: str) -> dict:
    ensure_guard()
    return nexus_client.call("POST", "/api/Sandbox/Save", body={"kind": kind, "name": name, "content": content})


def delete(kind: str, name: str) -> dict:
    ensure_guard()
    return nexus_client.call("POST", "/api/Sandbox/Delete", body={"kind": kind, "name": name})


def listing() -> dict:
    ensure_guard()
    return nexus_client.call("GET", "/api/Sandbox/List")
