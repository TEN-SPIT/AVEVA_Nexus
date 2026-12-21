---
name: nexus-sessions
description: Pick, verify, start and close the AVEVA E3D session that Nexus tools act on. Use before the first Nexus call of a task, whenever the user names a project, MDB or module, when the user asks to open or close an E3D session, when several E3D sessions are open, when a session is listed with enabled=false, when a Nexus call fails with "no session", "Nexus is off", "ambiguous session", "No E3D password is stored", a 503 or "Undefined reference", or when results look empty for elements that should exist.
---

# Nexus sessions

The Nexus Manager (`nexus`, MCP server `nexus`) knows every E3D process whose Nexus add-in registered with
it. Each session has its own port and a `sessionId`. You never talk to a port: you name a session and the
Manager forwards the call. Never assume `http://localhost:5001`; ports are chosen by the OS.

Tools: `list_sessions`, `use_session(session)`, `session_info(session?)`, and to open / close E3D:
`e3d_projects`, `start_session(project, mdb?, module?, graphical?)`, `stop_session(session)`.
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
- Do not `start_session` a second E3D just because the existing one is off: ask the person to turn it on, or ask
  whether they want a new session.

## When the wanted session is missing: start one

The Manager can open E3D itself for a configured project, with the login the person stored.

1. `list_sessions` first: if a session of that project / MDB / module is already there (even with Nexus off), use it
   or ask; do not open a second E3D the user did not ask for.
2. `e3d_projects` - the projects the Manager can start: `name` (what you pass), project code, mdb, module, user,
   and `login`: `stored` or `windows` (can start), `missing` (cannot yet, see below).
3. `start_session(project="<name>", mdb="/MDB"?, module="DESIGN"|"PARAGON"?, graphical=false)` - waits until E3D is
   in that module with Nexus on (it can take minutes; progress is reported), then returns the session and makes it
   the active one. Default is in the background (no window); `graphical=true` only when the user wants to see the
   E3D window. Tell the user what you are doing: "Opening DEMO, MDB /DEMO-PIPING, Design, read-only, in the background."
4. Then `session_info` as usual (module and MDB).

```
e3d_projects()
start_session(project="Car", mdb="/CAR-PIPING", module="DESIGN")   # -> {session:{id,...}, readOnly:true}
session_info()
```

Rules:

- **A started session is always read-only.** If the task needs edits, ask the person to switch it to Edición in
  the Manager window (`nexus ui`). There is no way to start it writable; do not look for one.
- **Never ask for a password, user or token in the chat**, and never put one in a tool argument. If
  `start_session` fails with "No E3D password is stored" (or `login` is `missing`), tell the user: "Store the E3D
  password once with `nexus login set <name>` in a terminal, or in the Manager window (Proyectos > Credenciales)."
  Then wait and try again. If the login is refused (outdated password), the same.
- If it fails because E3D stayed in another module (e.g. MONITOR), timed out, or exited, the launch was already
  stopped: report the reason and the end of the log it gives; do not retry in a loop (one retry at most, and only
  if the user agrees).
- The project must be in the Manager's config (`nexus project add`); do not edit config files yourself.
- If the user's E3D was opened by hand without Nexus, it does not appear in `list_sessions`; starting a new one is an
  alternative, not a fix: say so.

## Closing a session

- `stop_session(session)` closes an E3D **the Manager started** (start_session or the window): Nexus off, then its
  processes are terminated. Unsaved work in it is lost, so only when the user asked, or the session you started for
  the task is no longer needed and the user agreed.
- An E3D the person opened is refused ("This E3D was opened by the person; close it in E3D."): tell them to close it
  in E3D themselves. Never try to kill E3D any other way.

A session disappears when its E3D closes, when the add-in stops, or after 15 s without a heartbeat (E3D frozen
on a long command). If a session vanishes mid-task, call `list_sessions`, tell the user, and do not silently
switch to another session with the same project.

## Read-only and writes

- Sessions start read-only, including the ones `start_session` opens; `writable` / `ReadOnly` reflect what the
  person set in the Manager window (Modo Lectura / Edición) or in the Nexus panel of that E3D. Nothing you call can
  make a session writable; if a task needs edit mode, ask the person to switch it in the Manager window.
- The write tools (`run_pml`, `save_work`...) are refused on a read-only session. For editing, follow the
  `nexus-edit-safe` skill; for PML rules, `nexus-pml`.

## One busy session blocks its own calls

Each E3D runs one command at a time. A broad query on a session makes the next calls to the **same**
session wait or fail with 503 for up to a minute. Calls to other sessions are not affected. See the
`nexus-query` skill for keeping queries small; after a 503, wait and retry once, narrower.

## Checklist

- [ ] `list_sessions` called this task, session chosen by project + MDB + module
- [ ] Missing session: started with `start_session` only if the user wants it (read-only); never asked for a password
- [ ] The chosen session has `enabled: true`; if not, the user was asked to turn it on in `nexus ui`
- [ ] `session_info` module is not Monitor, MDB is the expected one
- [ ] Told the user which session you are reading
