# Nexus plugin for Claude Code

One install gives Claude Code:

- the **Nexus Manager** MCP server (`nexus mcp`, server name `nexus`), which forwards each call to the Nexus
  add-in of the E3D session you choose;
- the skills that teach Claude how to use it well.

Requires the Nexus Manager installed so that the `nexus` command is on `PATH`, and the Nexus add-in deployed in
E3D (see the root README).

## Install

From the GitHub repository (the marketplace file is `.claude-plugin/marketplace.json` at the repository root,
marketplace name `aveva-nexus`):

```
claude plugin install nexus --marketplace TEN-SPIT/AVEVA_Nexus
```

or in two steps, which also works from a local clone:

```
claude plugin marketplace add TEN-SPIT/AVEVA_Nexus      # or: claude plugin marketplace add ./AVEVA_Nexus
claude plugin install nexus@aveva-nexus                  # user scope; add --scope project to share it with the repo
```

Inside a session the same works as `/plugin install nexus --marketplace TEN-SPIT/AVEVA_Nexus`. Start a new session
or run `/reload-plugins`, then check `/mcp` (server `plugin:nexus:nexus`) and type `/nexus:` to see the skills.

To try a working copy without installing it, load it for one session:

```
claude --plugin-dir ./plugin
```

Check the files with `claude plugin validate ./plugin` (plugin) and `claude plugin validate .` (marketplace).

**Tool names.** Tools of a plugin's MCP server are named `mcp__plugin_nexus_nexus__<tool>` (for example
`mcp__plugin_nexus_nexus__query_elements`); use that form in permission rules and hook matchers. If you registered
the old Python server by hand (`claude mcp add nexus ...`), remove it with `claude mcp remove nexus` so that two
`nexus` servers do not answer at once.

## Skills

| Skill | Use it for |
|---|---|
| `nexus-sessions` | Choosing, starting and closing E3D sessions, and working with two at once: `list_sessions`, `session` forms (id, `PROJECT/MDB`, MDB), `session_info` (E3D can stay in Monitor, where everything reads empty), Nexus off in the person's own E3D, `list_projects` / `start_session` / `stop_session`. |
| `nexus-query` | Reading the model without blocking E3D: count first, narrow scope, paging, compact output, `batch`, `element_tree` vs `list_children`, `attribute_list`, dbrefs vs names; recipes (pipes by bore in a zone, compare an element with its copy, check a catalogue code is unused). |
| `nexus-edit-safe` | Changing the model in a live session: edit mode only from the person (Permitir edición), read first, small `run_pml` steps that stop at the first error, read back, `save_work` one database at a time on an explicit yes; what each refusal means. |
| `nexus-pml` | PML rules verified on E3D 3.1, the Nexus guard rules, `run_pml` / `pml_eval` / `call_pml_function` and sandbox files (`save_pml`). |
| `nexus-audit` | Read-only data-quality audits of a site or zone with `audit_rules` / `audit_model`, paging, gaps (`warnings`, `truncated`), CSV export with `audit_export`. |
| `nexus-catalog` | Paragon catalogue work: copy a support or component to a new code, check the code is free, compare copy and original, save, check from Design (two sessions). |

Claude loads a skill when the task matches its description; you can also run it as `/nexus:nexus-query` and so on.
