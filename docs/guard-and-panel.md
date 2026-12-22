# Nexus guard and control panel

Nexus (the add-in inside E3D) is the only place where write rules live. Every client of the HTTP API (the
Python MCP server, curl, any other tool) is constrained the same way. The person sitting in the live E3D session
grants permissions from a web panel that Nexus itself serves.

Design: `docs/superpowers/specs/2026-11-23-nexus-guard-and-panel-design.md`.
Open items: `docs/superpowers/notes/2026-11-23-guard-open-items.md`.

## Status

The pure logic (scan, reference check, guard state, panel authentication, routing) is covered by the unit tests
(`scripts/run-tests.ps1`). The calls that go to the E3D API are marked `// UNVERIFIED live in E3D 3.1` in
`Integration/AvevaProvider.cs` and have **not** been tried in a live E3D yet: `ListDatabases`, `DbOf` (element to
database), `CurrentDb`, `ParkAtWorld`, `SaveWork`, `DiscardChanges`, `ClaimedRefs`, `ChangedElements`, and the claim/change
and MDB-change event listeners (`SetTouchListener`, `SetMdbListener`). Verified live on 2026-11-24 (E3D 3.1.8, staging session): the Nexus start, the panel (login by one-time link, tabs, per-database
states), the static scan refusals, the run-time claim/change events (a script that created an element in a blocked database was
caught and switched Nexus to read-only) and `ClaimedRefs` (after a fix: E3D leaves a STRING, not an ARRAY, when there are no
claims). **Fixed, not yet re-checked live:** `DiscardChanges`. `QuitWork(Db[])` alone returned true but the created
elements survived: it only marks the work as abandoned, and the session drops it at the next `GetWork`. Discard now runs
`QuitWork`, then `GetWork` on that database, then checks that the database has no unsaved user changes left
(`Guard/DiscardSequence.cs`), and reports an error otherwise. Still unverified: `SaveWork`, `ChangedElements`.
The panel offers Discard only next to a violation.

Until they are verified, treat the guard as
untested in a real session. Nothing here describes behaviour that the code does not have.

## Permission states

Per database of the current MDB, in memory only (`GuardState`):

| State | Meaning |
|---|---|
| `BLOCKED` | A script may not name any element of this database. |
| `VALUE_ONLY` | An element may be named as a value (`PSPEC /A150`, `Q ... OF`), but not after `CE`, `INCLUDE`/`INCL`, `REORDER`, `CLAIM`, `EXTRACT`, nor on the right of `=`. |
| `WRITE` | May be edited and saved. Refused (400) for a database that E3D reports as read-only. |

- Catalogue databases (specifications live in them too; the E3D API calls the type `Catalogue`, PML calls it `CATA`) and
  databases that E3D holds read-only start as `VALUE_ONLY`; every other database starts `BLOCKED`.
- *Permitir edición* in the Nexus window sets every database that E3D does not hold read-only to `WRITE`. In Design the
  catalogues are read-only in E3D and stay `VALUE_ONLY`; in Paragon the ones the user can write are opened.
- Grants belong to the session. They are reset to the defaults when the MDB changes and cleared when Nexus is stopped
  (`HostConfig.Stop()` also revokes every panel cookie). Nothing is persisted.
- Master switch: Nexus starts read-only (`NEXUS_READONLY` is on unless it is exactly `0`). While it is on,
  `PML/Execute`, `PML/Run` and `Work/Save` answer 403 whatever the database states say. The panel toggles it
  (`Guard/Mode`); so does the mode control of the E3D form (`HostConfig.SetWritable`).
- Panic (`Guard/Panic`): every database goes back to its default state (`BLOCKED`, or `VALUE_ONLY` for catalogue and read-only databases) and the
  master switch goes to read-only.

## Opening the panel

The **Panel** button of the NexusMCP form in E3D (also `!!nexuspanel()`) calls `HostConfig.OpenPanel()`. It creates a random
one-time nonce valid for 60 seconds and opens `http://localhost:<port>/panel?nonce=...` in the default browser. Nexus
redeems the nonce (once) for a random cookie `nexus_panel` (`HttpOnly; SameSite=Strict; Path=/`) and redirects to
`/panel`. Without a valid cookie, `/panel` and the Guard and Monitor routes answer 401. The page is one HTML file embedded
in the DLL (no external resources). Its text is Spanish, in one string table.

## The four tabs

- **Permisos (Permissions):** databases grouped by type; a state selector per database; a Save button (calls `Work/Save`)
  enabled when the database has changes; the mode switch (read-only / edit) and the panic button in the header.
- **Cambios (Changes):** per database, whether it has unsaved changes and the changed elements as E3D reports them; plus the claims.
- **Sesiones (Sessions):** this session only (user, module, project/MDB). Other sessions are not listed: there is no source for them yet.
- **Actividad (Activity):** the last audit entries (runs, refusals, saves, grants) and the violations, with the
  Acknowledge button and, per violation, Discard (with confirmation).

The page polls `GET /api/Monitor/State`. E3D is read with a 1.5 s timeout; if it is busy, the last good snapshot comes back
with `stale: true` (mode, guard states, violations and activity are always current).

## What the guard refuses

Applies to `PML/Run` and `PML/Execute`, and (rules 1 to 10) to the content of sandbox files. It is best effort: PML can build
commands at run time, so no static scan proves a script harmless. Text inside strings (`|..|`, `'..'`, `".."`) and
comments (`--`, `$*`) is ignored, and so are the words of `$P free text`. Rules of `Scripts/PmlScan.cs`, in the order checked:

1. any bare word starting with `SAV` (`SAVEWORK` and abbreviations); saving goes only through `Work/Save`;
2. `$M` (macro) as a statement;
3. `$S` (synonym) as a statement;
4. `$!x` / `$!!x` as a statement (a command built from a variable);
5. file I/O: `object FILE`, `object ...IO`, and the methods `.open(`, `.readfile(`, `.writefile(`, `.readline(`, `.writeline(`,
   `.readrecord(`, `.writerecord(`, `.copyfile(`, `.deletefile(`, `.appendfile(`;
6. `PML REHASH ALL` (rewrites shared `pml.index` files; `PML REHASH` alone is fine);
7. `ALPHA LOG` (Nexus uses it itself to capture the log);
8. `import`, `using namespace`, `QUIT`, `EXIT`, `FINISH`, `LOCK` as a statement;
9. `MDB <name>`, `ADD DB`, `REMOVE DB`;
10. `DELETE SITE|ZONE|WORLD`; and more than 50 `DELETE` statements in one script (a count of statements, not of
    elements; the limit is a constant, not configurable).

Other limits for runs: 500 lines per script; 200 distinct element references (`=123/45` or `/NAME`); a script that
cannot be scanned (including a 2 s regex timeout) is refused. The re-check of read-only mode, the scan, the reference check
and the run itself happen inside one `AvevaGate` entry.

11. `NEW|CREATE SITE|WORLD` while any Design database is not open for writing (409): the command names no database, E3D
    chooses one, and in a live test it chose a blocked one. Create the top-level element by hand, or set every Design
    database to Write first.

### Reference checks and read-only databases

Every `=123/45` and `/NAME` token is resolved to its database with the E3D API (`IAvevaProvider.DbOf`) and judged against a
copy of the grants taken when the run starts:

- `BLOCKED` or unknown database: the script is refused (403).
- `VALUE_ONLY`: refused only where the token is used for editing (see the table above).
- `WRITE`: allowed.
- A name that does not exist yet resolves to nothing and is skipped (it is a creation, as in `NEW EQUI /X`).
- If E3D cannot tell (the provider throws) the script is refused with 500: the check fails closed.
- `/SPEC/ITEM` is cut to `/SPEC` by the reference extraction (fail closed).

## Commit gate

`POST /api/Work/Save {"db": "NAME"}` saves one database. It requires the master switch to allow writing and that database
to be `WRITE` (checked at the start and again just before saving). It calls `MDB.SaveWork` for that database, which
also releases all of the session's claims; the answer is `{saved, claimsReleased: true}`. A save also commits any
pending changes the person made by hand in that database. `SAVEWORK` inside scripts stays refused.

## Sandbox

Test PML lives in one folder (`NEXUS_PML_SANDBOX`, default `C:\Temp\PMLRepos\_mcp_sandbox`), subfolders `fnc`, `obj`, `frm`.
Rules: kind is `function`, `object` or `form`; the name is lowercase, starts with `mcp`, then letters, digits and `_`
(at most 44 characters); the file defines exactly one thing and its name equals the file name; at most 100 000 bytes; the
content passes the same scan as above (checked at save time because a saved function runs later, with no run-time scan of
its body); the content must fit cp1252. Saving executes nothing, so the Sandbox routes work in read-only mode. They need the
API token (when one is set) and no panel session.

## Violations

While a Nexus run executes, the UI thread is busy, so any claim or change event belongs to that run. If it touches a database
that was not `WRITE` in the run's snapshot (or whose database is unknown), Nexus records a **violation**, writes it to the
audit log, switches to read-only, and reports it to the caller: HTTP 409 when the run failed, or `Violations` in the
result otherwise. Changes already made are **not** discarded automatically (the guard never touches work in the
session on its own). The panel shows the violation in red; the person can **Acknowledge** it and can **Discard** the changes
of that database (`Guard/Discard`, a human action). The confirmation warns that Discard (`QuitWork`) throws away **every**
unsaved change of the session in that database, so the person's own unsaved manual changes there are lost too.

The PML global `!!nexusHost` (object `HostConfig`) is for the person's own E3D interface. Its `Start`, `Stop`, `SetPrefix`,
`OpenPanel` and `SetWritable(true)` are refused (403) while any Nexus run is active, and `SetWritable(true)` is also refused while
a violation is unacknowledged. The scan additionally refuses scripts that mention `nexusHost` / `HostConfig` and `SYSCOM`.

Acknowledging does not make Nexus writable again: the person does that with the mode switch. `GET /api/Session/Info` reports
`GuardLocked: true` while Nexus is read-only and the session may still hold claims (a writable run or a violation happened
since the last successful save); only a successful `Work/Save` clears that. After every run, if the current element is
in a database that is not `WRITE`, the session is moved to the WORLD.

## Audit log

JSON Lines appended by Nexus (the MCP appends its own start/stop lines to the same file): `NEXUS_AUDIT_LOG`, default
`%LOCALAPPDATA%\NexusMCP\audit.jsonl`. Fields: `ts` (UTC), `tool` (`run_pml`, `pml_execute`, `save_work`, `panel`),
`project`, `mdb`, `status` (`ok`, `refused`, `violation`, `pml_errors`, `error`); for scripts `script_sha256` and
`script_head` (first 200 characters); `detail` (first 300 characters) when present. Refusals are logged. A failure to write the
file is logged and swallowed; the entry stays in the in-memory ring (200 entries) that feeds the Activity tab. Do not put
secrets in scripts: the head is stored.

## HTTP routes

"Token" means the `X-Nexus-Token` header when `NEXUS_TOKEN` is set (nothing is checked when it is not set). "Panel" means a
valid panel cookie, a local `Host`, and (when sent) a same-origin `Origin` and `Sec-Fetch-Site`; the panel sends no token.

| Method | Path | Who may call | Returns |
|---|---|---|---|
| GET | `/api/Health` | anyone | status, version, gate state |
| GET | `/panel` | panel (`?nonce=` redeemed once: 302 and cookie) | the embedded HTML page |
| POST | `/api/Guard/Set` `{db, state}` | panel only | `{db, state}`; state is `blocked`, `valueonly` or `write` |
| POST | `/api/Guard/Mode` `{writable}` | panel only | `{writable}` (master switch) |
| POST | `/api/Guard/Panic` | panel only | `{panic: true}` |
| POST | `/api/Guard/Acknowledge` | panel only | `{acknowledged: true}` |
| POST | `/api/Guard/Discard` `{db}` | panel only | `{discarded: db}` |
| GET | `/api/Monitor/State` | panel only | stale, mode, session, databases (state, changed), claims, sessions, activity, violations |
| POST | `/api/Work/Save` `{db}` | token, or panel (no token needed) | `{saved, claimsReleased}`; 403 unless the database is `WRITE` |
| POST | `/api/PML/Run` | token | `RunResult`: Ok, Errors, Values, Log, Warnings, Violations; 403 read-only or refused; 409 violation |
| POST | `/api/PML/Execute` | token | `{success}`; same guard as Run |
| GET | `/api/PML/Variable/{String,Real,Boolean,Array}/{name}` | token | the variable |
| POST | `/api/Sandbox/Save` `{kind, name, content}` | token | `{Path, Bytes}` |
| POST | `/api/Sandbox/Delete` `{kind, name}` | token | `{Deleted, Path}` |
| GET | `/api/Sandbox/List` | token | `{Sandbox, Files}` |
| POST | `/api/Element/Query`, `/Get`, `/Resolve` | token | read routes (root README) |
| GET | `/api/Element/Children`, `/Tree`, `/AttributeList`, `/Attribute` | token | read routes (root README) |
| GET | `/api/Session/Info` | token | project, MDB, user, module, version, `ReadOnly`, `GuardLocked` |
| POST | `/api/Batch` | token | up to 50 read sub-requests; Guard, Monitor and Work are refused inside a batch |

A Guard route called with the API token alone answers 401 (and is audited); Monitor answers 401 without a panel
session. A panel route with a wrong `Host` or a foreign `Origin` answers 403.

## Security model and limits

The guard stops **accidental** use and an **AI client granting itself** permissions. The client may know the API token, but the
grant routes accept only a panel cookie, and a cookie is obtained only from the nonce that the button in the E3D session
creates. All rules run in Nexus, so a client that bypasses the MCP is constrained equally.

What it does **not** stop:

- **Another process running as the same user.** The nonce is on the browser's command line for up to 60 s, where any
  process of that user can read it; the cookie sits in the browser's profile; that user's programs can drive the
  browser. Such a process can obtain a panel session and grant itself anything.
- The same user can also use E3D directly, change the environment (`NEXUS_READONLY`) or call the add-in's `HostConfig`.
- The static scan is best effort; PML built at run time may escape it. The run-time claim/change watch and the commit gate
  are the second line: unsaved changes in a non-`WRITE` database cannot be saved through Nexus, but they are not undone
  automatically.
- Nexus listens on `localhost` by default (it requires `NEXUS_TOKEN` for any other prefix); traffic is plain HTTP. Without a
  token, a browser `Origin` is refused, except the panel's own same-origin calls. The `Host` header must be local (against DNS
  rebinding). The panel page is served with a restrictive Content-Security-Policy, `no-store` and frame denial.
- There are no per-user accounts, no persisted grants and no remote panel access.
