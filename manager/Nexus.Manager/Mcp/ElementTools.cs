using System.ComponentModel;
using System.Text.Json.Nodes;
using ModelContextProtocol.Server;
using Nexus.Manager.AddIn;
using Nexus.Manager.Sessions;
using static Nexus.Manager.Mcp.SessionTools;

namespace Nexus.Manager.Mcp;

/// <summary>The read tools of mcp/server.py, forwarded to the add-in of the chosen session. Same argument names.</summary>
[McpServerToolType]
public sealed class ElementTools(SessionSelector selector, NexusOperations nexus)
{
    [McpServerTool(Name = "query_elements", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("""
        Find E3D elements of one type and read some of their attributes in a single call.

        Use this for questions like "list the sites", "pipes with bore over 300 in this zone".
        Returns a table: each row has the element `dbref` plus the requested attributes;
        `Total` is the count before paging.

        - type: E3D element type, e.g. SITE, ZONE, PIPE, EQUIPMENT. EQUI is accepted as EQUIPMENT.
          Unknown types are rejected; use attribute_list to check a type's valid attributes.
        - scope: where to search, as a dbref like "=123/456". Element names containing quotes
          cannot be used; resolve them to a dbref first. Omit to search the whole database.
        - where: a PML condition, e.g. "BORE gt 300". Plain read-only expressions only
          (no semicolons, no method calls, no commands such as DELETE).
        - attributes: attribute names to return, e.g. ["NAME", "BORE"]. A cell is null if the
          element has no such attribute; "unset" means it exists but has no value.
        - name_like: wildcard on the element name (* and ?), case-sensitive, e.g. "*PUMP*" or
          "PIPE-1*" (a leading "/" is added when the pattern does not start with * or /). Combined
          with `where` by AND.
        - limit: rows to return (default 100, max 1000). Use offset to page through more.
        - compact: True (default) returns {total, offset, columns, rows: [[...]], next_offset} instead
          of one object per row; far fewer tokens. False returns the Nexus shape {Total, Rows: [{...}]}
          plus next_offset. next_offset is the offset for the next page, or null when no rows remain.
        """)]
    public async Task<JsonNode?> QueryElements(
        string type,
        string? scope = null,
        string? where = null,
        string[]? attributes = null,
        int? limit = null,
        int? offset = null,
        string? name_like = null,
        bool compact = true,
        [Description(SessionDescription)] string? session = null,
        CancellationToken ct = default)
    {
        var target = await selector.ResolveAsync(session, ct);
        var data = await nexus.CallAsync(target, HttpMethod.Post, "/api/Element/Query",
            body: NexusOperations.BuildQuery(type, scope, where, name_like, attributes, limit, offset), ct: ct);
        if (compact)
            return NexusOperations.CompactTable(data, offset);
        if (data is JsonObject table)
            table["next_offset"] = NexusOperations.NextOffset(data, offset);
        return data;
    }

    [McpServerTool(Name = "count_elements", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("""
        Count elements of a type without listing them: returns {"total": n}.

        Cheaper than query_elements when you only need "how many". Arguments as in query_elements
        (type, scope dbref, PML where condition, name_like wildcard).
        """)]
    public async Task<JsonObject> CountElements(
        string type,
        string? scope = null,
        string? where = null,
        string? name_like = null,
        [Description(SessionDescription)] string? session = null,
        CancellationToken ct = default)
    {
        var target = await selector.ResolveAsync(session, ct);
        var data = await nexus.CallAsync(target, HttpMethod.Post, "/api/Element/Query",
            body: NexusOperations.BuildQuery(type, scope, where, name_like, limit: 1), ct: ct);
        return new JsonObject { ["total"] = data?["Total"]?.DeepClone() };
    }

    [McpServerTool(Name = "batch", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("""
        Run several READ calls in one round-trip (up to 50). Use it instead of many separate tool calls.

        Each request: {"method": "GET"|"POST", "path": "/api/Element/Children", "query": {...},
        "body": {...}}. Allowed paths: /api/Health, /api/Session/Info, /api/Element/Query, Get,
        Children, AttributeList, Resolve, Tree (anything else, e.g. PML, is refused). `query` holds
        URL parameters (GET), `body` the JSON (POST), with the same fields the matching tool takes
        (e.g. Children: {"dbref": "=1/2"}; Get: {"refs": [...], "attributes": [...]}).

        Returns one entry per request, in order: {"Status", "Data", "Error"}. One failing request does
        not fail the others, so check each Status/Error.
        """)]
    public async Task<JsonNode?> Batch(
        JsonNode?[] requests,
        [Description(SessionDescription)] string? session = null,
        CancellationToken ct = default)
    {
        var target = await selector.ResolveAsync(session, ct);
        return await nexus.BatchAsync(target, requests, ct);
    }

    [McpServerTool(Name = "resolve_names", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("""
        Turn element names into dbrefs and types: [{"Name", "Dbref", "Type"}], null for a name that
        does not exist.

        Use this when the user gives names ("/PUMP-101") and a tool needs a dbref. A missing leading
        "/" is added. Names must be plain (letters, digits, _ . -).
        """)]
    public async Task<JsonNode?> ResolveNames(
        string[] names,
        [Description(SessionDescription)] string? session = null,
        CancellationToken ct = default)
    {
        var target = await selector.ResolveAsync(session, ct);
        return await nexus.ResolveNamesAsync(target, names, ct);
    }

    [McpServerTool(Name = "element_tree", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("""
        Return a whole subtree in one call instead of repeated list_children.

        Result: {"Root", "Items": [{"Dbref", "Type", "Name", "Depth", "Owner"}], "Truncated"}.
        Truncated=true means the limit (or, on older Nexus, a cap of 200 child lookups) cut it short:
        narrow with `type` or a smaller depth.

        - ref: dbref ("=1/2") or name ("/SITE-A").
        - depth: levels below ref, 1..10 (default 2).
        - type: only return elements of this type (the walk still passes through the others).
        - limit: max items (default 500, max 5000).
        """)]
    public async Task<JsonNode?> ElementTree(
        string @ref,
        int depth = 2,
        string? type = null,
        int limit = 500,
        [Description(SessionDescription)] string? session = null,
        CancellationToken ct = default)
    {
        var target = await selector.ResolveAsync(session, ct);
        return await nexus.ElementTreeAsync(target, @ref, depth, type, limit, ct);
    }

    [McpServerTool(Name = "describe_element", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("""
        One-stop "what is this element": name, type, owner, the common attributes that exist for
        its type (DESC, FUNC, PURP, POS, ORI, BORE, PSPEC, ...; unset ones omitted) and a children
        summary (count per type, first 500 children).

        Use it as the first look at any element; follow up with get_attributes or element_tree.

        - ref: dbref ("=1/2") or name ("/PUMP-101"). Fails with "Element not found" if it does not exist.
        """)]
    public async Task<JsonObject> DescribeElement(
        string @ref,
        [Description(SessionDescription)] string? session = null,
        CancellationToken ct = default)
    {
        var target = await selector.ResolveAsync(session, ct);
        return await nexus.DescribeElementAsync(target, @ref, ct);
    }

    [McpServerTool(Name = "get_attributes", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("""
        Read several attributes of several known elements in one call.

        Use this when you already have dbrefs (from query_elements or list_children) and
        want more detail. Cheaper than one call per element.

        - refs: dbrefs like "=123/456" (names are not resolved). Max 1000. If any ref does
          not exist the whole request fails with "not found".
        - attributes: attribute names to read, e.g. ["NAME", "TYPE", "BORE"].
        """)]
    public async Task<JsonNode?> GetAttributes(
        string[] refs,
        string[] attributes,
        [Description(SessionDescription)] string? session = null,
        CancellationToken ct = default)
    {
        var target = await selector.ResolveAsync(session, ct);
        return await nexus.CallAsync(target, HttpMethod.Post, "/api/Element/Get",
            body: new JsonObject { ["refs"] = Nodes.Array(refs), ["attributes"] = Nodes.Array(attributes) }, ct: ct);
    }

    [McpServerTool(Name = "list_children", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("""
        Navigate the E3D hierarchy: return an element's owner and its direct children.

        Use this to explore the model step by step (world -> sites -> zones -> ...).
        Each child has `dbref`, `type` and `name`.

        - ref: dbref of the element, e.g. "=123/456".
        - type: optional filter, only children of this type (e.g. "ZONE").
        """)]
    public async Task<JsonNode?> ListChildren(
        string @ref,
        string? type = null,
        [Description(SessionDescription)] string? session = null,
        CancellationToken ct = default)
    {
        var target = await selector.ResolveAsync(session, ct);
        return await nexus.CallAsync(target, HttpMethod.Get, "/api/Element/Children",
            [KeyValuePair.Create("dbref", (string?)@ref), KeyValuePair.Create("type", type)], ct: ct);
    }

    [McpServerTool(Name = "attribute_list", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("""
        List the valid attributes of an E3D element type (system attributes first,
        then user-defined ones starting with ':').

        Use this before query_elements or get_attributes instead of guessing attribute names.

        - type: E3D element type, e.g. PIPE.
        """)]
    public async Task<JsonNode?> AttributeList(
        string type,
        [Description(SessionDescription)] string? session = null,
        CancellationToken ct = default)
    {
        var target = await selector.ResolveAsync(session, ct);
        return await nexus.CallAsync(target, HttpMethod.Get, "/api/Element/AttributeList",
            [KeyValuePair.Create("type", (string?)type)], ct: ct);
    }
}
