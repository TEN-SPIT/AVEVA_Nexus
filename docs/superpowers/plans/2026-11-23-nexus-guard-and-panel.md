# Nexus Guard and Control Panel Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Move all write enforcement from the Python MCP into Nexus (C#), with per-database, per-session permissions granted from a web panel that Nexus serves, plus live monitoring.

**Architecture:** Pure-logic classes (scan, permission state, reference check, run watch, audit, panel auth) live in the add-in without `Aveva.*` references and are unit-tested by `tests/Nexus.Tests`. E3D access goes through new `IAvevaProvider` members (real in `AvevaProvider`, in-memory in `FakeProvider`). `SimpleHttpServer` serves `/panel` and the new routes. The Python MCP ends as a forwarder with no rules.

**Tech Stack:** C# (.NET Framework, Roslyn csc via `scripts/build.ps1`), `HttpListener`, Newtonsoft.Json 13, a self-contained HTML/JS page embedded as a resource; Python 3 + pytest (`uv run pytest` in `mcp/`) for the MCP side.

**Spec:** `docs/superpowers/specs/2026-11-23-nexus-guard-and-panel-design.md`. Executors read it first.

## Global Constraints

- E3D 3.1; .NET Framework add-in loaded by PML.NET; `HttpListener`; no new third-party dependencies.
- The panel is one self-contained HTML file embedded in the DLL: no CDN, no external fonts.
- Pure logic must not reference `Aveva.*` (`scripts/run-tests.ps1` compiles every `.cs` except `Addin\`, `Config\HostConfig.cs`, `Integration\AvevaProvider.cs`, `Properties\AssemblyInfo.cs`; a pure file that references Aveva breaks the test build).
- All E3D calls go through `AvevaGate`.
- Existing routes, `ReadOnlyMode`, token and CORS behaviour keep working. CORS exception: same-origin requests from `/panel` to `/panel`, `/api/Guard/*`, `/api/Monitor/*` are accepted even without `NEXUS_TOKEN`.
- Permissions: states BLOCKED (default), VALUE_ONLY, WRITE per database; CATA-type databases start VALUE_ONLY, everything else BLOCKED; in memory only; cleared on MDB opened/closed and on Nexus stop. `ReadOnlyMode` stays the master switch.
- A reference to a name that does not exist yet is skipped (creation by name); a provider exception while resolving refuses the script. Max 200 distinct references per script. Max 50 `DELETE` statements per script.
- Panel nonce: single use, valid 60 s. Cookie: HttpOnly, SameSite=Strict. State polled every 2 s. Host header must be `localhost:<port>` or `127.0.0.1:<port>`.
- Repo docs and code comments in English; panel UI text in Spanish, in one string table (`const T = {...}` at the top of the page script).
- Commit after each task. Commit message ends with the attribution line from the session system reminder. Do not push.

## Review Focus

Inputs and conditions the spec implies that no feature task would exercise by itself; each has a test in the task named in brackets.

1. A script that creates an element by a name that does not exist yet (`NEW EQUI /BRAND-NEW`) must run, not be refused. [Task 3]
2. Scripts with CRLF line endings, accented names (`/BOMBA-ÁREA`), tabs, and a 10 000-character line must scan without exceptions and with the same verdicts as LF input. [Task 2]
3. A grant or panic arriving while a run is in flight: the run keeps the state snapshot it started with; the change applies from the next run. [Task 6]
4. A panel request naming a database that is not in the current MDB (stale tab after an MDB switch), a second tab, a replayed or expired nonce, a wrong `Host` header, or a cookie from a previous Nexus process: refused with 409/401/403, never applied. [Task 9 for nonce, cookie, Host; Task 10 for the stale database]
5. Nexus busy (the gate times out) while the panel polls: `/api/Monitor/State` answers with the last snapshot marked `stale: true`, never hangs and never 500s. [Task 11]

---

### Task 1: Live spikes in E3D (decides later tasks)

**Files:**
- Create: `AVEVA_Nexus/AVEVA_Nexus/Integration/SpikeProbe.cs` (throwaway; deleted at the end of this task)
- Create: `docs/superpowers/notes/2026-11-23-guard-spikes.md`

**Interfaces:**
- Produces: the note answering the six questions of the spec section "To verify live", with the exact API calls that worked. Later tasks use it for `AvevaProvider` bodies.

- [ ] **Step 1:** Add a throwaway route `GET /api/Debug/Spike` (only when env `NEXUS_SPIKE=1`) that returns: for each `Db` of `MDB.CurrentMDB.GetDBArray()` its `Name`, `Type`, `IsReadOnly`, `HasChangedThisSession`; subscribes (once) to `DatabaseService.Claim`, `Changes`, `MDBOpened`, `MDBClosed` and appends `(event, thread id, db name of the element, UTC)` to an in-memory list returned by the route.
- [ ] **Step 2:** Build with `scripts/build.ps1`, deploy as a new version with `scripts/deploy-local.ps1 -Runtime <runtime> -Version spike` and start E3D graphical on the test project with `NEXUS_SPIKE=1` and a writable session (the user opens E3D; ask the user, do not start it from the MCP).
- [ ] **Step 3:** Run, via `run_pml`, a script that does `NEW SITE`, `CLAIM` and one attribute change in a test database, then read `/api/Debug/Spike`. Record: (a) DB list fields; (b) whether `Claim`/`Changes` fired during the run, on which thread, and whether their args give the element and its `Db`; (c) how to list unsaved changed elements of one DB (try `DbUserChanges` from the `Changes` args, then PML `Q CLAIMLIST`); (d) whether other sessions of the MDB can be listed (search the API xml `Aveva.Core.Database.xml` and try `Q` commands); (e) compare `MDB.SaveWork(new[]{db}, "msg")` + `MDB.ReleaseAll()` with `SAVEWORK <db>` + `UNCLAIM ALL` on a test DB: both must leave no claims; (f) `MDB.CurrentMDB.FindElement("/NAME")` returns the same element as PML `/NAME`.
- [ ] **Step 4:** Write findings into the note, each answer marked "verified" or "not possible", plus the consequence for the plan (for example "Sessions tab shows only this session"). Delete `SpikeProbe.cs` and the route.
- [ ] **Step 5:** Commit the note. `git add docs/superpowers/notes/2026-11-23-guard-spikes.md && git commit -m "docs: live spikes for the Nexus guard"`

---

### Task 2: `PmlScan` (pure static scan, port plus new rules)

**Files:**
- Create: `AVEVA_Nexus/AVEVA_Nexus/Scripts/PmlScan.cs`
- Test: `tests/Nexus.Tests/PmlScanTests.cs`

**Interfaces:**
- Produces (namespace `AVEVA_Nexus.Scripts`):
  - `public static string Forbidden(string text)`: reason string or `null`.
  - `public static bool HasSaveCommand(string text)`
  - `public static IList<string> References(string text)`: distinct `=123/45` and `/NAME` tokens in order.
  - `public static bool UsedForEditing(string text, string token)`: token after `CE|INCLUDE|INCL|REORDER|CLAIM|EXTRACT` or in an assignment `=` (not `==`, `!=`, `<=`, `>=`), not followed by `[\w.\-]`.
- Port source: `mcp/pml_dev.py:41-114` (clean, `_SAVE_CMD`, statement-start, macro, synonym, expansion, file I/O, rehash all, alpha log) and `mcp/write_guard.py:33,65-84` (reference regex, editing use). Keep the same refusal texts.

- [ ] **Step 1: Write failing tests.** `PmlScanTests.RunAll()` runs every case of `BYPASSES` and `LEGIT` ported verbatim from `mcp/tests/test_guard_bypass.py` (script text in, `Forbidden` non-null or `HasSaveCommand`/`Forbidden` null). Add: `Check.Equal(null, PmlScan.Forbidden("Q MDB"), ...)`; refused: `"import 'System.IO'"`, `"using namespace 'System.IO'"`, `"QUIT"`, `"EXIT"`, `"FINISH"`, `"MDB /OTHER"`, `"LOCK"`, `"ADD DB X"`, `"REMOVE DB X"`, `"DELETE SITE /S1"`, `"DELETE ZONE /Z1"`, `"DELETE WORLD"`, 51 lines of `"DELETE EQUI /E1"`; allowed: `"DELETE EQUI /E1"` (50 of them), `"$P quit now"`, `"-- exit"`, `"!lock = 1"`, `"!x = |import|"`. References: `References("CE /A\n!x = =12/34 + 5/6")` equals `["/A","=12/34"]`. `UsedForEditing("CE /SPEC", "/SPEC")` true, `UsedForEditing("PSPEC /SPEC", "/SPEC")` false, `UsedForEditing("!x = /SPEC", "/SPEC")` true, `UsedForEditing("CE /SPEC/ITEM", "/SPEC")` true.
- [ ] **Step 2:** Run `powershell -File scripts/run-tests.ps1`. Expected: build fails or `PmlScanTests` fail (`PmlScan` not defined).
- [ ] **Step 3: Implement `PmlScan`** per the interface. Cleaning blanks `|..|`, `'..'`, `".."` and cuts `--` and `$*` comments; `$P` text dropped. New statement-start rules: `^(import|using\s+namespace|quit|exit|finish|lock)\b`, `^mdb\s+\S`, `^(add|remove)\s+db\b`, `^delete\s+(site|zone|world)\b`; delete counting is per whole script (count lines whose cleaned text matches `^delete\b` after statement-start). Input is normalised (`\r\n` to `\n`, tabs to spaces) before scanning.
- [ ] **Step 4:** Run `powershell -File scripts/run-tests.ps1`. Expected: `N passed, 0 failed`. Include a test that a 10 000-character line and `"/BOMBA-ÁREA"` do not throw (Review Focus 2).
- [ ] **Step 5: Commit** `feat(guard): PmlScan, the PML scan ported to C# with new rules`.

---

### Task 3: `GuardState` and `ReferenceCheck` (pure)

**Files:**
- Create: `AVEVA_Nexus/AVEVA_Nexus/Guard/GuardState.cs`, `AVEVA_Nexus/AVEVA_Nexus/Guard/ReferenceCheck.cs`, `AVEVA_Nexus/AVEVA_Nexus/Models/DbInfo.cs`
- Test: `tests/Nexus.Tests/GuardStateTests.cs`, `tests/Nexus.Tests/ReferenceCheckTests.cs`

**Interfaces:**
- Produces (namespace `AVEVA_Nexus.Guard`):
  - `public enum DbState { Blocked, ValueOnly, Write }`
  - `public sealed class DbInfo { string Name; string Type; string Access; bool IsReadOnly; bool HasChanged; }` (in `AVEVA_Nexus.Models`)
  - `public sealed class GuardState`: `static GuardState Current`; `void Reset(IEnumerable<DbInfo> dbs)` (CATA type, case-insensitive, becomes ValueOnly; others Blocked); `DbState Get(string db)` (unknown db: Blocked); `bool Has(string db)`; `void Set(string db, DbState state)` (throws `NexusException` 409 if `!Has(db)`; 400 if db is `IsReadOnly` and state is Write); `void PanicAll()` (everything not ValueOnly-by-default goes Blocked; ValueOnly stays); `IList<KeyValuePair<string, DbState>> Snapshot()`; `GuardState Clone()` (immutable copy for a run).
  - `public static class ReferenceCheck { public const int MaxReferences = 200; public static string Evaluate(string script, Func<string, string> dbOf, GuardState state); }` returns `null` or a refusal message. `dbOf(token)` returns the database name, `null` when the element does not exist, and may throw (propagates: caller refuses).

- [ ] **Step 1: Write failing tests.** GuardState: default states after `Reset` with `PI/DESI/X` (DESI), `CATADMIN/SPEC` (CATA) give Blocked and ValueOnly; `Set("PI/DESI/X", Write)` then `Get` is Write; `Set("NOPE", Write)` throws 409; `PanicAll` turns Write to Blocked and keeps `CATADMIN/SPEC` ValueOnly; `Clone` is unaffected by later `Set`. ReferenceCheck (fake `dbOf` from a dictionary): script `CE /A` with `/A` in a Write db gives `null`; in a Blocked db gives a message containing `/A` and the db name; `PSPEC /SPEC` with `/SPEC` ValueOnly gives `null`; `CE /SPEC`, `!x = /SPEC`, `INCLUDE /SPEC` give a message containing `read-only`; `NEW EQUI /BRAND-NEW` with `dbOf` returning `null` gives `null` (Review Focus 1); 201 distinct references give a message containing `Split`; `dbOf` throwing `InvalidOperationException` propagates.
- [ ] **Step 2:** Run `powershell -File scripts/run-tests.ps1`. Expected: FAIL (types not defined).
- [ ] **Step 3: Implement** both classes; `GuardState` is thread-safe (lock). `Evaluate` uses `PmlScan.References` and `PmlScan.UsedForEditing`; ValueOnly is judged before Write, as `read_dbs` wins today.
- [ ] **Step 4:** Run the tests. Expected: all pass.
- [ ] **Step 5: Commit** `feat(guard): GuardState and ReferenceCheck`.

---

### Task 4: Provider seam for databases, parking, saving and claims

**Files:**
- Modify: `AVEVA_Nexus/AVEVA_Nexus/Integration/IAvevaProvider.cs`, `AVEVA_Nexus/AVEVA_Nexus/Integration/AvevaProvider.cs`, `tests/Nexus.Tests/FakeProvider.cs`
- Test: `tests/Nexus.Tests/FakeProviderGuardTests.cs`

**Interfaces:**
- Produces on `IAvevaProvider`:
  - `DbInfo[] ListDatabases();`
  - `string DbOf(string reference);` null if the element does not exist; throws if the database cannot be determined.
  - `string CurrentDb();` null if unknown.
  - `void ParkAtWorld();`
  - `void SaveWork(string db);` saves that database only and releases this session's claims; throws `NexusException(400)` with E3D's message on failure.
  - `void DiscardChanges(string db);` (`MDB.QuitWork(new[]{db})`).
  - `string[] ClaimedRefs();`
  - `string[] ChangedElements(string db);` null if Task 1 found no way.
  - `void SetTouchListener(Action<string, string> onTouch);` called with `(dbName, "claim"|"change")` for every E3D claim or change event, on the thread that raised it.
  - `void SetMdbListener(Action onMdbChanged);` called on `DatabaseService.MDBOpened`/`MDBClosed` (Task 10 resets `GuardState` with it). FakeProvider: `ChangeMdb()` helper invokes it.
- FakeProvider additions: `Databases` list builder `AddDb(name, type, access = "MULTIWRITE")`, `Element.Db` assignment (`Add(..., db)`), `Parked` bool, `Saved` list, `Discarded` list, `Claimed` list, `Touch(db, kind)` helper that invokes the listener, and a `OnRun` hook so a test can call `Touch` while `RunScript` executes.

- [ ] **Step 1: Write failing tests** in `FakeProviderGuardTests`: `DbOf("/A")` returns the db given at `Add`; unknown name returns null; `ParkAtWorld()` sets `Parked`; `SaveWork("X")` records `X`; `SetTouchListener` receives `("X","claim")` when `OnRun` calls `Touch`.
- [ ] **Step 2:** Run `powershell -File scripts/run-tests.ps1`. Expected: build error (members missing).
- [ ] **Step 3:** Add the interface members and the FakeProvider implementation. Implement `AvevaProvider` bodies from the Task 1 note: `ListDatabases` from `GetDBArray()`; `DbOf` via `MDB.CurrentMDB.FindElement` then the element's `Db` (the same call the existing `ResolveRef` uses at `AvevaProvider.cs:182-195`); `ParkAtWorld` and `CurrentDb` via the existing `$P NXMARK`-free PML only if the note says the API cannot do it; event subscription in `SetTouchListener` (once, guarded). Wrap every call in `AvevaGate.Run`.
- [ ] **Step 4:** Run the unit tests (pass) and `powershell -File scripts/build.ps1` (the real DLL compiles).
- [ ] **Step 5: Commit** `feat(guard): provider seam for databases, saving, claims and touch events`.

---

### Task 5: Audit log (pure)

**Files:**
- Create: `AVEVA_Nexus/AVEVA_Nexus/Guard/AuditLog.cs`
- Test: `tests/Nexus.Tests/AuditLogTests.cs`

**Interfaces:**
- Produces: `public sealed class AuditEntry { DateTime Utc; string Tool; string Project; string Mdb; string Status; string ScriptSha256; string ScriptHead; string Detail; }`; `public static class AuditLog { static void Append(AuditEntry e); static IList<AuditEntry> Recent(int max = 200); static string PathFor(Func<string,string> env); static void ResetForTests(string path); }`.
- Format is the one of `mcp/audit.py`: JSONL, keys `ts` (ISO, seconds, UTC), `tool`, `project`, `mdb`, `status`, `script_sha256`, `script_head` (first 200 chars), `detail` (first 300). Path: `NEXUS_AUDIT_LOG`, else `%LOCALAPPDATA%\NexusMCP\audit.jsonl`. A write failure is swallowed (logged with `NexusLogger`), never thrown. Ring buffer of 200.

- [ ] **Step 1: Write failing tests:** append two entries to a temp file, file has two lines whose JSON has the keys above and `script_sha256` is 64 hex chars for a script; `Recent()` returns them newest first; 250 appends keep 200 in `Recent`; unwritable path does not throw and `Recent` still has the entry.
- [ ] **Step 2:** Run tests, expect FAIL.
- [ ] **Step 3:** Implement with `Newtonsoft.Json` and a lock.
- [ ] **Step 4:** Run tests, expect pass.
- [ ] **Step 5: Commit** `feat(guard): audit log with ring buffer`.

---

### Task 6: `GuardedRun` pipeline in `PmlService` and run-time violation watch

**Files:**
- Create: `AVEVA_Nexus/AVEVA_Nexus/Guard/RunWatch.cs`, `AVEVA_Nexus/AVEVA_Nexus/Guard/Violation.cs`
- Modify: `AVEVA_Nexus/AVEVA_Nexus/Services/PmlService.cs`, `AVEVA_Nexus/AVEVA_Nexus/Models/RunResult.cs`, `AVEVA_Nexus/AVEVA_Nexus/Controllers/PmlController.cs`
- Test: `tests/Nexus.Tests/GuardedRunTests.cs`

**Interfaces:**
- Consumes: `PmlScan`, `ReferenceCheck`, `GuardState`, `AuditLog`, `IAvevaProvider` members of Task 4, `ReadOnlyMode`.
- Produces:
  - `public sealed class Violation { DateTime Utc; string Db; string Kind; string Detail; bool Acknowledged; }`
  - `public sealed class RunWatch { static RunWatch Current; IDisposable Begin(GuardState snapshot); IList<Violation> Pending(); IList<Violation> All(); void Acknowledge(); void OnTouch(string db, string kind); }` Inside a `Begin` window, `OnTouch` for a database whose snapshot state is not Write adds a Violation and calls `ReadOnlyMode.SetWritable(false)`; outside a window it does nothing.
  - `RunResult` gains `List<string> Warnings`, `List<Violation> Violations` and `string Log`.
  - `RunRequest` gains `bool Log`. When true, after the scan and before running, `PmlService` wraps the script with `ALPHA LOG /<file>` ... `ALPHA LOG END` (file in `%TEMP%\NexusMCP\logs\<guid>.log`; if that path contains a space, skip the capture and set `Log = "(not captured: temp path has spaces)"`), reads the file afterwards into `RunResult.Log` and deletes it, and drops from `Errors` any `PML command failed: ALPHA LOG` entry. This moves `mcp/pml_dev.py:133-155` (`run_with_log`) into Nexus: the MCP can no longer inject `ALPHA LOG` itself because `PmlScan` refuses it. The file reading goes behind a small `ILogFiles` seam (`string NewPath(); string ReadAndDelete(string path)`) so tests need no disk.
  - `PmlService.Run(string body)` and `Execute(string body)`: after the existing validation, in order: `ReadOnlyMode.EnsureWritable()` (already there in the controller); `PmlScan.Forbidden` (throws `NexusException(message, 403)`); `ReferenceCheck.Evaluate` with `dbOf = provider.DbOf` on a `GuardState.Current.Clone()` snapshot (throws 403, or 500 `Cannot verify which databases the script touches` if `DbOf` throws); run inside `RunWatch.Begin(snapshot)`; afterwards if `provider.CurrentDb()` is null or not Write, `provider.ParkAtWorld()` and add a warning; audit every call (`status` ok / refused / pml_errors / violation).

- [ ] **Step 1: Write failing tests** with `FakeProvider` (`Providers.Factory` set) and `GuardState.Current.Reset` + `Set`: script naming a Blocked db element gives `NexusException` with `StatusCode == 403` and the provider `RunScript` not called; `SAVEWORK` gives 403 and no run; legit script runs and `Ok` is true; `dbOf` throwing gives a failure and no run; current db Blocked after run gives `Parked == true` and a warning; a run during which `OnRun` calls `Touch("PI/DESI/OTHER","claim")` (Blocked) gives `RunResult.Violations.Count == 1`, `ReadOnlyMode.IsOn == true` afterwards, and `RunWatch.Current.Pending().Count == 1`; the same `Touch` outside a run adds nothing; **Review Focus 3**: inside a run, calling `GuardState.Current.Set(db, Write)` from the `OnRun` hook does not stop the violation of that run (the run uses its snapshot); each call appends one `AuditLog` entry.
- [ ] **Step 2:** Run tests, expect FAIL.
- [ ] **Step 3:** Implement. In `Providers`-based construction, `PmlService` registers `provider.SetTouchListener(RunWatch.Current.OnTouch)` once.
- [ ] **Step 4:** Run tests (pass) and `scripts/build.ps1` (compiles).
- [ ] **Step 5: Commit** `feat(guard): scan, reference check, parking and violation watch in PML/Run`.

---

### Task 7: Commit gate `POST /api/Work/Save`

**Files:**
- Create: `AVEVA_Nexus/AVEVA_Nexus/Services/WorkService.cs`, `AVEVA_Nexus/AVEVA_Nexus/Controllers/WorkController.cs`
- Modify: `AVEVA_Nexus/AVEVA_Nexus/Http/Router.cs` (new module `Work`), `AVEVA_Nexus/AVEVA_Nexus/AVEVA_Nexus.csproj` (every task adds `Compile Include` entries for the files it creates; this task adds its own)
- Test: `tests/Nexus.Tests/WorkServiceTests.cs`, extend `tests/Nexus.Tests/RouterTests.cs`

**Interfaces:**
- Produces: `WorkService.Save(string body)` with body `{"db": "<name>"}` returning `{"saved": "<db>", "claimsReleased": true}`. Rules: `ReadOnlyMode.EnsureWritable()`; db name must match `^[A-Za-z0-9_\-./]+$` (400); `GuardState.Current.Get(db) == Write` else 403 `Database '<db>' is not writable (state <state>)`; then `provider.SaveWork(db)`; audit `save_work`. Route: `POST /api/Work/Save`; any other method 405.

- [ ] **Step 1: Write failing tests:** Write db saves and `FakeProvider.Saved` contains it; ValueOnly and Blocked give 403 with no save; read-only mode gives 403; bad name `a b` gives 400; `GET /api/Work/Save` gives 405 via `Router`.
- [ ] **Step 2:** Run tests, expect FAIL.
- [ ] **Step 3:** Implement following `PmlController`/`PmlService` structure.
- [ ] **Step 4:** Run tests, expect pass; run `scripts/build.ps1`.
- [ ] **Step 5: Commit** `feat(guard): commit gate POST /api/Work/Save`.

---

### Task 8: Sandbox routes (port of `save_pml`, `delete_pml`, `list_pml`)

**Files:**
- Create: `AVEVA_Nexus/AVEVA_Nexus/Services/SandboxService.cs`, `AVEVA_Nexus/AVEVA_Nexus/Controllers/SandboxController.cs`
- Modify: `AVEVA_Nexus/AVEVA_Nexus/Http/Router.cs` (module `Sandbox`)
- Test: `tests/Nexus.Tests/SandboxServiceTests.cs`

**Interfaces:**
- Produces: `POST /api/Sandbox/Save {kind, name, content}`, `POST /api/Sandbox/Delete {kind, name}`, `GET /api/Sandbox/List`. Port `mcp/pml_dev.py:28-60,150-215` exactly: folder from `NEXUS_PML_SANDBOX` (default `C:\Temp\PMLRepos\_mcp_sandbox`), `kind` in the same table (folder, extension, name pattern), name validated, max 100 000 bytes, content must be encodable as cp1252, content scanned with `PmlScan.Forbidden` (refusal 403 `Test code refused: <reason>`). Save and delete need `ReadOnlyMode.EnsureWritable()`? No: they only write files in the sandbox (same as the MCP today), so they work in read-only mode, as `pml_dev.py:14` states. List returns `{ sandbox, files[] }`. `SandboxService` takes the folder in its constructor for tests.

- [ ] **Step 1: Write failing tests** with a temp folder: save a function, file exists with cp1252 content; `savework` inside content gives 403 and no file; bad kind 400; bad name 400; 100 001 bytes 413; delete removes it; list shows relative paths; path traversal name `..\x` gives 400.
- [ ] **Step 2:** Run tests, expect FAIL.
- [ ] **Step 3:** Implement the port; read `pml_dev.py` `_KINDS`, `_NAME` and `save`/`delete`/`list_files` first and copy their rules.
- [ ] **Step 4:** Run tests, expect pass.
- [ ] **Step 5: Commit** `feat(guard): sandbox routes ported from the MCP`.

---

### Task 9: Panel authentication (pure) and server hardening

**Files:**
- Create: `AVEVA_Nexus/AVEVA_Nexus/Http/PanelAuth.cs`
- Modify: `AVEVA_Nexus/AVEVA_Nexus/Http/CorsPolicy.cs`, `AVEVA_Nexus/AVEVA_Nexus/Http/RouteContext.cs`, `AVEVA_Nexus/AVEVA_Nexus/Http/SimpleHttpServer.cs`, `AVEVA_Nexus/AVEVA_Nexus/Config/HostConfig.cs`
- Test: `tests/Nexus.Tests/PanelAuthTests.cs`, extend `tests/Nexus.Tests/CorsPolicyTests.cs`

**Interfaces:**
- Produces:
  - `public sealed class PanelAuth { string IssueNonce(DateTime utcNow); string RedeemNonce(string nonce, DateTime utcNow); bool IsValidCookie(string cookie); void Revoke(); }` Nonce: 32 random bytes hex, single use, valid 60 s; `RedeemNonce` returns a cookie value (32 random bytes hex) or null; a new `PanelAuth` instance (new Nexus process or `Revoke`) invalidates old cookies.
  - `public static bool CorsPolicy.IsSameOriginPanelRequest(string origin, string host, string path, int port)`: true only for origin `http://localhost:<port>` or `http://127.0.0.1:<port>`, a host header of the same form, and path equal to `/panel` or starting with `/api/Guard/` or `/api/Monitor/`.
  - `public static bool RequestGuards.IsLocalHostHeader(string host, int port)`.
  - `RouteContext.PanelSession` (bool).
  - `HostConfig.OpenPanel()` `[PMLNetCallable]`: issues a nonce and starts the default browser on `<Prefix>panel?nonce=<nonce>` (`Process.Start` with `UseShellExecute`).
- A request with a valid panel cookie skips the `X-Nexus-Token` check on `/api/Work/Save`, `/api/Guard/*` and `/api/Monitor/*` (the panel has no token); any other route still needs the token when `NEXUS_TOKEN` is set.
- SimpleHttpServer behaviour: `GET /panel?nonce=` redeems and answers 302 to `/panel` with `Set-Cookie: nexus_panel=<cookie>; HttpOnly; SameSite=Strict; Path=/`; without a valid cookie `/panel` and `/api/Guard/*` answer 401; `/api/Monitor/State` is allowed with a valid cookie only; wrong `Host` answers 403 on those paths; sets `RouteContext.PanelSession` from the cookie.

- [ ] **Step 1: Write failing tests:** nonce redeems once (second time null); nonce at +61 s returns null; unknown nonce null; cookie from `RedeemNonce` is valid, a random string is not, a cookie of an old `PanelAuth` instance is not (**Review Focus 4**); `IsSameOriginPanelRequest("http://localhost:5001","localhost:5001","/panel",5001)` true, with origin `http://evil.com` false, host `localhost.evil.com:5001` false, path `/api/Element/Get` false, `/api/Guard/Set` true, `/api/Monitor/State` true.
- [ ] **Step 2:** Run tests, expect FAIL.
- [ ] **Step 3:** Implement the pure classes; wire `SimpleHttpServer` (the pure helpers are testable; the listener wiring is checked in Task 13).
- [ ] **Step 4:** Run tests (pass), `scripts/build.ps1` (compiles).
- [ ] **Step 5: Commit** `feat(panel): one-time nonce and cookie authentication, host and origin checks`.

---

### Task 10: Guard routes (`/api/Guard/*`)

**Files:**
- Create: `AVEVA_Nexus/AVEVA_Nexus/Controllers/GuardController.cs`, `AVEVA_Nexus/AVEVA_Nexus/Services/GuardService.cs`
- Modify: `AVEVA_Nexus/AVEVA_Nexus/Http/Router.cs` (module `Guard`; `RequirePanel(context)` refuses with 401 when `!context.PanelSession`)
- Test: `tests/Nexus.Tests/GuardServiceTests.cs`, extend `RouterTests.cs`

**Interfaces:**
- Produces, all `POST`, all need `PanelSession`:
  - `/api/Guard/Set {db, state}` state in `blocked|valueonly|write`; 409 if db not in the current MDB; 400 for a bad state.
  - `/api/Guard/Mode {writable: bool}` calls `ReadOnlyMode.SetWritable`.
  - `/api/Guard/Panic {}` calls `GuardState.Current.PanicAll()` and `ReadOnlyMode.SetWritable(false)`.
  - `/api/Guard/Acknowledge {}` calls `RunWatch.Current.Acknowledge()` (does not re-enable writing by itself).
  - `/api/Guard/Discard {db}` calls `provider.DiscardChanges(db)`; allowed for any db of the MDB, always audited.
  - Every grant, panic, mode change, acknowledgement and discard is appended to `AuditLog` with `tool = "panel"`.
- `GuardState.Current` is reset from `provider.ListDatabases()` at start (`HostConfig.Start`) and on `MDBOpened`/`MDBClosed` (subscribed in `AvevaProvider`).

- [ ] **Step 1: Write failing tests:** each route with `PanelSession = false` gives 401 and changes nothing; `Set` to write is reflected in `GuardState.Current.Get`; `Set` for an unknown db gives 409; `Panic` leaves read-only on and Write dbs Blocked; `Discard` records the db in `FakeProvider.Discarded`; every route appends an audit entry with tool `panel`.
- [ ] **Step 2:** Run tests, expect FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run tests, expect pass.
- [ ] **Step 5: Commit** `feat(panel): guard routes for permissions, mode, panic, acknowledge and discard`.

---

### Task 11: Monitor state `/api/Monitor/State`

**Files:**
- Create: `AVEVA_Nexus/AVEVA_Nexus/Services/MonitorService.cs`
- Modify: `AVEVA_Nexus/AVEVA_Nexus/Http/Router.cs` (module `Monitor`, GET, needs `PanelSession`)
- Test: `tests/Nexus.Tests/MonitorServiceTests.cs`

**Interfaces:**
- Produces `MonitorService.State()` returning `{ stale, mode: "read-only"|"edit", session {project, mdb, user, module, e3dVersion, port}, databases: [{name, type, access, isReadOnly, state, hasChanged, changed: [..]|null}], claims: [..], sessions: [..], activity: [AuditEntry...], violations: [Violation...], serverTimeUtc }`. It reads through the provider under a timeout of 1500 ms (use `Task.Run` + `Wait`); on timeout or exception returns the last good snapshot with `stale = true`; with no snapshot yet returns an empty one with `stale = true` (never throws). `sessions` and `changed` follow the Task 1 note (empty list or `null` when not possible).

- [ ] **Step 1: Write failing tests:** state lists databases with their guard state; `FakeProvider` made to block (`OnList` hook sleeping 3 s) gives `stale == true` with the previous snapshot (**Review Focus 5**); first call with a throwing provider gives an empty stale snapshot; activity comes from `AuditLog.Recent`; unacknowledged violations appear.
- [ ] **Step 2:** Run tests, expect FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run tests, expect pass.
- [ ] **Step 5: Commit** `feat(panel): monitor state with stale fallback`.

---

### Task 12: The panel page

**Files:**
- Create: `AVEVA_Nexus/AVEVA_Nexus/Panel/panel.html`, `AVEVA_Nexus/AVEVA_Nexus/Http/PanelPage.cs`
- Modify: `scripts/build.ps1` (add `/resource:"<src>\Panel\panel.html",AVEVA_Nexus.Panel.panel.html`), `AVEVA_Nexus/AVEVA_Nexus/AVEVA_Nexus.csproj` (`EmbeddedResource`), `AVEVA_Nexus/AVEVA_Nexus/Http/SimpleHttpServer.cs` (serve `GET /panel`)
- Test: `tests/Nexus.Tests/PanelPageTests.cs` (the source file path is passed by `run-tests.ps1` through env `NEXUS_PANEL_HTML`)

**Interfaces:**
- Produces: `PanelPage.Html()` returns the embedded resource text (or, when env `NEXUS_PANEL_HTML` is set, the file at that path, for tests and quick edits).
- Page contract: header with project, MDB, version, port, mode toggle, panic button; four tabs Permisos, Cambios, Sesiones, Actividad (the chosen layout B of the visual companion: tab bar with counts); Permisos groups databases by `type`, each row with name, access, a three-state selector, pending-change count and a Save button that posts `/api/Work/Save` (the panel session also needs to call it, so `Work/Save` accepts either the API token or a panel session); a group-level "set all" selector; Cambios lists per db the changed elements or "no disponible"; Sesiones lists sessions or "solo esta sesion"; Actividad lists audit entries newest first, violations in red with Acknowledge and Discard buttons. Polls `/api/Monitor/State` every 2000 ms; shows a "datos antiguos" banner when `stale`; no external requests; text from the `T` table; works at 900 px width.

- [ ] **Step 1: Write failing tests:** `PanelPage.Html()` contains `id="tab-permisos"`, `id="tab-cambios"`, `id="tab-sesiones"`, `id="tab-actividad"`, the string `/api/Monitor/State`, and contains no `http://` or `https://` URL except inside comments (assert none matches `src="http` or `href="http`).
- [ ] **Step 2:** Run tests, expect FAIL.
- [ ] **Step 3:** Write `panel.html` (vanilla JS, no framework) and `PanelPage`; edit `scripts/run-tests.ps1` to set `NEXUS_PANEL_HTML` to the source file before running the exe.
- [ ] **Step 4:** Run unit tests (pass) and `scripts/build.ps1`; confirm the resource is embedded: `[Reflection.Assembly]::LoadFile(<dll>).GetManifestResourceNames()` lists `AVEVA_Nexus.Panel.panel.html`.
- [ ] **Step 5: Commit** `feat(panel): the panel page, embedded in the DLL`.

---

### Task 13: Wire-up, PML button and live verification in E3D

**Files:**
- Modify: `pmllib/NexusMCP/` (add a "Panel" button to the existing form/UIC calling `HostConfig.OpenPanel()`; follow how `Start`/`Stop` are called there), `AVEVA_Nexus/AVEVA_Nexus/Config/HostConfig.cs` (reset `GuardState` at `Start`)
- Create: `tests/integration/test_guard_live.py` (pytest, same style as `tests/integration/test_pml.py`; skipped without a live Nexus)

**Interfaces:**
- Consumes everything above.

- [ ] **Step 1: Write the live integration tests** (they need a writable session on the test MDB, `NEXUS_URL` as in `conftest.py`): with all dbs Blocked a `PML/Run` that names an existing element gives 403; the test obtains a panel cookie by reading the nonce from the environment variable `NEXUS_TEST_NONCE` (set by the person who clicked the button) and redeems it; after `Set write` for the test db, `PML/Run` creating a site by name runs and `Work/Save` saves it; `Work/Save` on a Blocked db gives 403; `SAVEWORK` in a script gives 403; after `Panic`, a run gives 403; a script that edits an element of a Blocked db through a computed name (`!n = '/X'` then `CE $!n`) is refused by the scan, and when forced past it (a function saved in the sandbox is not available: use a pre-existing helper) the touch listener produces a violation.
- [ ] **Step 2:** Build, deploy as a new version (`scripts/deploy-local.ps1`), ask the user to open E3D graphical, start Nexus with the panel button and click Panel. Run the live tests; open the panel in the browser (Claude in Chrome) and check the four tabs against the visual layout, the grants, the stale banner (block the UI thread with a long PML run), panic, and that `curl -X POST /api/Guard/Set` without the cookie gives 401.
- [ ] **Step 3:** Record results in `docs/superpowers/notes/2026-11-23-guard-live-results.md` (what passed, what differs from the spec).
- [ ] **Step 4: Commit** `test(guard): live verification of the Nexus guard and panel`.

---

### Task 14: MCP becomes a forwarder

**Files:**
- Modify: `mcp/server.py`, `mcp/ops.py`, `mcp/pml_dev.py`, `mcp/guide.py`, `mcp/README.md`, `launcher/config/projects.example.json`, `mcp/e3d_launcher.py` (stop reading `write_dbs`/`read_dbs`)
- Delete: `mcp/write_guard.py`, `mcp/tests/test_write_guard.py`, `mcp/tests/test_guard_bypass.py`
- Test: `mcp/tests/test_forwarding.py`

**Interfaces:**
- Consumes: `POST /api/PML/Run`, `POST /api/Work/Save`, `POST /api/Sandbox/Save|Delete`, `GET /api/Sandbox/List`.
- Produces: `run_pml`, `pml_eval`, `call_pml_function` build their script as today and call `nexus_client.call("POST", "/api/PML/Run", ...)` with `"log": true` (the log capture now lives in Nexus, Task 6; `pml_dev.run_with_log` loses its `ALPHA LOG` wrapping and just sends `log: true`); `save_work(db)` calls `/api/Work/Save`; `save_pml`/`delete_pml`/`list_pml` call the sandbox routes; Nexus' 403 message is raised as `ToolError` unchanged. `stop_e3d` keeps its claims check but gets the claims from `POST /api/PML/Run` with `Q CLAIMLIST` (it is not a guard). `pml_dev.py` keeps only what builds scripts or talks to Nexus; the scan and sandbox file code are removed. The `nexus://guide/safety` text says the rules live in Nexus and are controlled from the panel.

- [ ] **Step 1: Write failing tests** (`test_forwarding.py`, with a fake `nexus_client.call` recording requests): `run_pml("CE /A")` posts to `/api/PML/Run` and returns Nexus' data; a 403 from Nexus becomes `ToolError` with the same message; `save_work("PI/DESI/X")` posts `{"db":"PI/DESI/X"}` to `/api/Work/Save`; `save_pml` posts to `/api/Sandbox/Save`; importing `write_guard` raises `ModuleNotFoundError`.
- [ ] **Step 2:** Run `cd mcp && uv run pytest tests/test_forwarding.py -q`. Expected: FAIL.
- [ ] **Step 3:** Implement; remove the files listed; update the tests that referenced removed code (`test_ops.py`, `test_robustness.py`, `test_e3d_launcher.py`, `test_stop_guard.py`) so they assert forwarding instead of local checks.
- [ ] **Step 4:** Run `cd mcp && uv run pytest -q`. Expected: all pass.
- [ ] **Step 5: Commit** `refactor(mcp): remove the guard, forward to Nexus`.

---

### Task 15: Documentation and registry

**Files:**
- Modify: `README.md` (root), `mcp/README.md`, `pmllib/NexusMCP/README.md`
- Vault (Catalan, via the `nexus-docs` skill): update `AVEVA Nexus MCP - Arquitectura i API.md` (new routes), `AVEVA Nexus MCP - Bitàcola.md` (decisions, problems, spike findings), the ficha *Estat actual* and *Tasques*, and the diary line.

- [ ] **Step 1:** Document the routes, the permission model, the panel, its security limit (stated in the spec) and the removal of `write_dbs`/`read_dbs` from the MCP.
- [ ] **Step 2:** Run `powershell -File scripts/run-tests.ps1` and `cd mcp && uv run pytest -q`; both green.
- [ ] **Step 3: Commit** `docs: Nexus guard and panel`.
