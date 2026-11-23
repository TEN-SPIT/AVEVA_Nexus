# Nexus guard and control panel: design

Status: DRAFT, waiting for approval. Project 1 of 3 (see "Order of work").
Date: 2026-11-23. Branch: to be created from `main` (the current `feat/model-audit` has unrelated uncommitted work).

## Intent and why

Today the write guard lives in the Python MCP server (`mcp/write_guard.py`, `mcp/pml_dev.py`). Nexus itself only
knows one global switch (`ReadOnlyMode`). Consequences: any client that talks to Nexus directly (curl, a UTCP
client, another tool) bypasses every rule, and the permissions are a static file (`write_dbs` in `projects.json`)
that nobody can see or change while E3D is running.

The owner wants the opposite: **Nexus is the only place with rules**, the MCP server (or whatever replaces it) has
none, and the person sitting in the live E3D session decides, per database and per session, what may be written,
from a web panel that Nexus itself serves, where they can also watch what changes.

## Goals

1. All enforcement runs inside Nexus (C#, in the E3D process). Every client is equally constrained.
2. Write permission is per database, **valid for the current E3D session only**: it starts blocked and dies with
   the session or when the MDB changes. Nothing is persisted.
3. A web page served by Nexus (`/panel`) with four tabs: Permissions, Changes, Sessions, Activity. Databases are
   grouped by database type (DESI, CATA, PROP, ...). See "DBsets".
4. The panel is the only way to grant permission. The client of the API (Claude, the MCP, curl) cannot grant
   itself anything.
5. Live monitoring of what a Nexus run changes, claims, and refused attempts.
6. The Python MCP server ends up as a thin pass-through with no rules (final step of this project).

## Non-goals

- The headless mode (E3D started without a window by `start_e3d`) and the E3D user/permissions question. Live
  session only. `start_e3d`/`stop_e3d` and `projects.json` launcher fields stay as they are.
- The model data-quality audit (`audit_*` tools): read-only, moves later (project 3).
- UTCP manual and client experiment (project 2).
- Persisting grants, per-user accounts, remote access to the panel (it is local only).
- Rust. The E3D connection and guard must be .NET; there is no Rust part.

## Anti-goals (would make this a failure even if it works)

- Any path by which the API client can grant or widen permission without the human.
- Discarding or touching changes the human made by hand in the graphical session.
- A guard that fails open: if Nexus cannot determine the database of an existing reference (the provider throws),
  the script is refused.

## Constraints

- E3D 3.1, .NET Framework add-in loaded by PML.NET; `HttpListener`; no new third-party dependencies; the panel is
  one self-contained HTML file embedded in the DLL (E3D machines may have no internet; no CDN).
- Pure logic stays free of `Aveva.*` references so the existing unit-test runner (`tests/Nexus.Tests`) can compile
  it; Aveva access goes through `IAvevaProvider` (with `FakeProvider` for tests).
- All E3D calls keep going through `AvevaGate` (UI thread in graphical sessions).
- Existing routes, `ReadOnlyMode`, token and CORS behaviour keep working. The CORS rule "refuse any browser Origin
  when there is no token" must get an exception for same-origin requests from `/panel`.

## Approaches considered

1. **Everything in Nexus (chosen).** Panel, state, enforcement and events all in the add-in. Life cycle equals the
   E3D session; real-time data from E3D events without PML; one source of truth. Cost: C# work, redeploy the DLL,
   can only be fully tested in E3D.
2. Panel inside the Python MCP process. Faster to iterate, but the MCP is started by the AI client, not by E3D, so
   there is no panel without it, one panel per client session, no E3D events, and the rules stay outside Nexus.
   Rejected: against the stated goal.

## Design

### Permission model

Per database (`Db` of the current MDB), one of:

| State | Meaning |
|---|---|
| BLOCKED (default) | A script may not name elements of this DB at all. |
| VALUE_ONLY | May be named as a value (`PSPEC /A150`, `SPREF`, `Q ... OF`), never after `CE`, `INCLUDE`, `REORDER`, `CLAIM`, `EXTRACT` or in a PML assignment. Never saved. Equivalent to today's `read_dbs`. |
| WRITE | May be edited and saved. |

`ReadOnlyMode` stays as the master switch: nothing runs if it is on, whatever the DB states say. The panel header
shows and toggles it. DB states are held in memory by a new `GuardState` (pure logic), cleared on `MDBClosed`/
`MDBOpened` and on Nexus stop. Calls: CATA-type databases start as VALUE_ONLY (they are needed as values and are
never writable by default); everything else starts BLOCKED.

### Enforcement points (all in C#)

1. **PML/Run and PML/Execute.** Refused unless the master switch is off-read-only. Then, in order:
   - static scan, a port of `forbidden_in_writable` (`SAVEWORK`/`SAV*`, `$M`, `$S`, `$!x` as a command, file I/O,
     `ALPHA LOG`, `PML REHASH ALL`) plus new rules: `import`/`using namespace` (PML.NET reaches `System.IO`),
     session/admin commands (`QUIT`, `EXIT`, `FINISH`, `MDB`, `LOCK`, `ADD/REMOVE DB`), and `DELETE` of
     SITE/ZONE/WORLD level (see "Deletes");
   - reference check: every `=123/45` and `/NAME` is resolved with the database API (`MDB.FindElement`, then the
     element's `Db`), no PML log trick, and judged against the DB states. A name that does not exist yet is skipped
     (it is a creation, as in `NEW EQUI /X`); only an inability to resolve (the provider throws) refuses the script;
   - the scan text cleaning (strings and comments blanked) is ported as is.
2. **Claim and change events.** While `AvevaGate` is executing a Nexus run, any `DatabaseService.Claim` or
   `Changes` event belongs to that run (the UI thread is busy, the human cannot interleave). If it touches a DB
   that is not WRITE: record a **violation**, add it to the run result, show it red in the panel, and switch Nexus
   to read-only until the human acknowledges in the panel. Changes already made are NOT discarded automatically
   (anti-goal: never touch the human's work); the panel offers "Discard changes in DB X" as a human action.
3. **Commit gate.** `POST /api/Work/Save {db}`: only a WRITE database; runs the save and releases claims
   (today: `SAVEWORK <db>` then `UNCLAIM ALL`, implemented in Nexus as `MDB.SaveWork` + `ReleaseAll`; the builder may use `MDB.SaveWork(Db[])`/`ReleaseAll` if verified).
   `SAVEWORK` inside scripts stays refused. Panel shows a Save button per DB with pending changes.
4. **Sandbox.** `save_pml`/`delete_pml`/`list_pml` move to `POST/GET /api/Sandbox/*` with the same rules as today
   (fixed folder, validated names, 100 KB, same scan on the content). They must move in this project: a function
   saved in the sandbox and called later runs code the run-time scan never sees, so the scan at save time is part
   of the guard.
5. **Parking.** After a run, if the current element is in a non-WRITE DB, move to WORLD (`CE /*`), as today.
6. **Deletes.** Block `DELETE` at SITE/ZONE/WORLD level, and cap elements deleted per run (default 50,
   configurable by env). Call: this is a new rule, not a port.
7. **Audit.** Nexus appends to the same JSONL audit log (same fields as `mcp/audit.py`) and keeps a ring buffer of
   recent entries for the Activity tab. Refused attempts are logged.

### Panel and its security

- `GET /panel` serves the embedded page; `GET /api/Monitor/State` (polled every 2 s) returns DBs with state,
  changed flag, claims, sessions, recent activity. State is read through `AvevaGate` with a short timeout and falls
  back to the last cached snapshot marked `stale` if E3D is busy.
- Grant routes (`POST /api/Guard/...`: set DB state, toggle master switch, acknowledge violation, discard changes,
  panic) require a **panel session cookie**. The E3D button (`HostConfig.OpenPanel()`) creates a one-time nonce
  (valid 60 s, single use) and opens `http://localhost:<port>/panel?nonce=...`; Nexus swaps it for an HttpOnly,
  SameSite=Strict cookie. The API token and the MCP do not give access to grant routes. Host header must be the
  local one (against DNS rebinding); same-origin Origin accepted only for `/panel` and `/api/Guard|Monitor`.
- Honest limit: this stops accidental grants and casual use by the AI client; it does not stop someone who can read
  the browser's process arguments within the 60 s or the browser's cookie store. State it in the docs.
- Panic button: all DBs to BLOCKED and master switch to read-only, one click.

### Panel content (chosen layout: tabs)

- **Permissions:** databases grouped by type; each row: name, access mode (MULTIWRITE...), state selector
  (BLOCKED / VALUE_ONLY / WRITE), pending-change count, Save button. Group-level "set all" control.
- **Changes:** per DB, whether it has unsaved changes and which elements (source to verify, see below).
- **Sessions:** this session (user, module, since) and other sessions on the MDB if E3D exposes them.
- **Activity:** runs, refused attempts with reason, saves, grants, violations.
- Header: project, MDB, E3D version, port, read-only/edit mode, panic button. UI text in Spanish in one string
  table so it can be translated later (my call).

### DBsets

The E3D API has no `DBset` class. Group by database type via `MDB.GetDBArray(DbType)`. If the owner means another
grouping (admin-level DB sets or teams), it is a follow-up once we know where that data can be read.

### MCP after this project

`run_pml`, `call_pml_function`, `pml_eval`, `save_work`, `save_pml`, `delete_pml`, `list_pml` become forwards to
the routes above, with Nexus' refusal message passed through. `write_guard.py`, the scan in `pml_dev.py`,
`write_dbs`/`read_dbs` handling are removed. Read tools and the audit tools are untouched.

## To verify live in E3D 3.1 (spikes the builder must do first)

1. `MDB.CurrentMDB.GetDBArray()` returns the DBs with name, type, `IsReadOnly`, `HasChangedThisSession`.
2. `DatabaseService.Claim` / `Changes` fire synchronously on the UI thread during a Nexus run, and their args
   identify the element (to find its `Db`).
3. How to list the unsaved changed elements of a DB (`DbUserChanges`, or `Q CLAIMLIST`).
4. Whether other sessions on the MDB can be listed at all; if not, the Sessions tab shows only this one plus the
   claimant of claimed elements.
5. `MDB.SaveWork(Db[])` vs `SAVEWORK <db>`; both must release claims correctly.
6. Resolving `/NAME` with `MDB.FindElement` gives the same element the PML `/NAME` would.

## Order of work

1. This project: guard and per-session permissions in Nexus, then panel, then monitoring, then MCP pass-through.
2. Nexus publishes a UTCP manual; experiment connecting a client; decide the bridge.
3. Audit as a command-line tool, and removal of the remaining logic from the MCP.

## Left to the builder

Class layout, JSON shapes of the new routes, how the page is embedded and refreshed, exact regexes for the new scan
rules (test vectors: port every case in `mcp/tests/test_guard_bypass.py` and `test_write_guard.py`), the nonce
store, and the plan for the order of tasks inside this project.
