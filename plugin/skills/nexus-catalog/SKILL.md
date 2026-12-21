---
name: nexus-catalog
description: Catalogue and spec work in AVEVA E3D Paragon through Nexus, typically copying an existing support, component or spec item to a new code, adjusting its geometry, points, data and defaults, and checking the result from Design. Use when the user asks to create, copy, rename or modify catalogue elements (CATA, CATE, SCOM, SDTE, PTSE, GMSE, specs, support catalogue), to check whether a catalogue code is free, or to compare a catalogue copy with its original.
---

# Catalogue work in Paragon

Catalogue data lives in the catalogue databases and is edited in **Paragon**. Design only reads it. A typical
job: copy an existing support to a new code, change a few dimensions or defaults, save, and check that it
works when used in Design.

This combines the other skills: `nexus-sessions` (two sessions), `nexus-query` (read and compare),
`nexus-edit-safe` (change and save), `nexus-pml` (PML rules).

## Sessions: one Paragon to edit, one Design to check

- Catalogue edits need a **Paragon** session on an MDB that includes the catalogue databases. On an MDB without
  them E3D stays in Monitor; `start_session` then says so.
- Checking from Design needs a **Design** session. Design and Paragon can run at the same time as two sessions;
  always pass `session` to every call.
- Prefer a test MDB or a background session (`start_session`) for the editing, and say which one you use.
- Before any conclusion, `session_info(session=...)`: Module must be Paragon (or Design for the check), never
  Monitor. In Monitor catalogue elements "do not exist": an empty search there proves nothing.

## The workflow

1. **Find the original.** Ask which element to copy, or find it: `query_elements` / `count_elements` with
   `name_like`, scoped to the catalogue (CATE or the support catalogue). Keep its dbref. Names with several
   slashes (`/MDS/ATTA/DEFAULTS/AT580`) can fail in `resolve_names` / `describe_element`: work with dbrefs.
2. **Check the new code is free**, in Paragon, on the right MDB: `count_elements(type=..., name_like="*NEWCODE*")`
   over the whole catalogue the person cares about. Say "free" only after the module and MDB checks.
3. **Read the original completely.** `element_tree(ref, depth=3, limit=500)` for its parts (geometry set,
   point set, data set, defaults), `attribute_list` per type, `get_attributes` for the values you will copy or
   change. Keep this as the "before" state.
4. **Plan the copy.** List: new names (one rule, e.g. replace `AT580` with `AT581` in every name), what is
   copied as is, what changes (dimensions, defaults, descriptions). Show the plan and the databases it writes to.
5. **Edit**, once the person has switched the Paragon session to edit (Permitir edición, in the Nexus window):
   follow `nexus-edit-safe`. Build the copy in small `run_pml` steps inside `if (true) ... endif` blocks; after
   each, read back. A catalogue database that stays value-only refuses edits: tell the person which one.
6. **Compare copy and original** side by side (`get_attributes` on both dbrefs, `element_tree` on both): report
   a table attribute | original | copy, highlighting only the intended differences and anything unexpected.
7. **Save** only on an explicit yes, `save_work(db)` per database (catalogue and, if touched, the spec or
   defaults database), one after the other.
8. **Check from Design.** In the Design session the new catalogue data is visible only after it reloads it:
   ask the person to refresh (GETWORK) or reopen that session, or start a new Design session. Then confirm the
   new code is found and, if the person wants, place one instance in a test zone (edit mode there too) and read
   it back.

## Reporting

Say which sessions you used (project, MDB, module), the original and new codes with dbrefs, what changed, what
was saved in which database, and what was checked from Design.
