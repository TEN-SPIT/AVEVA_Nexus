---
name: nexus-pml
description: PML rules verified on AVEVA E3D 3.1 for writing or reviewing PML that Nexus will run (scripts, functions, sandbox files). Use when the user asks to write, fix or explain PML for E3D, or asks Claude to run PML or change the model through Nexus (run_pml, pml_eval, call_pml_function, save_pml).
---

# PML through Nexus

The Nexus Manager has the write tools: `run_pml`, `pml_eval`, `call_pml_function`, `save_pml`, `delete_pml`,
`list_pml` and `save_work`. They run in the person's **live** E3D session (they see the change as it happens),
and only when the person has switched that session to **Edición** in the Manager window (`nexus ui`) and granted
WRITE on the database in its **Permisos** panel. For the step-by-step editing workflow (confirm the session,
read first, small steps, verify, ask before saving) use the `nexus-edit-safe` skill.

When the session is read-only, you can still write PML for the **user** to review and run themselves,
following the rules below; say clearly that you have not run it. Do not work around a read-only session (no
HTTP calls to an add-in port, no macros for the user to paste "just this once" without saying so).

The rules below come from `mcp/guide.py`, `docs/guard-and-panel.md` and live findings on E3D 3.1.

## Running scripts

- One statement per line. Plain lines run one by one; complete `if/do/handle` blocks run as a whole.
- **A failing line does not stop the script.** Until a `stop_on_error` option exists, wrap a multi-line edit
  in one block so it runs as a unit and stops at the first error:
  ```
  if (true) then
    NEW ZONE /MCP-ZONE
    NEW EQUI /MCP-EQUI
    POS E 5000 N 5000 U 0
  endif
  ```
- Check the result every time: `Ok`, `Errors` (each ends with E3D's own text, e.g. `[E3D: PML: Function not found]`)
  and `Log` (output of `$P` and `Q`).
- Start long scripts with `TRACE OFF` to cut the echo in `Log`.
- Values you want back must be **global** (`!!x`) and requested without `!!`. Locals (`!x`) do not survive between units.
- No `_` in variable names: `!!r_root` is read as `!!r`.
- On a graphical E3D, `$P @@0` prints only `@`: avoid `@` in `$P` text.

## Language details verified on E3D 3.1

- Members of an element: use `.memb` (attribute), not `.members()`.
- `collect` with an unknown type or an unknown attribute in `with (...)` fails; an unknown `for` scope does
  **not** fail, it just returns nothing. Check scopes exist before trusting an empty collection.
- `var !!x collect all SITE` returns elements in PML order; `!!x[1]` is the first.
- There is no PML command for the current module. Ask `session_info`.

## Defining functions and objects

- `define function/method/object/form` cannot be typed in a script. They go in a sandbox file named `mcp...`
  (`save_pml(kind, name, content)`), defining exactly one thing with that same name:
  `define function !!mcpname(...)`, `define object MCPNAME`, `setup form !!mcpname`.
- A **new** sandbox file needs `PML REHASH` once. An edited file reloads by itself.
- **Never `PML REHASH ALL`**: it rewrites the `pml.index` of every PMLLIB folder, shared server folders included.
  Nexus refuses it.
- Forms cannot load in a headless (TTY) session; keep logic in functions/objects and the form thin.

## What Nexus refuses (guard, best effort)

- Any word starting with `SAV` (`SAVEWORK`...). Saving goes only through `save_work(db)`.
- `$M` macros, `$S` synonyms, `$!x` commands built from variables.
- File I/O (`object FILE`, `.open(`, `.writefile(`...), `ALPHA LOG`, `import`, `using namespace`,
  `QUIT`, `EXIT`, `FINISH`, `LOCK`, `MDB <name>`, `ADD DB`, `REMOVE DB`.
- `DELETE SITE|ZONE|WORLD`, and more than 50 `DELETE` statements per script.
- `NEW|CREATE SITE|WORLD` while any Design database is not open for writing.
- Scripts over 500 lines or with more than 200 distinct element references.
- Any reference into a database that is `BLOCKED`, or editing one that is `VALUE_ONLY`.

When Nexus refuses, show the user its message unchanged. Never rephrase a script to slip past a rule.

## Write safety

- Sessions are read-only by default. Only the person switches a session to Edición (Manager window) and grants
  Write per database (Permisos panel of that graphical E3D). Headless sessions cannot be granted Write.
- Flow: plan (elements and database) -> run in small steps -> verify with `element_tree` / `get_attributes`
  -> show the user -> only after a yes, `save_work(db)`, naming the database and why.
- `save_work` saves one whole database (including the person's own unsaved edits there) and releases **all**
  claims of the session.
- Never ask for or pass passwords.

## Modelling snippet (used live on E3D 3.1)

```
TRACE OFF
if (true) then
  NEW EQUI /MCP-EQUI
  POS E 5000 N 5000 U 0
  NEW CYLI
  DIAM 1500
  HEIG 3000
  POS E 0 N 0 U 2500        -- primitives are relative to their equipment
  NEW DISH
  DIAM 1500
  HEIG 375
  ORI Z IS D
endif
```
