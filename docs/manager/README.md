# Nexus Manager (phase 1)

`nexus` is one local process per Windows user. Every Nexus add-in inside an E3D registers with it over a named
pipe ([protocol.md](protocol.md)); Claude Code talks MCP (stdio) to the Manager only, and the Manager forwards
each tool call over HTTP to the add-in of the chosen session. Each E3D has its own port, so sessions no longer
collide on 5001, and every answer says which session it came from.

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

## Load the add-in in every E3D

E3D loads the DLLs named in every `<Module>*Addins.xml` of the folders in `CAF_ADDINS_PATH` and of its own folder.
`CAF_ADDINS_PATH` comes from the project's start scripts (a batch file the init file calls), not from
the PMLLIB: the add-in is a .NET DLL, not PML.

**From the program.** `scripts/publish-app.ps1 -Out <folder>` publishes NexusApp.exe with the add-in inside it
(`addin\<version>\`). For each project, *Proyectos y contraseñas…* shows whether the E3D windows of that project will
load Nexus (`ok`, `missing`, `outdated`), and `list_projects` / `nexus addin` report the same. Opening a project from the
window registers the add-in first when it is missing or outdated; *Instalar/Actualizar add-in* does it by hand and
*Quitar add-in* undoes it. Registering:

- copies the DLLs to `%LOCALAPPDATA%\Nexus\addin\<version>\` (never into E3D's folder);
- writes only Nexus's own lists, `DesignNexusAddins.xml` and `ParagonNexusAddins.xml`, in the first **local, writable**
  folder of the project's `CAF_ADDINS_PATH` (or the folder that already holds them). Never a network folder (every user
  of the project would load it), never E3D's install folder (administrator), never another list such as
  `DesignAddins.xml`. When no folder qualifies the window says why: a local folder has to be added to
  `CAF_ADDINS_PATH` in the project's start script;
- keeps each file it replaces as `<file>.nexus.bak` and records what it wrote in
  `%LOCALAPPDATA%\Nexus\addin\installed.json`; *Quitar add-in* (or `nexus addin remove`) puts every file back as it
  was, or deletes the ones it created, and leaves alone a file changed by hand since.

`CAF_ADDINS_PATH` is found by reading the init file and the batch files it calls (`set` and `call` lines), without
running them.

**An E3D that is already open without the add-in** does not need a restart: *Cargar en un E3D abierto…* (or
`nexus addin pml`) copies five lines of PML (`import` of the DLL, `using namespace`, `HostConfig.Start()`), the same
the background sessions run. Pasted once in that E3D's command window, Nexus runs there until E3D closes and the session
appears in the list. Loaded this way it is not resident: switched off from the window it leaves the list, and is
switched on again by pasting the PML again.

**By hand.** `scripts/register-addin.ps1 -Runtime <runtime dir> -AddinsDir <folder in CAF_ADDINS_PATH>` writes the same
two lists naming the runtime's current version; `-Unregister` removes them.

## The Nexus program (window)

`NexusApp.exe` (`manager/Nexus.App`, WinForms, .NET 10 desktop runtime) is what a person uses:

1. **Work in your own E3D.** Open E3D as always. Once its main window is up, the session appears in the list
   with Nexus off. Select it and press *Activar Nexus aquí*: Nexus listens on a free port and Claude can reach that
   session through `nexus mcp`. In a graphical E3D every call runs on E3D's own interface thread, so what Claude
   creates appears in your session as it happens.
2. **Background session.** Pick a project of the runtime, optionally another MDB, and press *Abrir sesión en segundo
   plano*. Projects are added, changed and removed in *Proyectos y contraseñas…* (they live in the runtime's
   `config\projects.json`, a copy of the previous file is kept as `projects.json.bak`). There the E3D password is
   saved, replaced or removed in the Windows Credential Manager (`NexusMCP/<PROJECT>/<USER>`), never in a file;
   the dialog only shows whether one is stored. Several background sessions of one project can run at once; they
   start one after the other, because two E3D starting at the same moment collide on E3D's own init log.
   *Cerrar sesión* closes a background session Nexus started (E3D and its console), without saving. It is never
   offered for an E3D with a window: that is your own session. A background session cannot be switched off
   (*Desactivar*): it runs Nexus from its start macro, and switched off it would leave the registry with nothing able
   to reach it; it is closed instead. A session opened from the window is selected as soon as it appears.
   If no runtime folder is set yet, *Proyectos y contraseñas…* asks for it (the folder with `Start-Nexus.ps1`).
   Paragon needs an MDB with catalogue databases: on an MDB without them E3D stays in the Monitor, and the launch
   says so.
3. **From Claude.** `list_projects`, `start_session` and `stop_session` do the same as 2, with the stored
   password.

Every session starts **read-only**. *Permitir edición* (or `nexus edit`) allows PML runs and opens every database
of the MDB that E3D does not hold read-only (in Design the catalogues and specs stay value-only: usable in PSPEC/SPREF, not editable); *Solo lectura* closes them again.
Switching Nexus off also returns the session to read-only. No MCP tool can change the permission. Saving is
separate: only `save_work`, one database at a time.

The program runs the session registry itself when no other Manager does. If an older `nexus serve` owns the pipe,
close it first: an old Manager does not know the edit and read-only requests.

## Register in Claude Code

```
claude mcp add nexus --scope user -- "C:\Program Files\Nexus\nexus.exe" mcp
```

Remove the old Python `nexus` server first (or give one of the two another name). Logs go to stderr only;
`NEXUS_LOG_LEVEL` (Trace, Debug, Information, Warning...) sets how much.

## Commands

| command | what it does |
|---|---|
| `nexus mcp` | MCP server on stdio. Also runs the session registry in-process (see below). |
| `nexus serve` | registry only, no MCP; fails if another Manager already owns the pipe. |
| `nexus sessions` | table of the open E3D sessions and whether Nexus is on in each, asked to the running Manager over the control pipe. Also names the E3D processes open without the add-in. |
| `nexus enable [session]` | switch Nexus on in an open E3D, without restarting it. The session is an id, the start of one, or `PROJECT/MODULE`; it can be left out when only one is open. |
| `nexus disable [session]` | switch Nexus off in it. E3D stays open and the session stays in the list. |
| `nexus edit [session]` / `nexus readonly [session]` | let Claude change that session's model, or only read it. |
| `nexus runtime [folder]` | show or set the Nexus runtime folder (the one with `Start-Nexus.ps1`). |
| `nexus projects` | projects the runtime can start, and whether their login is stored. |
| `nexus login [set\|remove] <name> [--user U]` | store (asked without echo) or remove a project's E3D password in the Windows Credential Manager. |
| `nexus addin [status [<name>]\|install <name>\|remove\|pml]` | whether E3D loads the add-in for each project, register it, undo that, or print the PML that loads it in an open E3D. |
| `nexus launchfiles [<name>\|icons\|for <code>]` | How each project starts E3D (init file, mon.exe) and whether that init defines the project (`<CODE>000`, and the usual `ISO`/`MAC`/`PIC`); the E3D icons (.lnk) of this user, all or those that open a project code. |
| `nexus start <name> [--mdb NAME]` | open a background E3D, read-only, and wait until it registers. |
| `nexus stop <session>` | close a background E3D that Nexus started, without saving (never one with a window). |
| `nexus project list` | projects in the config file. |
| `nexus project add <name> [--project P] [--mdb /M] [--module M] [--module3d M] [--user U] [--auth A] [--product P] [--init path] [--mon path]` | add or replace a project. |
| `nexus project remove <name>` | remove a project. |

## One owner, any number of `nexus mcp`

Every Claude Code window starts its own `nexus mcp`, but the add-ins must register in one place:

- The first Manager process to create the registration pipe (`nexus-manager`, created with
  `PipeOptions.FirstPipeInstance`) is the **owner**. It accepts the add-ins and serves a second pipe,
  `nexus-manager-ctl`.
- A later process cannot create the first instance, so it is a **client**: for every tool call it asks the owner
  for the live sessions over the control pipe (`{"op":"list"}` → `{"sessions":[...]}`, one JSON object per line)
  and then calls the add-in over HTTP itself.
- A client tries to become the owner every 10 s. When the owner exits (its Claude Code window closed), a client
  takes over and the add-ins, which retry every 10 s, register with it.
- `nexus sessions` is a control-pipe client too.

Both pipes are created with `PipeOptions.CurrentUserOnly`: only processes of the same Windows user can connect.
The control pipe hands out the session tokens, which is why it is restricted the same way. `NEXUS_MANAGER_PIPE`
renames the registration pipe; the control pipe is always that name plus `-ctl`.

The chosen session (`use_session`) belongs to each `nexus mcp` process: two Claude Code windows can work on two
different sessions.

## Session selection

A tool call goes to:

1. the session named in its `session` argument: a session id, a unique prefix of one, `PROJECT/MODULE`,
   `PROJECT/MDB` or the MDB name. When a name fits several sessions and only one has Nexus on, that one is used;
2. else the session chosen with `use_session`, while it is alive;
3. else the only live session.

Sessions with Nexus off are never chosen, and naming one fails: only the user switches Nexus on (there is no MCP
tool for it). Otherwise the call fails with a list of the sessions.

To work with two sessions at once, pass `session` on every call. Calls to different sessions do not wait for each
other (checked live: reads in two background sessions answered in 0.1-0.3 s while a 500-row query ran in a
graphical one). Calls to one graphical session queue on its interface thread.

A session disappears when its pipe closes, on `bye`, or when its process no longer exists. One that sent nothing
for 15 s is left out of the list until its next heartbeat (a busy E3D comes back by itself).

## MCP tools and resources

Every tool that talks to an add-in takes an optional `session`. Names, arguments, routes and output shapes are
those of the Python server (`mcp/server.py`, `mcp/ops.py`, `mcp/pml_dev.py`, `mcp/audit_tools.py`).

Read tools:

| tool | arguments | add-in route |
|---|---|---|
| `list_sessions` | — | none |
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

PML and save tools. The Manager forwards them; the add-in decides. `run_pml`, `pml_eval`, `call_pml_function` and
`save_work` need the session in edit: in read-only the add-in answers 403 with how the person allows editing
(*Permitir edición* or `nexus edit`), and that text reaches the model unchanged. The sandbox tools only touch the
sandbox folder and work in read-only too. A request that changes something is sent once: a dropped connection
is reported, never retried.

| tool | arguments | add-in route |
|---|---|---|
| `run_pml` | `script, variables` | `POST /api/PML/Run` with `log: true` (plus `session`) |
| `pml_eval` | `expressions` (max 20, one line each) | `POST /api/PML/Run`, then a second run that deletes the temporary `!!mcpEval…` variables |
| `call_pml_function` | `name, args, returns=true` | `POST /api/PML/Run` (strings quoted as `\|...\|`), then the cleanup run when `returns` |
| `save_work` | `db` | `POST /api/Work/Save` |
| `save_pml` | `kind, name, content` | `POST /api/Sandbox/Save` |
| `delete_pml` | `kind, name` | `POST /api/Sandbox/Delete` |
| `list_pml` | — | `GET /api/Sandbox/List` (read-only) |

Model audit (port of `mcp/model_audit.py`): read-only rule checks over Query, Children and Batch. The rule pack is
`mcp/rules/*.json`, embedded in `nexus.exe`; `NEXUS_AUDIT_RULES` adds a project file or folder of them (a later id
overrides a built-in one). A result is kept 5 minutes per session, scope, rules and `max_elements`.

| tool | arguments | add-in route |
|---|---|---|
| `audit_rules` | — | none (the rule files) |
| `audit_model` | `scope, rules, max_findings=200, offset=0, max_elements=20000, refresh=false` | first pages in `POST /api/Batch`, then `POST /api/Element/Query`; `GET /api/Element/Children` for `children` rules |
| `audit_export` | `scope, path, rules, max_elements=20000, refresh=false` | as `audit_model`; writes every finding to a UTF-8 CSV |

`audit_export` writes where the Python server does: `path` may be a `.csv` file (replaced if it exists) or a
folder; `~` and environment variables are expanded; without `path` it is
`%LOCALAPPDATA%\NexusMCP\audits\model-audit-<yyyyMMdd-HHmmss>.csv`. Any other extension is refused. It never
changes the model.

Sessions: `list_projects`, `start_session(project, mdb)`, `stop_session(session)` (see the Nexus program above).

Resources: `nexus://sessions` (the list of `list_sessions`) and `nexus://guide/pml` (the PML cheat-sheet).

HTTP: one client per add-in URL, 5 s to connect, 180 s to answer, `X-Nexus-Token` when the add-in registered a
token. A dropped connection is retried once on the read routes, never on PML, Work/Save or Sandbox. The add-in's error text is returned
to the model as is (`Nexus 400: Unknown element type 'FOO'`).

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
      "mdb": "/DEMO"
    }
  }
}
```

The fields of `launcher/config/projects.example.json` without `port` (each session gets a free port) and without
any password: the file holds no secret.

## Not done yet

- **Phase 2, launch and stop**: `start_e3d` / `stop_e3d` through the Manager (setting `NEXUS_LAUNCH_ID`),
  `e3d_projects`, login from the Credential Manager. Projects are only stored for now.
- `resolve_names` on an add-in without `/api/Element/Resolve` fails with a hint instead of falling back to PML
  as the Python server does (that fallback needs a writable session).
- The Python server's prompts and the `nexus://session`, `nexus://projects`, `nexus://attributes/{type}` and
  `nexus://guide/safety` resources.

## How a project is started

Each project in `config\projects.json` names how E3D is started for it: `init` (the init file), `mon` (mon.exe) and
the two words of the command line, `product` and `module3d` (`mon.exe PROD E3D init "<file>"`). In the program,
*Proyectos y contraseñas* shows them under *Arranque de E3D*. They can be typed, browsed to, or copied from one of the
person's E3D icons. A new project starts from the first project's values.

**Checking the init.** The init chain is read, not run (`BatchEnv`). A project can start only if the chain defines
`<CODE>000`, the folder of its databases. Without `<CODE>ISO`, `<CODE>MAC` or `<CODE>PIC` it can still start, with a
warning. Saving an init that cannot start asks first. `start_session` refuses such a project at once, instead of
waiting for E3D to give up. `list_projects` shows the result as `launch: ok | unconfirmed | invalid`.

**Guardar como proyecto.** In the main window, *Guardar como proyecto…* on a selected E3D opens a new project filled
from it:
- From its registration: the code, MDB, module and user. For an E3D without Nexus, only the module (from des/cata/draft).
- From the person's icon for that project: the init file and mon.exe.

An E3D that is already open cannot tell its init file: once it is in a module, mon.exe has gone and des.exe runs with
`-modswitch` only. The icons are read instead. Nothing is saved until the person presses *Guardar proyecto*, and the
password is never read from anywhere.
