---
name: nexus-sessions
description: Pick, start, verify and close the AVEVA E3D sessions that Nexus tools act on, including working with two sessions at once (e.g. the person's own E3D plus a background one, or Design plus Paragon). Use before the first Nexus call of a task, whenever the user names a project, MDB or module, asks to open or close an E3D session, when several sessions are open, or when a call fails with "no session", "ambiguous", "Nexus is off", a 503 or "Undefined reference", or results look empty for elements that should exist.
---

# Nexus sessions

The Nexus Manager (`nexus`, MCP server `nexus`) knows every E3D process whose Nexus add-in registered with
it. Each session has its own port and a `sessionId`. You never talk to a port: you name a session and the
Manager forwards the call. Never assume `http://localhost:5001`; ports are chosen by the OS.

Tools: `list_sessions`, `use_session(session)`, `session_info(session?)`, `list_projects`,
`start_session(project, mdb?)`, `stop_session(session)`.

A `session` argument is a `sessionId`, a unique prefix of it, `PROJECT/MDB`, the MDB name, or
`PROJECT/MODULE` (e.g. `"DEMO/MAIN-MDB"`, `"DEMO/Design"`). A name that matches several sessions is refused with
the list of matches: then pass the id.

Kinds of session (`list_sessions` says which):
- **The person's own E3D** (`graphical: true`): they opened it from their usual icon. Nexus appears there
  switched **off** until they press **Activar Nexus aquí** in the Nexus window. You cannot switch it on, and
  you never close it.
- **Background sessions** (no window): opened by the Nexus window or by `start_session`. You can close those
  with `stop_session`.

## Start of every task

1. `list_sessions` - see what is open. Each entry: id, project, mdb, module, user, nexus (on/off), graphical,
   kind, writable, port, active.
2. Choose the session that matches the user's request (project + MDB + module). If more than one matches,
   ask the user which one; do not pick at random.
3. `use_session(session="DEMO/Design")` - makes it the default for later calls in this conversation.
4. `session_info` - confirm **module** and **MDB** before any work. Say them to the user in one line:
   "Working on DEMO, MDB /DEMO-PIPING, module Design, read-only."

```
list_sessions()
use_session(session="3f2a")            # unique prefix of the session id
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

## When the wanted session is missing or off

- **Listed with `nexus: off`**: Nexus is loaded in that E3D but not switched on. Ask the person: "In the Nexus
  window, select your E3D (project, MDB) and press Activar Nexus aquí." Then `list_sessions` again.
- **Not listed at all, but the person has E3D open**: the add-in did not register. Usually an old `nexus serve`
  console is still open and owns the registry (the Nexus window warns about it in orange): ask the person to
  close it. Otherwise E3D is still loading (it registers once the module is entered), or Nexus is not loaded there.
- **The person wants a session you can work in without their window**: `list_projects` shows the configured
  projects and whether a password is stored (`login: stored`). Then `start_session(project, mdb?)`. It waits until
  E3D registers in the right module (about 30 s, up to 3 min) and fails, with E3D's log tail, if it ends in
  Monitor. If `login` is `missing`, ask the person to save the password in the Nexus window (Proyectos y
  contraseñas). Never ask for a password in the chat.
- Several background sessions of the same project can run; they start one after another.
- Do not ask for ports or tokens. Do not edit config files or `projects.json` to "find" a session.

## Closing

- `stop_session(session)` closes a background session Nexus started, with everything unsaved in it. Say that
  before you do it, and do it when the task is over if you started it.
- The person's own E3D is refused: only they close it.

A session disappears when its E3D closes, when the add-in stops, or after 15 s without a heartbeat (E3D frozen
on a long command). If a session vanishes mid-task, call `list_sessions`, tell the user, and do not silently
switch to another session with the same project.

## Read-only and writes

- Every session starts read-only, including the ones `start_session` opens. `writable` reflects what the person
  set in the Nexus window (Permitir edición / Solo lectura). Nothing you call can make a session writable; if a
  task needs edit mode, ask the person to switch it there.
- For editing follow `nexus-edit-safe`; for PML rules, `nexus-pml`.

## Two sessions at once

- With two or more sessions, **pass `session` on every call** instead of relying on `use_session`; say which
  session each result comes from.
- Calls to different sessions run in parallel and do not block each other. Calls to the same E3D wait for each
  other (one command at a time).
- Typical pairs: the person's own E3D (read, or edit when they allow it) plus a background session for tests;
  Paragon to edit the catalogue plus Design to check it (`nexus-catalog`).

## One busy session blocks its own calls

Each E3D runs one command at a time. A broad query on a session makes the next calls to the **same**
session wait or fail with 503 for up to a minute. Calls to other sessions are not affected. See the
`nexus-query` skill for keeping queries small; after a 503, wait and retry once, narrower.

## Checklist

- [ ] `list_sessions` called this task, session chosen by project + MDB + module
- [ ] `session_info` module is not Monitor, MDB is the expected one
- [ ] Told the user which session you are reading
- [ ] Background sessions you started are closed at the end, if the person agrees
