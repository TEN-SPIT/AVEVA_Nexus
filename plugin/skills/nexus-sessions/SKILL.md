---
name: nexus-sessions
description: Pick and verify the AVEVA E3D session that Nexus tools act on. Use before the first Nexus call of a task, whenever the user names a project, MDB or module, when several E3D sessions are open, when a session is listed with enabled=false, when a Nexus call fails with "no session", "Nexus is off", "ambiguous session", a 503 or "Undefined reference", or when results look empty for elements that should exist.
---

# Nexus sessions

The Nexus Manager (`nexus`, MCP server `nexus`) knows every E3D process whose Nexus add-in registered with
it. Each session has its own port and a `sessionId`. You never talk to a port: you name a session and the
Manager forwards the call. Never assume `http://localhost:5001`; ports are chosen by the OS.

Tools: `list_sessions`, `use_session(session)`, `session_info(session?)`.
A `session` argument is a `sessionId`, a unique prefix of it, or `"<project>/<module>"` (e.g. `"DEMO/Design"`).

## Start of every task

1. `list_sessions` - see what is open. Each entry: sessionId, project, mdb, module, user, enabled, graphical,
   writable, port. `enabled: false` means Nexus is loaded in that E3D but **off** (see below).
2. Choose the session that matches the user's request (project + MDB + module). If more than one matches,
   ask the user which one; do not pick at random.
3. `use_session(session="DEMO/Design")` - makes it the default for later calls in this conversation.
4. `session_info` - confirm **module** and **MDB** before any work. Say them to the user in one line:
   "Working on DEMO, MDB /DEMO-PIPING, module Design, read-only."

```
list_sessions()
use_session(session="3f2a")            # unique prefix of the sessionId
session_info()                          # -> Project, Mdb, Module, User, E3dVersion, ReadOnly, GuardLocked
query_elements(type="SITE", session="DEMO/Paragon")   # one call against another session, default unchanged
```

## Check the module before concluding anything

E3D can stay in the **Monitor** module after a start (login finished, module never entered). In Monitor the
design and catalogue databases are not loaded: queries return empty, `describe_element` gives
"Element not found" and PML gives "Undefined reference".

- Before you report "this element does not exist", "this code is free" or "the zone is empty", check that
  `session_info().Module` is the module that owns that data (Design for design data, Paragon / Spec for
  catalogue and specs) and that `Mdb` is the one the user meant.
- If `Module` is `Monitor` or `null`, stop and tell the user: "E3D is still in Monitor; please enter
  Design (or Paragon) in that session." Do not retry the query in a loop.
- If the MDB is wrong, the same element can legitimately be missing. Say which MDB you looked in.

## When the wanted session is off (`enabled: false`)

Since the Manager window, E3D registers as soon as it opens, with Nexus **off**: it is listed, but has no port
and every call to it fails with "Nexus is off in session ...".

- Tell the user: "Nexus is off in <project> / <MDB> / <module>. Turn it on in the Manager window: run
  `nexus ui` and switch Nexus to Encendido for that session." Then wait for them and call `list_sessions` again.
- **Never try to turn it on yourself**: there is no tool for it, and do not look for a way around (no scripts,
  no editing the config, no `nexus` commands, no PML). The same holds for read-only / edit: only the person
  switches it in the Manager window.
- If another session of the same project is on, do not silently use it instead: say which one is on and ask.

## When the wanted session is missing

Phase 1 (now): the Manager cannot start or stop E3D.

- Ask the user to open E3D on the project/MDB/module they want. When the Manager is running, the add-in
  registers by itself within a few seconds of E3D loading (it retries every 10 s if the Manager started later),
  usually with Nexus off: then ask them to turn it on in the Manager window (`nexus ui`).
- Then call `list_sessions` again. If it is still missing: Nexus may not be loaded in that E3D (check the
  Nexus panel or macro there), or `NEXUS_AUTOSTART=0` is set.
- Do not ask for passwords, ports or tokens. Do not edit config files to "find" the session.
- `start_session` / `stop_session` arrive in phase 2. Do not call them; tell the user they are not available yet.

A session disappears when its E3D closes, when the add-in stops, or after 15 s without a heartbeat (E3D frozen
on a long command). If a session vanishes mid-task, call `list_sessions`, tell the user, and do not silently
switch to another session with the same project.

## Read-only and writes

- Sessions start read-only; `writable` / `ReadOnly` reflect what the person set in the Manager window (Modo
  Lectura / Edición) or in the Nexus panel of that E3D. Nothing you call can make a session writable; if a task
  needs edit mode, ask the person to switch it in the Manager window.
- The write tools (`run_pml`, `save_work`...) are refused on a read-only session. For editing, follow the
  `nexus-edit-safe` skill; for PML rules, `nexus-pml`.

## One busy session blocks its own calls

Each E3D runs one command at a time. A broad query on a session makes the next calls to the **same**
session wait or fail with 503 for up to a minute. Calls to other sessions are not affected. See the
`nexus-query` skill for keeping queries small; after a 503, wait and retry once, narrower.

## Checklist

- [ ] `list_sessions` called this task, session chosen by project + MDB + module
- [ ] The chosen session has `enabled: true`; if not, the user was asked to turn it on in `nexus ui`
- [ ] `session_info` module is not Monitor, MDB is the expected one
- [ ] Told the user which session you are reading
