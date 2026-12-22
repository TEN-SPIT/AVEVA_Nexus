# Nexus guard: open items (2026-11-23)

## Live verification pending (E3D 3.1)

The unit tests use `FakeProvider`. These `AvevaProvider` members are marked `// UNVERIFIED live in E3D 3.1` and have
never run in a real session; each has a matching spike in the design spec ("To verify live"):

- `ListDatabases` (names, type, `IsReadOnly`, `HasChangedThisSession`)
- `DbOf` (find an element by `=n/m` or `/NAME`, then its `Db`; behaviour for names that do not exist)
- `CurrentDb` and `ParkAtWorld`
- `SaveWork` (`MDB.SaveWork(Db[], ...)` plus `ReleaseAll`; does it release the claims and report errors correctly)
- `DiscardChanges`
- `ClaimedRefs` and `ChangedElements` (how to list unsaved changed elements)
- `SetTouchListener` (claim/change events: synchronous on the UI thread during a run, and do they identify the element's database)
- `SetMdbListener` (grants reset on MDB change)

Also untried live: the panel in a real browser against a real session, `HostConfig.OpenPanel()` from the E3D form, and
whether other sessions on the MDB can be listed (the Sessions tab shows only this session).

## Planned next

- Project 2: publish a UTCP manual from Nexus, try a client, decide the bridge, and retire the Python MCP (it is now a forwarder).
- Project 3: the model audit as a command-line tool; remove the remaining logic from the MCP.
- Postponed on purpose: the headless mode (`start_e3d` TTY) and the E3D user/permissions question. The guard is for a live
  graphical session; in headless sessions `GuardState` and the panel have no human to grant anything.

## Limitations found while documenting

- The delete cap is 50 `DELETE` statements per script (a constant in `PmlScan`), not "elements deleted per run, configurable by env" as the spec says.
- Panic restores each database's default state, so catalogue and read-only databases stay `VALUE_ONLY` (the spec said "all BLOCKED").
- Acknowledging a violation does not make Nexus writable again; the person must switch the mode. `GuardLocked` clears only on a successful save.
- The refusal texts in `PmlScan` still mention the MCP tool names (`save_work`, `run_pml`); harmless, but they say "tool" where the caller may be raw HTTP.
- A reference to a name that does not exist is skipped (creation). A typo in an existing element's name therefore reads as a creation.
- `/SPEC/ITEM` references are cut to `/SPEC` (fail closed, may refuse more than necessary).
- A graphical session's manual changes are saved too when Nexus saves a database (the save is per database).
- The panel text is Spanish only (one string table). Panel and API are plain HTTP on localhost.
- `docs/nexus-mcp-escritura.drawio` and `.png` (and the architecture diagram) predate the guard move into Nexus and still show the guard in the MCP; they were not regenerated.
- The Python guide text (`mcp/guide.py`) and tool docstrings are code, not Markdown; they were checked against the code and match, but "changes in other databases vanish when the session stops" is E3D behaviour that was not tested here.
- The security limits (same-user process can read the 60 s nonce or the cookie) are documented in `docs/guard-and-panel.md`; there is no mitigation planned in this project.
