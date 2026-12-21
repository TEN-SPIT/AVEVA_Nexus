namespace Nexus.Manager.Mcp;

/// <summary>Static markdown served as nexus://guide/pml and nexus://guide/safety; the text of mcp/guide.py
/// (PML_GUIDE, SAFETY_GUIDE), adapted to the Manager: permissions come from the Manager window and the add-in's
/// panel, not from start_e3d or NEXUS_WRITABLE_PROJECTS.</summary>
public static class Guide
{
    public const string Pml = """
# PML cheat-sheet for the Nexus MCP

## How run_pml works
- `run_pml(script, variables)` runs PML in the live E3D session. One statement per line; plain
  lines run one by one, complete `if/do/handle` blocks run as a whole.
- A failing line does NOT stop the other units: always check `Ok` and `Errors`. Each error ends
  with E3D's own message, e.g. `[E3D: PML: Function not found]`. `Log` holds what E3D printed
  (`$P` and `Q` output).
- Variables you want back must be GLOBAL (`!!x`) and named in `variables` without the `!!`.
  Local `!x` variables do not survive between lines/units. A missing variable comes back null.
- Do not use `_` in variable names: `!!r_root` is read as `!!r` (verified on E3D 3.1).
- On a graphical E3D do not put `@` in `$P` text: `$P @@0` prints just `@` (verified on E3D 3.1).
- The script runs in the person's own E3D: they see the change live in their session.
- Blocked while the session is read-only (the default): check `writable` in `list_sessions`. A write
  needs the person to switch the session to **Edición** in the Manager window (`nexus ui`) and to
  grant Write on a database in that session's **Permisos** panel. A headless session has no panel,
  so no database can be granted there. Ask the person; never try to work around a refusal.
- Wrap a multi-line edit in `if (true) then ... endif` so it stops at the first error, and start
  with `TRACE OFF` to keep `Log` short.
- `define function/method/object/form` cannot be typed in run_pml: write them with `save_pml`
  (name must start with `mcp`), run `PML REHASH` once for a NEW file, then call them with
  `call_pml_function` or from run_pml. Never `PML REHASH ALL` (refused: it rewrites shared
  pml.index files).
- `pml_eval(["1 + 2", "NAME OF /SITE-A"])` evaluates single expressions (session in Edición only).
- `save_work(db)` is the ONLY way to save. `SAVEWORK` inside run_pml is refused.

## Reading
```
Q DBNAME          -- database of the current element
Q CLAIMLIST       -- elements this session has claimed
Q REF OF /NAME
Q TYPE OF /NAME
$P some text      -- print to Log
```
Prefer the read tools (`query_elements`, `describe_element`, `element_tree`) over PML for reading.

## Modelling snippets (used live on E3D 3.1; check the result with `element_tree`)
```
NEW ZONE /MCP-ZONE
NEW EQUI /MCP-EQUI
POS E 5000 N 5000 U 0      -- position of the equipment
NEW CYLI
DIAM 1500
HEIG 3000
POS E 0 N 0 U 2500          -- primitives are positioned relative to their equipment
NEW BOX
XLEN 1800
YLEN 700
ZLEN 200
NEW DISH
DIAM 1500
HEIG 375
ORI Z IS D                  -- e.g. a bottom head pointing down
ADD /MCP-EQUI              -- add to the 3D view
REMOVE /MCP-EQUI           -- remove from the 3D view
```
Create things only in a database the person has opened for writing in the Permisos panel; see `nexus://guide/safety`.
""";

    public const string Safety = """
# Write safety rules of the Nexus Manager

The rules live in **Nexus** (the add-in inside E3D), not in the Manager. The Manager only forwards your
requests to the session you chose; when Nexus refuses one, you get its message unchanged. Read it, it says
what to do.

1. **You edit the person's live session.** `run_pml` runs inside the E3D the person is working in: they see
   each change as it happens. Confirm the session (`session_info`: project, MDB, module) before any write,
   and say it to the person.
2. **Permissions are granted by the person, never by you.** Two switches, both theirs:
   - per session, **Lectura / Edición** in the Manager window (`nexus ui`). A session in Lectura is refused
     by the Manager before anything is sent;
   - per database, **BLOCKED / VALUE_ONLY / WRITE** in that session's **Permisos** panel (the Permisos button
     of the Manager window). Without WRITE on a database, Nexus refuses any script that touches it (403).
   There is no tool to turn Nexus on, switch a session to Edición or grant a database: ask the person. Never
   ask for a database to be opened on a production project without their say-so, and do not try to get
   around a refusal.
3. **Read-only by default.** Nexus comes on read-only. The guard detects a write outside the granted
   databases and locks Nexus to read-only (409 "violation"), but it does not undo it: the changes stay in the
   session until the person discards them in the panel. Tell the person when that happens; do not retry.
4. **Saving.** `save_work(db)` is the only way to commit: Nexus saves ONE database and releases ALL the
   claims of the session. The save commits every unsaved edit in that database, including the person's own
   manual edits, and releasing the claims also covers the person's claimed elements. Changes in other
   databases stay unsaved. Only save after the person said yes, naming the database and why; one database
   per call.
5. **Scripts are scanned.** `run_pml`, `pml_eval`, `call_pml_function` and the content of `save_pml` are
   checked by Nexus before they run (for example `SAVEWORK`, macros, command expansion, file I/O and
   references to databases that are not open for writing are refused). `run_pml` returns the real E3D
   messages in `Log`, plus `Warnings` and `Violations` when Nexus reports any.
6. **Claims.** Edited elements stay claimed by the session until `save_work`.
7. **Credentials.** Never ask for or pass a password.
8. **Sandbox.** `save_pml` only accepts files named `mcp...` defining a single `mcp...` thing.

Recommended flow for a change: read first, plan (elements and database), small `run_pml` steps, verify with
`element_tree` / `get_attributes`, show the person, and only after their yes `save_work`.
""";
}
