namespace Nexus.Manager.Mcp;

/// <summary>Static markdown served as nexus://guide/pml; the text of mcp/guide.py (PML_GUIDE).</summary>
public static class Guide
{
    public const string Pml = """
> Through the Nexus Manager (phase 1) only the read tools are available: run_pml, pml_eval, save_pml,
> call_pml_function and save_work are still served by the Python MCP server.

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
""";
}
