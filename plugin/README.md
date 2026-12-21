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
| `nexus-sessions` | Choosing the E3D session: `list_sessions`, `use_session`, checking module and MDB with `session_info` (E3D can stay in Monitor, where everything reads empty), what to do when a session is missing. |
| `nexus-query` | Reading the model without blocking E3D: count first, narrow scope, paging, compact output, `batch`, `element_tree` vs `list_children`, `attribute_list`, dbrefs vs names; recipes (pipes by bore in a zone, compare an element with its copy, check a catalogue code is unused). |
| `nexus-pml` | PML rules verified on E3D 3.1 and the Nexus guard rules, for `run_pml`, `pml_eval`, `call_pml_function` and sandbox files (`save_pml`). |
| `nexus-edit-safe` | Changing the model in the person's live session: confirm session/module/MDB, check it is in Edición (or ask the person to switch it in the Manager window), read first, small `run_pml` steps, verify by reading back, `save_work` only after an explicit yes, one database at a time; what to do on a 403 / 409 from the guard. |

Claude loads a skill when the task matches its description; you can also run it as `/nexus:nexus-query` and so on.

## Coming in later phases

- `nexus-audit` - read-only data-quality audits of a site or zone.
- `nexus-catalog` - catalogue and spec work (Paragon).
- Session start/stop from the Manager (`start_session` / `stop_session`, phase 2).
