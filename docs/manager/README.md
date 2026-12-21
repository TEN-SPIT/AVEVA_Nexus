# Nexus Manager (registry, Manager window, write tools, launching)

`nexus` is one local process per Windows user. Every Nexus add-in inside an E3D registers with it over a named
pipe ([protocol.md](protocol.md)); Claude Code talks MCP (stdio) to the Manager only, and the Manager forwards
each tool call over HTTP to the add-in of the chosen session. Each E3D has its own port, so sessions no longer
collide on 5001, and every answer says which session it came from.

Since protocol v2 the add-in registers as soon as it loads in E3D, with Nexus **off** (no HTTP listener, no
port). The person turns Nexus on or off and switches read-only / edit per session, live, from the
[Manager window](#manager-window) (`nexus ui`); Claude only sees which sessions are on.

The Manager can also [start E3D itself](#launching-sessions) for a configured project (from the window, from
Claude with `start_session`, or with `nexus session start`), with the password stored in the Windows Credential
Manager. Such a session starts with Nexus on and **read-only**; only the person switches it to edit.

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
| `nexus session start <project> [--mdb /M] [--module M] [--gui]` | the running Manager starts E3D for that project, read-only with Nexus on, and waits until it is ready (progress on stderr). `--gui`: with its window; default in the background (TTY). |
| `nexus session stop <session>` | the running Manager closes a session it launched (refused for an E3D the person opened). |
| `nexus login set <project> [--user U]` | stores the project's E3D password in the Windows Credential Manager (typed hidden, or one line on stdin when redirected). With `--user`, also makes the project log in as U. |
| `nexus login remove <project> [--user U]` | removes it. |
| `nexus config show` · `set <key> <value>` · `unset <key>` | launch settings of config.json: `runtime`, `addin`, `rundir`, `launch-timeout`. |
| `nexus project list` | projects in the config file, with LOGIN: `stored`, `missing` or `windows` (never the password). |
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
- Only the owner launches and stops sessions (it holds the Job Objects and launches.json): `start_session` /
  `stop_session` / `nexus session` in any other process go to the owner,
  `{"op":"start","project":"Car","mdb":null,"module":null,"graphical":false}` → any number of
  `{"progress":{"elapsedSeconds":..,"totalSeconds":..,"message":..}}` lines, then `{"launch":{"ok":..,"message":..,...}}`;
  `{"op":"stop","session":"…"}` → `{"stop":{"ok":..,"message":..}}`. No login ever crosses the pipe.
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

Every tool but `list_sessions`, `use_session` and the three launch tools takes an optional `session`. Names,
arguments, routes and output shapes are those of the Python server (`mcp/server.py`, `mcp/ops.py`, `mcp/pml_dev.py`).
No tool changes a session's state (on/off, Lectura/Edición, database grants): only the person does, in the Manager
window and the Permisos panel.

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
| `e3d_projects` | — | none: configured projects (name, project, mdb, module, module3d, product, user, auth, `login`: stored / windows / missing). Never a password. |
| `start_session` | `project, mdb?, module?, graphical=false` | none: launches E3D [read-only with Nexus on](#launching-sessions), waits (MCP progress notifications), returns the session and makes it the active one |
| `stop_session` | `session` | `disable`, then the launch's processes are terminated; refused for a session the person opened |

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
any password: the file holds no secret. Launch settings at the top level (`nexus config set ...`):

| key (config.json) | `nexus config` key | meaning |
|---|---|---|
| `runtimeDir` | `runtime` | Nexus runtime folder: the add-in is `versions\<first line of current.txt>\AVEVA_Nexux_Addin.dll`, or `bin\` without current.txt (as `launcher/NexusRuntime.ps1`). |
| `addinPath` | `addin` | the add-in DLL itself (with or without `.dll`); wins over `runtimeDir`. |
| `runDir` | `rundir` | where each launch gets its folder (session macro, `stdout.log`) and `launches.json`. Default `run` next to config.json. No spaces (E3D takes the macro path on its command line). |
| `launchTimeoutSeconds` | `launch-timeout` | how long a start waits for the session (default 600). | `autoEnable` (default false): when an E3D of this project (its `project`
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
- **Abierta por**: Manager or Persona; a session the Manager launched has **Cerrar** (confirmation; unsaved work is lost).
- **Nueva sesión**: project (from config.json), MDB (empty: the project's), module (the project's, DESIGN, PARAGON,
  DRAFT, SPECON, ISODRAFT), Con ventana / En segundo plano. It starts read-only with Nexus on. Below it, **Sesiones
  abiertas desde el Manager**: each launch with its state (Abriendo / Lista / Fallida / Cerrada), time, detail,
  **Cancelar** while it starts, and **Ver registro** (the end of stdout.log) when it failed.
- **Proyectos**: the configured projects with their "Encender automáticamente" (autoEnable) switch and
  **Credenciales** (Guardada / Falta / Windows): a dialog with one password field. The password is POSTed once,
  written to the Windows Credential Manager and never sent back, shown or logged; "Borrar la guardada" removes it.

Routes (JSON):

| route | does |
|---|---|
| `GET /` | the page (`GET /?nonce=…` signs in and redirects to `/`) |
| `GET /api/sessions` | live sessions: id, project, mdb, module, user, graphical, pid, enabled, writable, port, e3dVersion, addinVersion, age, launched (never the token) |
| `POST /api/sessions/{id}/enable` · `/disable` | `enable` / `disable` command to that add-in |
| `POST /api/sessions/{id}/writable` `{"writable":bool}` | `setWritable`; 409 while Nexus is off |
| `POST /api/sessions/{id}/panel-link` | `panelLink`; answers `{"ok":true,"url":"http://localhost:<port>/panel?nonce=…"}` |
| `GET /api/projects` | name, project, mdb, module, user, auth, login (stored / missing / windows), autoEnable |
| `POST /api/projects/{name}/auto-enable` `{"autoEnable":bool}` | saves autoEnable in the config file |
| `POST /api/projects/{name}/credentials` `{"password":string}` | stores the E3D password (answers `{"ok":true,"login":"stored"}`, never the password) |
| `POST /api/projects/{name}/credentials/remove` | removes it |
| `GET /api/launches` | launches of this Manager: launchId, name, project, mdb, module, graphical, state, message, sessionId, elapsedSeconds, logTail |
| `POST /api/launches` `{"project":..,"mdb"?:..,"module"?:..,"graphical"?:bool}` | starts a launch in the background; `{"ok":true,"launchId":..}` or 409 with the reason |
| `POST /api/launches/{id}/cancel` | stops a launch that is still starting |
| `POST /api/sessions/{id}/stop` | closes a session the Manager launched; 409 for any other |

Commands answer `{"ok":…,"message":…,"url":…}`: 200 when the add-in accepted, 409 with its reason when not, 404
for an unknown session.

## Launching sessions

Three ways, one implementation (`Launch/LaunchService.cs`, in the owner Manager):

1. **The window** (Nueva sesión), for a session that stays open in the background (or with its window) for Claude.
2. **Claude**: `e3d_projects`, then `start_session(project, mdb?, module?, graphical?)`; `stop_session(session)`.
3. **The CLI**: `nexus session start|stop`.

### Credentials

The password of a project is stored once by the person, with `nexus login set <project>` or the window's
Credenciales, in the Windows Credential Manager: a generic credential `NexusMCP/<PROJECT CODE>/<USER>` (upper case),
DPAPI-protected and bound to the Windows user. That is the target name of the Python server (`mcp/credstore.py`,
`scripts/set-e3d-login.ps1`), so a password stored before keeps working. It is never in config.json, in the code, in
a tool argument or result, in the control pipe, or in a log. `auth: "windows"` projects need no password (E3D gets
the user only). With no password stored, a start fails with "No E3D password is stored for project … The person
stores it once with `nexus login set …` or in the Manager window"; Claude never asks for it in the chat. User and
password may not contain spaces, quotes, a backquote or `& | < > ^ %` (they go on the E3D command line, as with the
scripts), and the user no `/`.

### What a start does

1. Takes the project from config.json (by name, or by its unique project code), the MDB and module overrides, the
   login from the credential store, and the add-in from `addinPath` / `runtimeDir`.
2. Writes `<runDir>\<time>-<name>-<id>\session.pmlmac`: the module line, `import '<add-in>'`, and
   `HostConfig.Start()` with no prefix (the add-in takes a free port).
3. Starts, through **WMI** (`Win32_Process.Create`), the line of `launcher/Start-Nexus.ps1` (TTY, output to
   `stdout.log` in that folder) or of `launcher/Start-E3D-GUI-Writable.ps1` (graphical, no output capture), with
   `set NEXUS_LAUNCH_ID=<guid>&& set NEXUS_MANAGER_PIPE=<pipe>&& set NEXUS_READONLY=1&& ` in front (a WMI process does
   not inherit the caller's environment). The session is read-only: only the person switches it to Edición in the
   window.
4. Waits until a session registers with that launch id, **in the requested module** (ignoring case; Model = Design)
   **and with Nexus on**. It fails, stops that launch's processes, and returns the reason plus the last 40 lines of
   stdout.log (password removed) when: the session turns Nexus on in another module (the module line did not take:
   E3D left in MONITOR), the process tree exits first, the log shows a refused login, or nothing is ready within
   `launchTimeoutSeconds` (default 600 s). A session present with Nexus off in another module is waited for (it may
   be the add-in loaded by E3D before the macro switched module). The wait goes on in the Manager even if the caller
   gives up. Progress: MCP progress notifications, `{"progress":…}` lines on the control pipe, the window's table.

Why WMI: the WMI service is the parent of the new process, so E3D is detached from the Manager and from Claude Code
(their process trees, job objects, consoles and handles) and keeps running when they exit. Started from inside
Claude Code with Start-Process, des.exe failed with "Unable to open communications file to read"; through WMI it
works (that is why the scripts use it). `System.Management` (NuGet) is used for the call.

### Which processes are the launch's, and stop

- The root (cmd.exe) is created **suspended** (`Win32_ProcessStartup.CreateFlags`), assigned to a **Job Object**
  owned by the Manager (no kill-on-close, so sessions outlive the Manager; breakaway allowed, so E3D never fails to
  start because of it), then resumed: mon.exe, des.exe/cata.exe and their helpers start in the job.
- The Manager also follows the **process tree** by parent pid and start time (mon.exe exits right after starting
  des.exe; a reused pid never joins), plus the pid that registers with the launch id. That covers a child that left
  the job and a job that could not be used.
- `launches.json` in `runDir` keeps, without any secret, the launch id, project and the processes (pid + start time)
  of each running launch, so the next owner Manager (the owner is often a `nexus mcp` that ends with its Claude Code
  window) can still recognise and stop them.
- **Stop** (`stop_session`, window Cerrar, `nexus session stop`): only for a session whose launch id this Manager
  launched or took over. Nexus is turned off (`disable`, 10 s at most), the job is terminated and then every
  remaining member of the tree, each checked again against its start time; then the Manager waits (30 s) until the
  session left the registry and its port is free. A session the person opened is refused: "This E3D was opened by
  the person; close it in E3D." Nothing else is ever killed: not every `des.exe -tty`, not the person's own E3D.

## What Claude can and cannot do

- Claude (MCP) **can** list every E3D with Nexus loaded, see whether Nexus is on and whether it is read-only, and
  read from the sessions that are on. In a session the person switched to Edición it **can** run PML and save,
  live in that E3D, within the databases the person granted WRITE in the Permisos panel.
- Claude **can** list the configured projects (`e3d_projects`), start a session of one (`start_session`: always
  Nexus on and **read-only**) and close a session the Manager launched (`stop_session`). Confirmed by the person.
- Claude **cannot** turn Nexus on or off in an existing session, make a session writable, grant a database, open the
  permissions panel, change autoEnable, close an E3D the person opened, or see or set a password: there is no tool for
  it. Those are clicks of the person in the Manager window (or in the add-in's own panel / PML macro, as before).
- Per-database permissions are still decided by the add-in's guard; the Manager window only links to that panel.

## Not done yet

- `nexus ui` opens the browser with `UseShellExecute`; there is no native window or tray icon.
- Launching is written for Windows and tested on Linux with fakes only: WMI, the Job Object, the Toolhelp tree, the
  Credential Manager calls and the module names E3D reports for PARAGON / DRAFT have not been run against a real E3D.
- A graphical launch's output is not captured (as with the GUI script): a failure shows no log tail.
- `resolve_names` on an add-in without `/api/Element/Resolve` fails with a hint instead of falling back to PML
  as the Python server does (that fallback needs a writable session).
- The write tools do not first check that the add-in has the write guard (the Python server's `GuardLocked`
  check): every add-in that registers with the Manager is newer than the guard.
- The Python server's prompts and the `nexus://session`, `nexus://projects` and `nexus://attributes/{type}`
  resources.
