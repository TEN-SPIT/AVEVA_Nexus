"""Static markdown served as MCP resources (nexus://guide/pml and nexus://guide/safety).

Everything here is backed by the README, the tool docstrings or the rules in Nexus. Anything that
comes from general PML/E3D knowledge and was not checked against this server is marked
"(unverified)".
"""

PML_GUIDE = """\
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
- Blocked while Nexus is read-only (the default): check `session_info`. A write needs a graphical
  E3D session where the person has switched Nexus to writable and granted Write on a database in the
  Nexus panel. A headless session has no panel, so no database can be granted there: headless
  editing is not available until the headless mode is redesigned. Ask the person; never try to
  work around a refusal.
- `define function/method/object/form` cannot be typed in run_pml: write them with `save_pml`
  (name must start with `mcp`), run `PML REHASH` once for a NEW file, then call them with
  `call_pml_function` or from run_pml. Never `PML REHASH ALL` (refused: it rewrites shared
  pml.index files).
- `pml_eval(["1 + 2", "NAME OF /SITE-A"])` evaluates single expressions (writable session only).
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
Create things only in a database the person has opened for writing in the Nexus panel; see `nexus://guide/safety`.
"""

SAFETY_GUIDE = """# Write safety rules of the Nexus MCP

The rules live in **Nexus** (the add-in inside E3D), not in this MCP. The MCP only forwards your
requests; when Nexus refuses one, you get its message unchanged. Read it, it says what to do.

1. **Permissions are granted by the person, in the Nexus panel.** There is nothing to configure in
   the MCP. The person chooses, per session and per database, what may be written. Never ask for a
   database to be opened on a production project without their say-so, and do not try to get
   around a refusal.
2. **Read-only by default.** Nexus starts read-only. Writing needs the person, in the panel of a
   graphical session: they switch Nexus to writable and grant Write per database. A headless session
   has no panel, so no database can be granted Write there (headless editing is not available until
   the headless mode is redesigned). The guard detects a write outside the granted databases and
   locks Nexus to read-only, but it does not undo it: the changes stay in the session until the
   person discards them in the panel.
3. **Saving.** `save_work(db)` is the only way to commit: Nexus saves ONE database and releases ALL
   the claims of the session. The save commits every unsaved edit in that database, including the
   person's own manual edits, and releasing the claims also covers the person's claimed elements.
   Changes in other databases stay unsaved and vanish when the session stops. Tell the user which
   database you save and why, before calling it.
4. **Scripts.** `run_pml`, `pml_eval`, `call_pml_function` and the content of `save_pml` are checked
   by Nexus before they run (for example `SAVEWORK`, macros, command expansion, file I/O and
   references to databases that are not open for writing are refused). `run_pml` returns the real
   E3D messages in `Log`, plus `Warnings` and `Violations` when Nexus reports any.
5. **Claims.** Edited elements stay claimed by the session until `save_work`. `stop_e3d` refuses
   while claims are pending unless `force=true` (only with the user's explicit say-so).
6. **Credentials.** Never ask for or pass a password; `start_e3d` takes it from the credential
   store or a dialog on the user's screen.
7. **Sandbox.** `save_pml` only accepts files named `mcp...` defining a single `mcp...` thing.

Recommended flow for a change: plan, run_pml, verify with `element_tree` / `get_attributes`, show
the user, and only then `save_work`.
"""
