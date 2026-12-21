---
name: nexus-audit
description: Read-only data-quality audit of the AVEVA E3D model through Nexus (missing specs, unconnected branch heads/tails, components or nozzles without catalogue reference, empty equipment/zones/pipes, naming, bore ranges). Use when the user asks to audit, check, review or validate the quality of a site, zone or the model, to find defects or inconsistencies, to export a defect list to Excel/CSV, or asks "what is wrong in zone X".
---

# Auditing the E3D model with Nexus

The audit only reads the model. It needs no edit mode and changes nothing in E3D; `audit_export` writes one
local CSV file and nothing else.

Tools (`audit_model` and `audit_export` take `session`, see `nexus-sessions`):
- `audit_rules()`: the rules: id, title (en/es), severity, element types, parameters, on by default or not.
- `audit_model(scope?, rules?, max_findings=200, offset=0, max_elements=20000, refresh=false)`: run the rules,
  return the findings page by page.
- `audit_export(scope?, path?, rules?, ...)`: same audit, ALL findings to a CSV (UTF-8, opens in Excel).

Default rule pack (`audit_rules` gives the current list; a project can override it with `NEXUS_AUDIT_RULES`):

| Rule | Checks | Severity |
|---|---|---|
| `PIPE-SPEC` | PIPE / BRAN without `PSPEC` | error |
| `COMP-SPREF` | piping component without `SPREF` | error |
| `NOZZ-CATREF` | nozzle without `CATREF` | error |
| `BRAN-HEAD-UNCONNECTED` / `BRAN-TAIL-UNCONNECTED` | head / tail not connected (OPEN, CLOS, VENT, DRAN skipped) | warning |
| `BRAN-BORE-RANGE` | branch head bore out of 1-3000 mm | warning |
| `EQUI-EMPTY`, `PIPE-NO-BRANCH` | equipment with nothing in it, pipe without branches | warning |
| `BRAN-HEAD-SHARED`, `ZONE-EMPTY`, `NAME-CONVENTION` | shared heads, empty zones, names with spaces or lower case | info |
| `PIPE-BORE-RANGE`, `PIPE-INSULATION-SPEC` | off by default: ask for them by id | warning / info |

## The workflow

1. **Session and module.** `session_info`: the audit reads design data, so the module must be **Design** (in
   Monitor or Paragon the design elements are not there and the audit finds "nothing"). Say which project and
   MDB you audit.
2. **Scope it.** Ask for, or pick, a SITE or ZONE. Resolve it once (`resolve_names`) and pass the dbref. Size it
   first with `count_elements` (PIPE, BRAN, EQUIPMENT) so you can say how big it is. Run the whole MDB only if the
   person asks, and warn that it is slow and blocks that E3D meanwhile (a real refinery MDB has hundreds of sites).
3. **Choose rules.** Defaults unless the person asks for specific checks. Show `audit_rules` only if they want
   to choose.
4. **Run** `audit_model(scope=<dbref>)`. Read the summary first: `by_severity`, `findings_total`, `rules.*.checked`.
5. **Page** with `offset` while `more` is true. Pages come from a 5-minute cache, so paging costs E3D nothing;
   use `refresh=true` only after the model changed.
6. **Read `warnings` and `truncated`.** A rule whose attribute does not exist on a type is skipped there; a rule
   past `max_elements` is truncated. Say so: those are gaps in the audit, not clean results.
7. **Report** as a short summary plus a table grouped by rule: rule | severity | count | examples (name, dbref).
   Lead with errors. Say what was checked and where; "no findings" is only true for the scope and rules run.
8. **Export when asked**, or when there are more than a few hundred findings: `audit_export(scope=...)`, then
   give the file path. Without `path` it goes to `%LOCALAPPDATA%\NexusMCP\audits`. Do not pick a path that would
   overwrite one of the person's files.

## Fixing findings

The audit never fixes anything. If the person wants fixes, that is an edit: follow `nexus-edit-safe` (edit mode
from the person, small steps, read back, save only on an explicit yes). Fix by rule and by a few elements at a
time, then re-run `audit_model(..., refresh=true)` on the same scope to show the count went down.

Some findings are design decisions (an open branch end waiting for a tie-in, an empty zone kept as a
placeholder). List them; do not "fix" them without the person saying so.
