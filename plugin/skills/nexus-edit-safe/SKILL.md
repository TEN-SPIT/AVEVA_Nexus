---
name: nexus-edit-safe
description: Safe workflow for changing the AVEVA E3D model through Nexus in the person's live session (Design or Paragon). Use whenever the user asks Claude to create, modify, move, rename or delete E3D elements (a pipe, equipment, a zone, a catalogue component...), to run PML that changes the model, to save work, or when a write tool (run_pml, pml_eval, call_pml_function, save_pml, delete_pml, save_work) fails with "read-only", 403, 409 or "violation".
---

# Editing a live E3D session safely

With the Nexus Manager, the write tools act on the E3D the person is working in, not on a copy: when you run
`run_pml`, they see the pipe or the equipment appear in their own session as it is created. That is the point,
and it is also why every step below matters: a mistake lands in their model, in front of them.

Tools: `run_pml(script, variables?)`, `pml_eval(expressions)`, `call_pml_function(name, args?, returns?)`,
`save_work(db)`, `save_pml(kind, name, content)`, `delete_pml(kind, name)`, `list_pml()`. All take an optional
`session`, like the read tools (see the `nexus-sessions` skill). For PML syntax see the `nexus-pml` skill; the
rules are also in the resource `nexus://guide/safety`.

## Who can allow writing: the person, never you

Two switches, both in the person's hands:

1. **Per session, Lectura / Edición**, in the Manager window (`nexus ui`), column **Modo**. A session in
   Lectura is refused by the Manager before anything is sent: "Session ... is read-only. Ask the person to
   switch it to Edición in the Manager window".
2. **Per database, BLOCKED / VALUE_ONLY / WRITE**, in that session's **Permisos** panel (the Permisos button
   of the Manager window opens it). Without WRITE on a database, Nexus refuses any script that edits it.

There is no tool to turn Nexus on, switch a session to Edición or grant a database, and you must not look for
one (no scripts, no config edits, no `nexus` commands, no environment variables, no HTTP calls to an add-in
port). If a refusal message mentions an environment variable such as `NEXUS_READONLY`, do not repeat that
advice: the person uses the Manager window.

## The workflow

1. **Confirm the session.** `session_info` (with `session` if several are open): project, MDB, module, user.
   Say it in one line: "Working in DEMO, MDB /DEMO-PIPING, Design, session 3f2a." The module must own the
   data (Design for design, Paragon for catalogue); in Monitor nothing can be edited.
2. **Confirm it is writable.** `list_sessions` shows `writable`; `session_info` shows `ReadOnly`. If it is
   read-only, stop and ask: "To create the pipe I need edit mode: in the Manager window (`nexus ui`) switch
   this session to Edición, and in Permisos give WRITE to <database>." Wait for them, then check again.
3. **Read first.** Find where the change goes and what is there: `describe_element`, `element_tree`,
   `attribute_list(type)` for valid attribute names, `get_attributes` for current values. Make sure the owner
   lives in a database the person granted WRITE (ask which one if you are not sure; do not move their current
   element around to find out). Plan the change and tell the person in a few lines before running it when it
   is more than trivial.
4. **Small steps.** One logical change per `run_pml` call, wrapped in a block so it stops at the first error
   (plain lines keep running after a failure):
   ```
   TRACE OFF
   if (true) then
     NEW PIPE /MCP-PIPE-1
     ...
   endif
   ```
   Check `Ok`, `Errors` and `Log` every time. If a step failed halfway, read back what exists before trying
   again: a partial result may already be in their model.
5. **Verify by reading back.** After each step, `element_tree` / `get_attributes` / `describe_element` on what
   you created or changed. Report what is now in the model, not what the script was meant to do. To show a new
   element in their 3D view, `ADD /NAME` (or its owner).
6. **Saving needs an explicit yes.** Never call `save_work` without the person's explicit OK for that save.
   Ask: "Save database EQ/DESI/PIPING now? It also commits any unsaved edits you made by hand in it and
   releases all claims of the session." Then save **one database per call**, naming it. Changes in other
   databases stay unsaved. `SAVEWORK` inside `run_pml` is refused; do not try.

## When Nexus refuses

Show the person Nexus' message unchanged, then:

| Answer | Meaning | What to do |
|---|---|---|
| Manager: "Session ... is read-only" | The session is in Lectura. | Ask them to switch it to Edición in the Manager window. |
| `Nexus 403` read-only mode | Same, seen by the add-in. | Same. Do not mention environment variables. |
| `Nexus 403` database BLOCKED / not writable / not open for writing | That database is not granted for this. | Ask them to give WRITE to that database in the Permisos panel, or change the plan to a database that is open. |
| `Nexus 403` refused by the scan (SAVEWORK, macro, file I/O, REHASH ALL...) | A rule of the guard. | Do not rephrase the script to slip past it. Use the proper tool (`save_work`, `save_pml`) or tell the person. |
| `Nexus 409` violation: "changed ... which was not open for writing; its changes were NOT discarded" | The script touched an ungranted database; **Nexus went read-only**. | Stop. Tell the person exactly what happened and that the changes are still in the session; they acknowledge or discard them in the Permisos panel. Do not retry. |
| `Nexus 409` `NEW SITE` / `NEW WORLD` refused | E3D would choose the database itself. | Ask the person to create the top-level element by hand, or to grant WRITE on every Design database. |
| `Nexus 503` | E3D is busy (a dialog open, a long command). | Ask the person to finish or close it; retry once after that. |
| "did not answer in time ... may still have run" / "NOT retried" | The result is unknown. | Read back the state before doing anything else; never just run it again. |

## Sandbox functions

`save_pml` writes test PML (`mcp...` names only) that you can then `call_pml_function`. A new file needs
`PML REHASH` once (never `PML REHASH ALL`). `list_pml` shows what is there; `delete_pml` removes a file. Clean up
the files you created when the task is done, if the person agrees.
