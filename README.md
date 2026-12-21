# AVEVA_Nexus

Universal HTTP Gateway for Connecting AVEVA Applications with other systems, applications, and AI.

---

# Overview

AVEVA Nexus is a lightweight HTTP gateway designed to expose standard REST APIs for AVEVA products such as:

- AVEVA E3D
- AVEVA Engineering
- AVEVA Diagram
- AVEVA Unified Engineering
- Future AVEVA Products

The primary goal is to provide a common integration layer between AVEVA applications and external consumers such as:

- AI Agents
- Microsoft Copilot
- Custom Applications
- Web Applications
- Desktop Applications
- Automation Frameworks

---

# Vision

Provide a unified capability-based API that abstracts underlying AVEVA implementation details.

External consumers should never need to know whether data is being retrieved using:

- PML
- .NET APIs
- Engineering APIs
- Diagram APIs
- Future AVEVA SDKs

All communication should occur through a stable HTTP interface.

---

# Write guard and control panel

Nexus enforces all write rules itself, for every client: a script scan, per-database permissions (`BLOCKED`,
`VALUE_ONLY`, `WRITE`, valid for the current E3D session only), a commit gate (`POST /api/Work/Save`), the PML
sandbox (`/api/Sandbox/*`) and an audit log. Permissions are granted by the person in a local web panel (`/panel`, opened
with the **Panel** button of the E3D form), never by the API client. The Python MCP server holds no rules; it forwards.
Details, routes and the limits of the security model: [docs/guard-and-panel.md](docs/guard-and-panel.md). Not yet
verified in a live E3D: see the Status section there.

# Nexus Manager registration

Every add-in registers its session with the Nexus Manager (one local process per Windows user) over the named pipe
`nexus-manager` (`NEXUS_MANAGER_PIPE` overrides it): `register` as soon as E3D loads the add-in (presence, protocol
v2), a `heartbeat` every 5 s, `update` when the module, MDB, read-only mode or the HTTP listener change, `bye` when the
add-in unloads. With no Manager running nothing changes: the add-in serves HTTP as before and retries the pipe every
10 s in the background. Protocol: [docs/manager/protocol.md](docs/manager/protocol.md); shared message classes:
`src/Nexus.Contracts`.

- Presence: the Manager window lists every E3D with the add-in loaded, with Nexus **off** (`enabled: false`) until
  the person turns it on there (`enable` / `disable` / `setWritable` / `panelLink` commands), or from the PML panel or
  a macro as before. Commands run on E3D's interface thread in graphical sessions and follow the same rules as the
  panel (`HostConfigGuard`: never writable while a violation is unacknowledged or during a run).
- Port: `SetPrefix(...)` and `NEXUS_PORT` work as before. With neither, `Start` binds a free loopback port
  (`http://localhost:<port>/`, `Prefix()` reports it) instead of 5000.
- Autostart on load: the HTTP listener starts only when `NEXUS_PORT` is set (as before). `NEXUS_AUTOSTART=0` turns off
  both presence and that autostart (then `Start` from PML registers with the Manager and `Stop` says `bye`, as in
  phase 1).
- The register message carries `NEXUS_LAUNCH_ID` and, while Nexus is on, `NEXUS_TOKEN` of the E3D process, so the
  Manager can match a launch and call the add-in. Only the Manager window (a click of the person) sends `enable`,
  `disable` or `setWritable`; they are not MCP tools.

# Architecture

## Request Flow

```text
HTTP Request
      │
      ▼
Router
      │
      ▼
Controller
      │
      ▼
Service
      │
      ▼
IAvevaProvider
      │
      ▼
AVEVA Integration Logic
      │
      ▼
ApiResponse
```

---


# Layer Responsibilities

## Addin Layer

Purpose:

- Application startup
- Application shutdown
- HTTP server lifecycle management

Contains:

```text
AVEVA_Nexus_Addin.cs
```

Must NOT contain:

- PML Logic
- Element Logic
- Business Logic

---

## HTTP Layer

Purpose:

- Handle incoming requests
- Route requests
- Return HTTP responses
- Global exception handling

Contains:

```text
SimpleHttpServer.cs
Router.cs
```

Must NOT contain:

- AVEVA Logic

---

## Controller Layer

Purpose:

- Translate HTTP requests into service operations

Contains:

```text
PmlController.cs
ElementController.cs
```

Must NOT contain:

- AVEVA SDK calls

---

## Service Layer

Purpose:

- Application business logic
- Coordination between controllers and providers

Contains:

```text
PmlService.cs
ElementService.cs
```

---

## Provider Layer

Purpose:

- AVEVA product integration

Contains:

```text
AvevaProvider.cs
```

Only this layer should contain:

- PML Execution
- Element Queries
- Future E3D API Calls

---

# API Design

## PML APIs

### Execute PML Command

```http
POST /api/PML/Execute
```

Example Request

```json
{
  "command": "Q MDB"
}
```

Success Response

```json
{
  "success": true
}
```

Failure Response (HTTP 400; PML errors used to be reported as `success: true`)

```json
{
  "success": false,
  "error": "PML command failed: Q MDBX"
}
```

`Execute` is blocked (HTTP 403) while Nexus is in read-only mode, which is the default; see [Environment variables](#environment-variables). In writable mode it goes through the same guard as `Run` (script scan, database permissions granted in the panel): see [docs/guard-and-panel.md](docs/guard-and-panel.md).

---

### Get String Variable

```http
GET /api/PML/Variable/String/{Name}
```

Example

```http
GET /api/PML/Variable/String/MyVariable
```

Response

```json
{
  "success": true,
  "data": "Sample String"
}
```

---

### Get Real Variable

```http
GET /api/PML/Variable/Real/{Name}
```

Example

```http
GET /api/PML/Variable/Real/MyVariable
```

Response

```json
{
  "success": true,
  "data": 123.45
}
```

---

### Get Boolean Variable

```http
GET /api/PML/Variable/Boolean/{Name}
```

Example

```http
GET /api/PML/Variable/Boolean/MyVariable
```

Response

```json
{
  "success": true,
  "data": true
}
```

---

### Get Array Variable

```http
GET /api/PML/Variable/Array/{Name}
```

Example

```http
GET /api/PML/Variable/Array/MyArray
```

Response

```json
{
  "success": true,
  "data":
  [
    "Item1",
    "Item2",
    "Item3"
  ]
}
```

---

## Element APIs

### Get Element Attribute

Recommended format:

```http
GET /api/Element/Attribute
```

Query Parameters

```text
dbref==1234/5678
attribute=NAME
```

Example

```http
GET /api/Element/Attribute?dbref==1234/5678&attribute=NAME
```

Response

```json
{
  "success": true,
  "data": "/PIPE100"
}
```

---

## Generic query APIs

All responses use the standard `ApiResponse` envelope. Property names in `Data` are as shown. `dbref` values look
like `=123/45`. Unknown element types return 400 (they are checked against the real E3D types first). Attribute
values are E3D text (`350mm`, `unset`); an attribute that does not exist is `null`.

### Health

```http
GET /api/Health
```

No token required. `Data` is `"ok"`.

### Run a PML script

```http
POST /api/PML/Run
```

```json
{ "script": "!!a = |abc|\n!!n = 42", "return": ["a", "n"] }
```

Runs the lines in order and then reads the listed global variables (names without `!!`). A failing line is
recorded in `Errors` and the rest still run; the HTTP status stays 200. Plain lines run one by one. An
`if ... endif`, `do ... enddo` or `handle ... endhandle` block (nested blocks included, keywords in any case)
runs as a whole through a temporary macro file; if a line inside fails, the block stops there and is reported as
`PML block failed (lines 2-5): <first line>`. A block that is never closed, or an `endif`/`enddo`/`endhandle`
with no opening, is rejected with 400 (`... line N ...`). Comment lines (`--`) and blank lines are ignored.
`define function/method/object/form` is not supported here: PML only accepts those from files on the `PMLLIB`
path.

```json
{ "Success": true, "Data": { "Ok": true, "Errors": [], "Values": { "a": "abc", "n": 42.0 } } }
```

`Values` are typed: text, number, boolean or a list (arrays); `null` for a variable that is not defined.
Blocked (403) in read-only mode. In writable mode the script is scanned and every element it names is checked against the per-database permissions the person granted in the panel; a refusal is 403 with the reason, a write to a database that was not open for writing is a violation (409, Nexus goes read-only). See [docs/guard-and-panel.md](docs/guard-and-panel.md).

### Query elements

```http
POST /api/Element/Query
```

```json
{
  "type": "PIPE",
  "scope": "=123/45",
  "where": "(BORE GT 300)",
  "attributes": ["NAME", "BORE", ":MY-UDA"],
  "limit": 100,
  "offset": 0
}
```

`type` is required: the full type name (`EQUIPMENT`) or its short name (`EQUI`), mapped through E3D's list of
types. `scope` is a dbref or a name starting with `/` (optional; resolved through the database API like
`Element/Resolve`, so names with quotes work; 404 if it does not exist). `where` is
a PML condition (optional). It is checked, not trusted: the text inside `'...'` and `|...|` strings is treated as
data, and outside strings `;`, line breaks, `$`, `!` (PML variables), method calls and words such as `SAVEWORK`,
`DELETE`, `NEW`, `OBJECT` are rejected, as are unbalanced parentheses and unterminated strings. This is a
reasonable safeguard, not a guarantee; read-only mode should not be the only thing between an untrusted client
and the model. `limit` defaults to 100 and is capped at 1000. The result is a table:

```json
{ "Total": 4, "Offset": 0, "Limit": 100, "Columns": ["dbref", "NAME", "BORE"],
  "Rows": [ { "dbref": "=123/46", "NAME": "/PIPE-1", "BORE": "350mm" } ] }
```

### Read attributes of several elements

```http
POST /api/Element/Get
```

```json
{ "refs": ["=123/46", "=123/47"], "attributes": ["NAME", "TYPE"] }
```

Same table shape, rows in the order of `refs` (max 1000). Each ref is a dbref or a name (`/PIPE-1`); the `dbref`
column is always the resolved dbref. A ref that does not exist gives 404.

### Resolve names to dbrefs

```http
POST /api/Element/Resolve
```

```json
{ "names": ["/PIPE-1", "/14\"-P-1", "=123/46", "/MISSING"] }
```

`Data` is one entry per input, in order: `{ "Name", "Dbref", "Type" }`. `Dbref` and `Type` are `null` when nothing
matches (no 404); `Name` echoes the input. Names are looked up through the E3D database API (never placed into PML),
so names with quotes or other symbols work. Dbrefs are accepted too and normalised (`123/46` and `=0123/046` become
`=123/46`). Max 1000 names.

**Element references everywhere:** wherever an element is expected (`Element/Get` refs, `Children` and `Tree`
`dbref`, `Query` `scope`, `Attribute` `dbref`) a name starting with `/` is accepted as well as a dbref, resolved the
same way.

### Children of an element

```http
GET /api/Element/Children?dbref==123/1&type=ZONE&limit=1000
```

`type` (full or short name) and `limit` (default 1000, 1..5000, otherwise 400) are optional.
`Data`: `{ "Owner": "=...", "Children": [ { "dbref", "type", "name" } ], "Truncated": false }`; `Truncated` is
true when there are more children than `limit`.

### Element tree

```http
GET /api/Element/Tree?dbref=/SITE-1&depth=2&type=EQUI&limit=2000
```

Depth-first listing below an element in one call. `depth` 1..10 (default 2), `limit` 1..5000 (default 2000);
out-of-range values give 400. `type` (optional, full or short name) filters which items are listed; the walk still
goes through elements of other types (e.g. `type=EQUI` below a SITE lists equipment inside its zones).

```json
{ "Root": { "Dbref": "=123/1", "Type": "SITE", "Name": "/SITE-1" },
  "Items": [ { "Dbref": "=123/2", "Type": "ZONE", "Name": "/ZONE-A", "Depth": 1, "Owner": "=123/1" } ],
  "Truncated": false }
```

### Batch

```http
POST /api/Batch
```

```json
{ "requests": [
    { "method": "GET",  "path": "/api/Element/Children", "query": { "dbref": "/SITE-1" } },
    { "method": "POST", "path": "/api/Element/Get", "body": { "refs": ["/PIPE-1"], "attributes": ["BORE"] } } ] }
```

Runs up to 50 sub-requests in order through the same router, with the same read-only rules (a `PML/Run` inside a
batch still gets 403 in read-only mode). `method` is `GET` (default) or `POST`; `path` must start with `/api/` and
may carry a query string; `query` values and `body` are optional. `Data` is one `{ "Status", "Data", "Error" }` per
sub-request, in order; a failing sub-request does not fail the batch (the batch answers 200). More than 50 requests,
no requests, or a nested `/api/Batch` give 400 for the whole batch before anything runs. Use it to save HTTP
round-trips.

### Errors

A request body that is not valid JSON (or does not fit the expected shape) gives 400 `Malformed JSON body: ...`.
Error messages never contain stack traces (they are only written to the debug log).

### Attribute names of a type

```http
GET /api/Element/AttributeList?type=PIPE
```

`Data` is a list: system attributes first, then UDAs (`:NAME`).

### Session info

```http
GET /api/Session/Info
```

`Data`: `Project`, `Mdb`, `User`, `Module`, `E3dVersion`, `ReadOnly`, `GuardLocked` (read-only because of the guard while the session may still hold claims). Fields E3D cannot report are `null`.

---

# Standard API Response

## Success

```json
{
  "success": true,
  "data": {},
  "error": null
}
```

---

## Failure

```json
{
  "success": false,
  "data": null,
  "error": "Detailed error message"
}
```

---

# Error Handling Strategy

All exceptions should be handled centrally at the HTTP layer.

Controllers and Services should avoid local exception handling unless absolutely necessary.

---

## Exception Hierarchy

```text
Exception
│
└── NexusException
     │
     ├── VariableNotFoundException
     │
     └── ElementNotFoundException
```

---

## HTTP Status Codes

### Success

```text
200 OK
```

### Bad Request

```text
400 Bad Request
```

### Unauthorized

```text
401 Unauthorized        missing or wrong X-Nexus-Token (when NEXUS_TOKEN is set); Guard/Monitor routes without a panel session
```

### Forbidden

```text
403 Forbidden           PML execution while Nexus is in read-only mode, or refused by the guard; panel routes with a wrong Host/Origin
```

### Resource Not Found

```text
404 Not Found
```

### Method Not Allowed

```text
405 Method Not Allowed  e.g. GET on a POST-only endpoint
```

### Internal Error

```text
500 Internal Server Error
```

---

# Configuration

Follow the steps below to configure and start the AVEVA HTTP server.

## Prerequisites

- Ensure the AVEVA application is installed and running.
- Verify that you have access to the required PML macro files.

## Steps

### 1. Launch AVEVA

Open the AVEVA application and log in to the required project environment.

### 2. Start the HTTP Server

Load and execute the following PML macro:

```text
.\AVEVA_Nexus\AVEVA_Nexus\AVEVA_Nexus\E3DInstallationDir\pmllib\RunServer.pmlmac
```

This macro starts a lightweight HTTP server used for receiving and processing requests.

### 3. Configure Server Ports (Optional)

If required, you can modify the server port settings directly within the RunServer.pmlmac macro.

Important considerations:

- Multiple HTTP servers can be hosted on different ports.
- Only one HTTP server instance should run per AVEVA session.
- Running multiple HTTP servers within the same AVEVA session may lead to database corruption, unexpected behavior, or data integrity issues unless appropriate safeguards are implemented within this solution as a part of enhancement(Thread safety).
- If multiple server instances are required, it is recommended to use separate AVEVA sessions.

### 4. Send Requests

Once the server is running, send HTTP requests to the configured endpoint and port.

Notes:
- Ensure the configured port is available and not being used by another application.
- Verify firewall and network settings if remote access is required.
- Review server logs for troubleshooting and diagnostics.

---

## Environment variables

Read from the environment of the E3D process.

| Variable | Effect |
|---|---|
| `NEXUS_READONLY` | Read-only is **on unless this is exactly `0`**. In read-only mode `PML/Execute` and `PML/Run` answer 403; queries and variable reads keep working. |
| `NEXUS_TOKEN` | If set, every request except `GET /api/Health` must send it in the `X-Nexus-Token` header, and browser clients are allowed (CORS `*`). Required when the listener is not on `localhost`. If **not** set, any request that carries an `Origin` header (a web page in a browser) is refused with 403 and no CORS headers are sent, so other web pages cannot read the model through your browser. The token travels in clear over plain HTTP. |
| `NEXUS_UI_DISPATCH` | Where E3D work runs. Unset/`auto` (default) and `1`: on E3D's interface thread when `HostConfig.Start()` is called from a thread with a real message-loop `SynchronizationContext` (graphical session); otherwise (headless/TTY: no context, or the base one) directly on the request thread under the lock. `0`: always direct. `HostConfig.DispatchMode()` reports the result (`ui-thread` / `direct`). |
| `NEXUS_DEBUG` | `1` writes a per-request trace to the console. Lines are queued and written by a background thread (dropped if the queue fills), so a frozen console (QuickEdit "Select" mode) never blocks a request. |
| `NEXUS_PML_SANDBOX` | Folder of the PML sandbox (`/api/Sandbox/*`); default `C:\Temp\PMLRepos\_mcp_sandbox`. |
| `NEXUS_AUDIT_LOG` | JSONL audit trail written by Nexus; default `%LOCALAPPDATA%\NexusMCP\audit.jsonl`. |
| `NEXUS_PORT` | If set, the addin starts the HTTP server by itself on `http://+:<port>/` when it loads (no macro needed). Not covered by the tests yet; the supported way to start a session is still the launcher/macro. |

All calls into E3D are serialised through one lock: simultaneous requests used to crash the E3D session.

## Breaking changes (compared with the original project)

- `POST /api/PML/Execute` and `POST /api/PML/Run` return 403 unless `NEXUS_READONLY=0`.
- A failing `Execute` returns 400 (it used to answer `success: true`).
- `GET /api/PML/Variable/Array/{name}` keeps the PML order and returns every element as text.
- Variable names in the URL must match `[A-Za-z0-9_.]{1,64}`.
- Without `NEXUS_TOKEN`, requests with an `Origin` header are refused.

## Build and test

Windows, PowerShell, E3D 3.1 installed (its DLLs are used as references) and Visual Studio 2022 Build Tools
(Roslyn `csc.exe`; the .NET Framework compiler is C# 5 and cannot build this project).

```powershell
scripts\build.ps1                    # -> out\AVEVA_Nexux_Addin.dll
scripts\run-tests.ps1                # unit tests, no E3D needed
dotnet run --project tests/Nexus.Tests.Core   # the same unit tests on .NET 10 (Linux too; CI job csharp-unit-linux);
                                              # set NEXUS_PANEL_HTML to AVEVA_Nexus/AVEVA_Nexus/Panel/panel.html
scripts\install-runtime.ps1 -Runtime <runtime folder> [-Force]   # create/update a runtime from launcher\ (keeps config\projects.json)
scripts\deploy-local.ps1 -Runtime <runtime folder>             # build into versions\<version> and point current.txt at it
scripts\deploy-local.ps1 -Runtime <runtime folder> -Restart -Project <code> [-Writable]   # ... and restart the TTY session
scripts\deploy-local.ps1 -Runtime <runtime folder> -Rollback  # back to the previous version
python -m pytest tests/integration -m "not readonly"   # against a session started with -Writable
python -m pytest tests/integration -m "not writable"   # against a session started in the default read-only mode
```

The integration tests expect a running Nexus on `http://localhost:5001` (override with `NEXUS_URL` / `NEXUS_TOKEN`)
and any project that has a site with zones holding pipes (they discover their own test elements); they skip themselves when it is not reachable. `<runtime folder>` is the folder that holds the
launcher scripts for your E3D project (`Start-Nexus.ps1`, `Stop-Nexus.ps1`, `config\`, `bin\`).

Findings about the E3D APIs that shaped this design are in `docs/superpowers/notes/2026-11-05-pml-api-findings.md`.

---

# 🤝 Contributing

Contributions are welcome!
If you have ideas, improvements, or additional Add-In examples to share:

1. **Fork** the repository
2. **Create** a new feature branch
3. **Submit** a pull request

Together, we can build a stronger and more collaborative **AVEVA customization community**.

---

## 📬 Contact

For questions, feedback, or collaboration opportunities,
please **open an issue** or start a **GitHub discussion**.

---