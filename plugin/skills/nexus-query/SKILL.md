---
name: nexus-query
description: Read the AVEVA E3D model through Nexus tools efficiently and safely. Use whenever you query, count, list, compare or look up E3D elements, attributes, hierarchy, names or dbrefs (query_elements, count_elements, get_attributes, list_children, element_tree, describe_element, resolve_names, attribute_list, batch), for example "pipes in zone X over 300 bore", "is this code used in the catalogue", "compare this element with its copy".
---

# Reading the E3D model with Nexus

All tools here are read-only. Every tool except `list_sessions` / `use_session` takes an optional
`session` (see `nexus-sessions`); without it, the default session is used. Confirm the module with
`session_info` first: in Monitor everything reads as empty.

## Rules that keep E3D responsive

One E3D runs one command at a time. A broad query blocks that session; other calls get 503 for up to a minute.

1. **Count first.** `count_elements` before any `query_elements` you have not sized.
2. **Scope narrowly.** Always pass `scope` (a SITE or ZONE dbref) unless the user asked for the whole MDB.
3. **Page.** `limit` 100-200; follow `next_offset` until it is `null`. Never `limit=1000` on an unknown total.
4. **Ask only for the attributes you need.** Keep `compact=true` (default): `{total, offset, columns, rows, next_offset}`.
5. **Trees with brakes.** `element_tree` with `depth` 1-3, a `type` filter and a `limit`; if `Truncated`, narrow.
6. **Many small reads -> one `batch`** (max 50 sub-requests) instead of 50 tool calls.
7. After a 503: wait, then retry once with a narrower request. Do not fire parallel retries.

## Which tool

| Need | Tool |
|---|---|
| What is this element? | `describe_element(ref)` - type, owner, common attributes, children count by type |
| How many X in Y? | `count_elements(type, scope, where?, name_like?)` |
| List X in Y with attributes | `query_elements(type, scope, where, name_like, attributes, limit, offset, compact)` |
| Attributes of known elements | `get_attributes(refs, attributes)` - up to 1000 refs; one missing ref fails the whole call |
| Direct children, step by step | `list_children(ref, type?)` |
| Whole subtree in one call | `element_tree(ref, depth=2, type?, limit=500)` |
| Names -> dbrefs | `resolve_names(names)` - `null` for a name that does not exist |
| Valid attribute names of a type | `attribute_list(type)` - system attributes, then UDAs starting with `:` |
| Several of the above at once | `batch(requests)` |

`list_children` vs `element_tree`: one level and you will decide where to go next -> `list_children`;
you already know you want two or three levels (zones -> equipment -> primitives) -> one `element_tree`.

## Types, attributes, references

- Types are full E3D names: `SITE`, `ZONE`, `PIPE`, `BRAN`, `EQUIPMENT`. `EQUI` is accepted and mapped to `EQUIPMENT`.
  An unknown type is rejected; do not guess spellings.
- Do not guess attribute names. Call `attribute_list(type)` once per type and reuse it. UDAs keep the colon: `:TP-MTO-AREA`.
- Values come as E3D strings with units (`BORE` -> `350mm`). `unset` = attribute exists without value;
  `null` = the type has no such attribute.
- `where` is a plain PML condition: `"BORE gt 300"`, `"PSPEC eq /A1A"`, `"(FUNC eq 'PROCESS')"`.
  No `;`, `!vars`, method calls or commands - they are refused.
- `name_like` is a case-sensitive wildcard (`*`, `?`): `"*P-101*"`, `"/ZONE-A*"`.
- **Prefer dbrefs** (`=123/456`) once you have them. Keep the dbref from each result; re-resolving names costs calls.
- Names with several slashes (`/MDS/ATTA/DEFAULTS/AT580`) can fail in `resolve_names` / `describe_element`.
  Fall back to the dbref: find it with `query_elements(type=..., name_like="/MDS/ATTA/DEFAULTS/AT580", scope=<owner dbref>)`
  or by walking `list_children` from the owner.

## Recipes

**Pipes in a zone by bore**
```
resolve_names(names=["/ZONE-PIPING-A"])                      # -> =8193/1200
count_elements(type="PIPE", scope="=8193/1200", where="BORE gt 300")
query_elements(type="PIPE", scope="=8193/1200", where="BORE gt 300",
               attributes=["NAME", "BORE", "PSPEC"], limit=200)
# repeat with offset=next_offset until next_offset is null
```
`BORE` of a PIPE is its main bore; for branch-level bores query `BRAN` with `HBOR` / `TBOR`
(check names with `attribute_list("BRAN")`).

**Compare an element with its copy, attribute by attribute**
```
attribute_list(type="EQUIPMENT")                             # pick the attributes that matter
get_attributes(refs=["=8193/501", "=8193/777"],
               attributes=["NAME", "DESC", "FUNC", "POS", "ORI", "PURP", ":MY-UDA"])
element_tree(ref="=8193/501", depth=2, limit=500)           # compare children types and counts
element_tree(ref="=8193/777", depth=2, limit=500)
```
Report only the differences, as a table: attribute | original | copy. Positions differ by design in a copy;
say so instead of listing them as errors.

**Is a code unused in the catalogue?** (needs a catalogue module: check `session_info` first)
```
session_info()                                               # Module must not be Monitor; MDB includes the CATA db
count_elements(type="SCOM", name_like="*AT580*")             # does the code exist at all?
count_elements(type="SCOM", scope="<CATE dbref>", name_like="*AT580*")
```
Say "unused" only when the module is right, the MDB is the one the user named, and the search covered the
whole catalogue they care about. Otherwise say what you checked and where.

**Many small reads in one call**
```
batch(requests=[
  {"method": "GET",  "path": "/api/Element/Children", "query": {"dbref": "=8193/1"}},
  {"method": "POST", "path": "/api/Element/Get",
   "body": {"refs": ["=8193/2"], "attributes": ["NAME", "TYPE"]}},
  {"method": "POST", "path": "/api/Element/Query",
   "body": {"type": "EQUIPMENT", "scope": "=8193/1", "limit": 1}}
])
```
Each entry returns `{Status, Data, Error}`; one failure does not fail the others - check each.
Allowed paths: Health, Session/Info, Element/Query, Get, Children, AttributeList, Resolve, Tree.

## Reporting

- Say which session (project, MDB, module) and which scope you read.
- Give totals from `count_elements` / `total`, and say when you stopped paging early.
- "Not found" is only a finding after the module/MDB check; otherwise it is "not visible in this session".
