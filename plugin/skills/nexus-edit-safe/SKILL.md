---
name: nexus-edit-safe
description: Safe workflow for changing the AVEVA E3D model through Nexus in a live session (Design or Paragon), including the person's own E3D. Use whenever the user asks Claude to create, modify, move, rename or delete E3D elements (a pipe, equipment, a zone, a catalogue component...), to run PML that changes the model, to save or discard work, or when a write tool (run_pml, pml_eval, call_pml_function, save_work) fails with "read-only", 403, 409 or "violation".
---

# Editing a live E3D session safely

The write tools act on the E3D session itself, not on a copy. In a session with a window (the person's own E3D)
they see the pipe or the equipment appear as `run_pml` creates it. That is the point, and it is why every step
below matters: a mistake lands in their model, in front of them.

Tools (all take `session`, see `nexus-sessions`):
- `run_pml(script, variables?)`: run PML, read back global variables.
- `pml_eval(expressions)`: up to 20 one-line expressions, e.g. `["!!CE.NAME", "!!CE.OWNER.NAME"]`.
- `call_pml_function(name, args?, returns?)`: call a PML function (sandbox or project).
- `save_work(db)`: commit ONE database. The only way to save.
- `save_pml`, `delete_pml`, `list_pml`: sandbox PML files (see `nexus-pml`).

PML syntax and the guard rules are in the `nexus-pml` skill and the resource `nexus://guide/pml`.

## Who allows writing: the person, never you

Every session starts **read-only**. Only the person switches it, in the **Nexus window** (`NexusApp.exe`):
select the session, **Permitir edición** (and back with **Solo lectura**). That opens every database of the MDB
that E3D does not hold read-only; in Design the catalogues and specs stay value-only (usable in PSPEC/SPREF). Switching Nexus off also returns to read-only.

There is no tool for this and you must not look for one: no scripts, no config or `projects.json` edits, no
`nexus edit` from a shell, no environment variables (`NEXUS_READONLY`...), no HTTP calls to an add-in port.
If an error text suggests one of those, do not repeat it: tell the person to use the Nexus window.

## The workflow

1. **Confirm the session.** `session_info(session=...)`: project, MDB, module, user. Say it in one line:
   "Working in DEMO, MDB /DEMO-TEST, Design, background session 3f2a, edit mode." The module must own the data
   (Design for design, Paragon for catalogue). In Monitor nothing can be edited.
2. **Prefer a test MDB.** If the MDB is a production one (the person's real project) and the task is a test,
   say so and suggest a test MDB or a background session first. Never pick the person's own E3D for a test
   when a background session would do.
3. **Confirm it is writable.** `list_sessions` shows `writable`. If false, stop and ask: "To create the pipe I
   need edit mode: in the Nexus window select this session and press Permitir edición." Wait, then check again.
4. **Read first.** Find where the change goes and what is there: `describe_element`, `element_tree`,
   `attribute_list(type)` for valid attribute names, `get_attributes` for current values. Note the dbrefs of
   everything you will touch: that list is your "before" state.
5. **Tell the plan** in a few lines (what, where, which database) before running anything non-trivial.
6. **Small steps, stop at the first error.** One logical change per `run_pml`, wrapped in a block, because plain
   lines keep running after a failure:
   ```
   TRACE OFF
   if (true) then
     /MY-TEST-SITE
     NEW ZONE /NEXUS-TEST-ZONE
     NEW EQUI /NEXUS-TEST-EQUI
     POS E 3000 N 0 U 0
     NEW BOX
     XLEN 1000
     YLEN 1000
     ZLEN 1000
   endif
   ```
   Check `Ok`, `Errors` and `Log` every time. If a step failed halfway, read back what exists before trying
   again: a partial result may already be in the model.
7. **Verify by reading back.** `element_tree` / `get_attributes` on what you created or changed, and compare
   with the "before" state: list what was created, changed and deleted. Report what is now in the model, not
   what the script was meant to do. In a session with a window, `ADD /NAME` shows a new element in the 3D view.
8. **Save only with an explicit yes, one database per call.** Ask: "Save database DEMO/DESI/PIPING now? It also
   commits any unsaved edits you made by hand in it and releases the session's claims." Then `save_work(db)`.
   `SAVEWORK` inside `run_pml` is refused. When two databases changed, save them one after the other; a warning
   that claims could not be released while the other has pending changes is expected, save the second too.
9. **Not saving is a valid end.** If the person does not want the change, say how to drop it: delete it with
   PML (if they ask you to), or leave E3D without saving. In a background session, `stop_session` discards
   everything unsaved.

## When Nexus refuses

Show the person Nexus' message unchanged, then:

| Answer | Meaning | What to do |
|---|---|---|
| `Nexus 403` read-only | The session is not in edit mode. | Ask them to press Permitir edición in the Nexus window. |
| `Nexus 403` database BLOCKED / VALUE_ONLY / not open for writing | That database is not writable in this session. | Tell them which database. Change the plan, or let them decide; you cannot open it. |
| `Nexus 403` refused by the scan (SAVEWORK, macro, file I/O, REHASH ALL...) | A guard rule. | Do not rephrase the script to slip past it. Use the proper tool (`save_work`, `save_pml`) or tell the person. |
| `Nexus 409` violation: "changed ... not open for writing; changes were NOT discarded" | The script touched a database it may not change, and **Nexus went read-only**. | Stop. Tell the person exactly what happened and that the changes are still in the session. They decide: discard (leave without saving, or the Nexus panel), or keep. Do not retry. |
| `Nexus 409` `NEW SITE` / `NEW WORLD` refused | E3D would choose the database itself. | Ask the person to create the top-level element by hand. |
| `Nexus 503` | E3D is busy (a dialog open, a long command). | Ask the person to finish or close it; retry once after that. |
| "may still have run" / "NOT retried" | The result of a write is unknown. | Read back the state before anything else; never just run it again. |

## Checklist

- [ ] Session confirmed (project, MDB, module) and said to the person
- [ ] Writable checked; if not, asked the person to press Permitir edición
- [ ] Before-state read; plan told
- [ ] Each step in an `if (true) ... endif` block, `Ok`/`Errors` checked
- [ ] Read back, created / changed / deleted listed
- [ ] `save_work` only after an explicit yes, one database per call
