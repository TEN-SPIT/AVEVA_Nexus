# Nexus Manager (phase 1 + Manager window + write tools)

`nexus` is one local process per Windows user. Every Nexus add-in inside an E3D registers with it over a named
pipe ([protocol.md](protocol.md)); Claude Code talks MCP (stdio) to the Manager only, and the Manager forwards
each tool call over HTTP to the add-in of the chosen session. Each E3D has its own port, so sessions no longer
collide on 5001, and every answer says which session it came from.

Since protocol v2 the add-in registers as soon as it loads in E3D, with Nexus **off** (no HTTP listener, no
port). The person turns Nexus on or off and switches read-only / edit per session, live, from the
[Manager window](#manager-window) (`nexus ui`); Claude only sees which sessions are on.

```
Claude Code --MCP stdio--> nexus mcp --HTTP--> add-in (one per E3D, own port)
                              ^                     |
                              +--- nexus-manager ---+  register / heartbeat / update / bye
```

Code: `manager/Nexus.Manager` (.NET 10 console app, assembly `nexus`), tests in `manager/Nexus.Manager.Tests`.

## Build

```
dotnet publish manager/Nexus.Manager -c Release -r win-x64 --self-contained
```

The result is `manager/Nexus.Manager/bin/Release/net10.0/win-x64/publish/nexus.exe`. Tests run on any OS:
`dotnet test manager`.

## Register in Claude Code

```
claude mcp add nexus --scope user -- "C:\Program Files\Nexus\nexus.exe" mcp
```

Remove the old Python `nexus` server first (or give one of the two another name). Logs go to stderr only;
`NEXUS_LOG_LEVEL` (Trace, Debug, Information, Warning...) sets how much.

## Commands

| command | what it does |
|---|---|
| `nexus mcp` | MCP server on stdio. Also runs the session registry in-process (see below), and the Manager window when it is the owner. |
| `nexus serve` | registry and Manager window, no MCP; fails if another Manager already owns the pipe. |
| `nexus ui` | opens the Manager window in the default browser (starts `nexus serve` in the background when no Manager runs). |
| `nexus sessions` | table of the live sessions (with NEXUS on/off), asked to the running Manager over the control pipe. |
| `nexus project list` | projects in the config file. |
| `nexus project add <name> [--project P] [--mdb /M] [--module M] [--module3d M] [--user U] [--auth A] [--product P] [--init path] [--mon path] [--auto-enable]` | add or replace a project. `--auto-enable`: turn Nexus on by itself in every E3D of this project. |
| `nexus project remove <name>` | remove a project. |

## One owner, any number of `nexus mcp`

Every Claude Code window starts its own `nexus mcp`, but the add-ins must register in one place:

- The first Manager process to create the registration pipe (`nexus-manager`, created with
  `PipeOptions.FirstPipeInstance`) is the **owner**. It accepts the add-ins and serves a second pipe,
  `nexus-manager-ctl`.
- A later process cannot create the first instance, so it is a **client**: for every tool call it asks the owner
  for the live sessions over the control pipe (`{"op":"list"}` → `{"sessions":[...]}`, one JSON object per line)
  and then calls the add-in over HTTP itself.
- Only the owner holds the add-in pipes, so a command for a session (enable, disable, setWritable, panelLink)
  from any other process goes through the owner: `{"op":"command","sessionId":"…","command":"setWritable","writable":true}`
  → `{"result":{"ok":true,"message":null,"url":null}}`. `nexus ui` asks the owner for a window link the same way
  (`{"op":"uiLink"}` → `{"url":"http://localhost:5090/?nonce=…"}`).
- A client tries to become the owner every 10 s. When the owner exits (its Claude Code window closed), a client
  takes over and the add-ins, which retry every 10 s, register with it.
- `nexus sessions` is a control-pipe client too.

Both pipes are created with `PipeOptions.CurrentUserOnly`: only processes of the same Windows user can connect.
The control pipe hands out the session tokens and accepts commands, which is why it is restricted the same way. `NEXUS_MANAGER_PIPE`
renames the registration pipe; the control pipe is always that name plus `-ctl`.

The chosen session (`use_session`) belongs to each `nexus mcp` process: two Claude Code windows can work on two
different sessions.

## Session selection

A tool call goes to:

1. the session named in its `session` argument: a session id, a unique prefix of one, or `PROJECT/MODULE`;
2. else the session chosen with `use_session`, while it is alive;
3. else the only live session with Nexus on.

Otherwise the call fails with a list of the sessions. Only sessions with Nexus **on** (`enabled: true`) receive
calls: naming a session that is off, or having no session on, fails with "Nexus is off in session …: turn it on
from the Manager window (nexus ui)". `use_session` may pick a session that is off; calls fail until it is on.

A session disappears when its pipe closes, on `bye`, or when its process no longer exists. One that sent nothing
for 15 s is left out of the list until its next heartbeat (a busy E3D comes back by itself).

## MCP tools and resources

Every tool but `list_sessions` and `use_session` takes an optional `session`. Names, arguments, routes and output
shapes are those of the Python server (`mcp/server.py`, `mcp/ops.py`, `mcp/pml_dev.py`). No tool changes a session's
state (on/off, Lectura/Edición, database grants): only the person does, in the Manager window and the Permisos panel.

Read tools:

| tool | arguments | add-in route |
|---|---|---|
| `list_sessions` | — | none (each entry has `enabled`: Nexus on or off in that E3D) |
| `use_session` | `session` | none |
| `session_info` | `session` | `GET /api/Session/Info` (plus `session`: the id that answered) |
| `query_elements` | `type, scope, where, attributes, limit, offset, name_like, compact=true` | `POST /api/Element/Query` |
| `count_elements` | `type, scope, where, name_like` | `POST /api/Element/Query` |
| `get_attributes` | `refs, attributes` | `POST /api/Element/Get` |
| `list_children` | `ref, type` | `GET /api/Element/Children` |
| `attribute_list` | `type` | `GET /api/Element/AttributeList` |
| `batch` | `requests` (max 50, read routes only) | `POST /api/Batch`, or one call each on an older add-in |
| `resolve_names` | `names` | `POST /api/Element/Resolve` |
| `element_tree` | `ref, depth=2, type, limit=500` | `GET /api/Element/Tree`, or a walk with Children |
| `describe_element` | `ref` | Batch + AttributeList + Get |

Write tools: they act on the person's **live** session (the change appears in their E3D as it runs). MCP
annotations `readOnlyHint: false, destructiveHint: true` (except `list_pml`, read-only).

| tool | arguments | add-in route |
|---|---|---|
| `run_pml` | `script, variables` | `POST /api/PML/Run` `{script, log: true, return?}` → `{Ok, Errors, Values, Log}` (+ `Warnings`, `Violations`) |
| `pml_eval` | `expressions` (max 20, one line each, no `;`) | `PML/Run` with `!!mcpEval<tag>xN = <expr>`, then a second run that deletes them → `{values, ok}` (+ `errors`, `log`) |
| `call_pml_function` | `name, args, returns=true` | `PML/Run` with `!!mcpCall<tag> = !!name(args)` (strings as `\|..\|`), then delete → `{ok, value, errors, log}` |
| `save_work` | `db` | `POST /api/Work/Save` `{db}` |
| `save_pml` | `kind, name, content` | `POST /api/Sandbox/Save` |
| `delete_pml` | `kind, name` | `POST /api/Sandbox/Delete` |
| `list_pml` | — | `GET /api/Sandbox/List` (allowed on a read-only session) |

- A session that the Manager knows to be read-only (`writable: false`, Modo Lectura) is refused before any HTTP
  call: "Session … is read-only. Ask the person to switch it to Edición in the Manager window (nexus ui); it cannot
  be done from here." `list_pml` is the exception: it only reads.
- The add-in's guard remains the real enforcement (read-only master switch, per-database grants, script scan,
  violations); its refusals (`Nexus 403: …`, `Nexus 409: …`) reach the model unchanged.
- A write request is sent once: a dropped connection or a timeout is reported ("may still have run; check the
  state") and never repeated.

Resources: `nexus://sessions` (the list of `list_sessions`), `nexus://guide/pml` (the PML cheat-sheet) and
`nexus://guide/safety` (write rules: who grants what, saving, scans).

HTTP: one client per add-in URL, 5 s to connect, 180 s to answer (`NexusClientOptions.Timeout`, and `PmlTimeout`
for `/api/PML` routes; as the Python server, longer than the add-in's worst gate wait so its own 503 arrives first),
`X-Nexus-Token` when the add-in registered a token. A dropped connection is retried once on read routes only. The
add-in's error text is returned to the model as is (`Nexus 400: Unknown element type 'FOO'`).

## Config file

`%LOCALAPPDATA%\Nexus\config.json`, or the path in `NEXUS_CONFIG`:

```json
{
  "projects": {
    "DEMO": {
      "product": "E3D",
      "module3d": "DESIGN",
      "module": "DESIGN",
      "init": "C:\\Program Files (x86)\\AVEVA\\Everything3D3.1\\E3Dinit.cmd",
      "mon": "C:\\Program Files (x86)\\AVEVA\\Everything3D3.1\\mon.exe",
      "project": "DEMO",
      "user": "SYSTEM",
      "auth": "password",
      "mdb": "/DEMO",
      "autoEnable": false
    }
  }
}
```

The fields of `launcher/config/projects.example.json` without `port` (each session gets a free port) and without
any password: the file holds no secret. `autoEnable` (default false): when an E3D of this project (its `project`
code, ignoring case) registers with Nexus off, the Manager sends it `enable` right away, once per session (a
session the person turned off stays off after a pipe reconnect). Nexus comes on read-only, as always.

## Manager window

`nexus serve`, and the `nexus mcp` that owns the pipe, serve a local page on
`http://localhost:<NEXUS_MANAGER_UI_PORT, default 5090>/` (`HttpListener`, one embedded HTML file, no external
resources). If the port is taken the Manager keeps running without a window and `nexus ui` says why.

Open it with `nexus ui`: it asks the owner for a one-time link (nonce valid 60 s, one use) and opens the default
browser; the nonce is traded for an HttpOnly, SameSite=Strict cookie `nexus_ui` that lasts as long as that
Manager process. Without the cookie every route answers 401; POST routes also need the header `X-Nexus-UI: 1`; a
request with a Host other than this machine and port, or a foreign Origin / Sec-Fetch-Site, gets 403. Run
`nexus ui` again after the Manager restarts.

What it shows (in Spanish):

- **Sesiones de E3D**, refreshed every 2 s: proyecto, MDB, módulo, usuario, ventana (graphical or not), PID,
  **Nexus** (Encendido / Apagado), **Modo** (Lectura / Edición; disabled while Nexus is off; Edición asks for a
  confirmation), puerto, and **Permisos**, which opens that session's own permissions panel (the add-in's
  `/panel`, through a one-time link) in a new tab. A refused command (a violation not acknowledged, a run in
  progress, E3D busy for 35 s) is shown under its row.
- **Proyectos**: the configured projects with their "Encender automáticamente" (autoEnable) switch.

Routes (JSON):

| route | does |
|---|---|
| `GET /` | the page (`GET /?nonce=…` signs in and redirects to `/`) |
| `GET /api/sessions` | live sessions: id, project, mdb, module, user, graphical, pid, enabled, writable, port, e3dVersion, addinVersion, age (never the token) |
| `POST /api/sessions/{id}/enable` · `/disable` | `enable` / `disable` command to that add-in |
| `POST /api/sessions/{id}/writable` `{"writable":bool}` | `setWritable`; 409 while Nexus is off |
| `POST /api/sessions/{id}/panel-link` | `panelLink`; answers `{"ok":true,"url":"http://localhost:<port>/panel?nonce=…"}` |
| `GET /api/projects` | name, project, mdb, module, autoEnable |
| `POST /api/projects/{name}/auto-enable` `{"autoEnable":bool}` | saves autoEnable in the config file |

Commands answer `{"ok":…,"message":…,"url":…}`: 200 when the add-in accepted, 409 with its reason when not, 404
for an unknown session.

## What Claude can and cannot do

- Claude (MCP) **can** list every E3D with Nexus loaded, see whether Nexus is on and whether it is read-only, and
  read from the sessions that are on. In a session the person switched to Edición it **can** run PML and save,
  live in that E3D, within the databases the person granted WRITE in the Permisos panel.
- Claude **cannot** turn Nexus on or off, make a session writable, grant a database, open the permissions panel
  or change autoEnable: there is no MCP tool for it. Those are clicks of the person in the Manager window (or in the add-in's
  own panel / PML macro, as before). When the session it needs is off, Claude asks the person to turn it on.
- Per-database permissions are still decided by the add-in's guard; the Manager window only links to that panel.

## Not done yet

- `nexus ui` opens the browser with `UseShellExecute`; there is no native window or tray icon.
- **Phase 2, launch and stop**: `start_e3d` / `stop_e3d` through the Manager (setting `NEXUS_LAUNCH_ID`),
  `e3d_projects`, login from the Credential Manager. Projects are only stored for now.
- `resolve_names` on an add-in without `/api/Element/Resolve` fails with a hint instead of falling back to PML
  as the Python server does (that fallback needs a writable session).
- The write tools do not first check that the add-in has the write guard (the Python server's `GuardLocked`
  check): every add-in that registers with the Manager is newer than the guard.
- The Python server's prompts and the `nexus://session`, `nexus://projects` and `nexus://attributes/{type}`
  resources.
