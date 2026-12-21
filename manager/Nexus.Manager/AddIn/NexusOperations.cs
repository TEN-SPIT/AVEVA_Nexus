using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ModelContextProtocol;
using Nexus.Manager.Registry;

namespace Nexus.Manager.AddIn;

/// <summary>
/// Composite read operations behind the MCP tools (port of mcp/ops.py): batching, name resolution, trees,
/// describe and the query helpers. Newer routes (Batch, Element/Tree) fall back to the old ones when the
/// add-in answers "Route Not Found"; that answer is remembered per add-in for a few minutes.
/// </summary>
public sealed partial class NexusOperations(NexusClient client, TimeProvider time)
{
    public const int MaxBatch = 50;

    public static readonly IReadOnlySet<string> ReadPaths = new SortedSet<string>(StringComparer.Ordinal)
    {
        "/api/Health", "/api/Session/Info", "/api/Element/Query", "/api/Element/Get", "/api/Element/Children",
        "/api/Element/AttributeList", "/api/Element/Resolve", "/api/Element/Tree",
    };

    private static readonly TimeSpan Recheck = TimeSpan.FromMinutes(5);
    private static readonly string[] Core = ["TYPE", "NAME", "OWNER"];
    private static readonly string[] Wanted =
        ["DESC", "FUNC", "PURP", "POS", "ORI", "BORE", "HBOR", "TBOR", "PSPEC", "SPREF", "CATREF", "MATREF", "STYP", "LSTU"];

    private readonly ConcurrentDictionary<(string BaseUrl, string Path), DateTimeOffset> missingRoutes = new();
    private readonly ConcurrentDictionary<(string SessionId, string Type), HashSet<string>> attributeCache = new();

    [GeneratedRegex(@"^/?[\w.\-]+$")]
    private static partial Regex PlainName();

    public Task<JsonNode?> CallAsync(Session session, HttpMethod method, string path,
        IEnumerable<KeyValuePair<string, string?>>? query = null, JsonNode? body = null, CancellationToken ct = default) =>
        client.CallAsync(session, method, path, query, body, ct);

    public static string CanonicalType(string type)
    {
        var trimmed = type.Trim();
        return trimmed.Equals("EQUI", StringComparison.OrdinalIgnoreCase) ? "EQUIPMENT" : trimmed;
    }

    /// <summary>Calls a newer route; Found is false when this add-in lacks it.</summary>
    private async Task<(bool Found, JsonNode? Data)> TryRouteAsync(Session session, HttpMethod method, string path,
        IEnumerable<KeyValuePair<string, string?>>? query, JsonNode? body, CancellationToken ct)
    {
        var key = (session.BaseUrl ?? "", path);
        if (missingRoutes.TryGetValue(key, out var since) && time.GetUtcNow() - since < Recheck)
            return (false, null);
        try
        {
            return (true, await client.CallAsync(session, method, path, query, body, ct));
        }
        catch (NexusException e) when (e.RouteMissing)
        {
            missingRoutes[key] = time.GetUtcNow();
            return (false, null);
        }
    }

    // --- batch -------------------------------------------------------------------------------

    public async Task<JsonNode?> BatchAsync(Session session, IReadOnlyList<JsonNode?> requests, CancellationToken ct)
    {
        if (requests.Count == 0)
            throw new McpException("requests is empty.");
        if (requests.Count > MaxBatch)
            throw new McpException($"At most {MaxBatch} requests per batch (got {requests.Count}).");
        var items = requests.Select(CheckRequest).ToList();
        var body = new JsonObject { ["requests"] = new JsonArray(items.Select(i => (JsonNode?)i.DeepClone()).ToArray()) };
        var (found, data) = await TryRouteAsync(session, HttpMethod.Post, "/api/Batch", null, body, ct);
        if (found)
            return data;

        var results = new JsonArray(); // old add-in: same result shape, one call each
        foreach (var item in items)
        {
            try
            {
                var query = (item["query"] as JsonObject)?.Select(p => KeyValuePair.Create(p.Key, Nodes.QueryValue(p.Value)));
                var result = await client.CallAsync(session, new HttpMethod((string)item["method"]!), (string)item["path"]!,
                    query, item["body"]?.DeepClone(), ct);
                results.Add(new JsonObject { ["Status"] = 200, ["Data"] = result, ["Error"] = null });
            }
            catch (NexusException e)
            {
                results.Add(new JsonObject { ["Status"] = e.Status ?? 0, ["Data"] = null, ["Error"] = e.Message });
            }
        }
        return results;
    }

    private static JsonObject CheckRequest(JsonNode? item)
    {
        if (item is not JsonObject request)
            throw new McpException(
                "Each request must be an object like {\"method\":\"GET\",\"path\":\"/api/Element/Children\",\"query\":{...}}.");
        var method = (Nodes.QueryValue(request["method"]) ?? "GET").ToUpperInvariant();
        var path = Nodes.Text(request["path"]);
        if (method is not ("GET" or "POST") || path is null || !ReadPaths.Contains(path))
            throw new McpException($"Batch only runs read routes ({string.Join(", ", ReadPaths)}); got {method} {path}.");
        var checkedRequest = new JsonObject { ["method"] = method, ["path"] = path };
        foreach (var key in new[] { "query", "body" })
            if (request[key] is { } value)
                checkedRequest[key] = value.DeepClone();
        return checkedRequest;
    }

    /// <summary>Data of a batch entry, or its error.</summary>
    private static JsonNode? EntryData(JsonNode? entry)
    {
        var error = Nodes.Text(entry?["Error"]);
        var status = Nodes.Int(entry?["Status"]) is { } s and not 0 ? s : 200;
        if (error is not null || status >= 400)
            throw new McpException(error ?? $"Nexus status {status}");
        return entry?["Data"];
    }

    // --- resolve -----------------------------------------------------------------------------

    public async Task<JsonNode?> ResolveNamesAsync(Session session, IReadOnlyList<string> names, CancellationToken ct)
    {
        if (names.Count == 0)
            throw new McpException("names is empty.");
        var rooted = names.Select(n => n.StartsWith('/') ? n : "/" + n).ToList();
        var bad = rooted.Where(n => !PlainName().IsMatch(n)).Take(3).ToList();
        if (bad.Count > 0)
            throw new McpException(
                $"Invalid element name(s): {string.Join(", ", bad)}. Use plain names like /PIPE-1 (no spaces, quotes or wildcards).");
        var (found, data) = await TryRouteAsync(session, HttpMethod.Post, "/api/Element/Resolve", null,
            new JsonObject { ["names"] = Nodes.Array(rooted) }, ct);
        if (found)
            return data;
        // The Python server falls back to PML here; PML is not available through the Manager yet.
        throw new McpException(
            "This Nexus add-in is too old for resolve_names (no /api/Element/Resolve route). Use query_elements with name_like instead.");
    }

    private async Task<string> ToDbrefAsync(Session session, string reference, CancellationToken ct)
    {
        if (reference.StartsWith('='))
            return reference;
        var found = (await ResolveNamesAsync(session, [reference], ct) as JsonArray)?.FirstOrDefault();
        return Nodes.Text(found?["Dbref"]) ?? throw new McpException($"Element not found: {reference}");
    }

    // --- tree --------------------------------------------------------------------------------

    public async Task<JsonNode?> ElementTreeAsync(Session session, string reference, int depth, string? type, int limit,
        CancellationToken ct)
    {
        depth = Math.Clamp(depth, 1, 10);
        limit = Math.Clamp(limit, 1, 5000);
        var query = new Dictionary<string, string?>
        {
            ["dbref"] = reference,
            ["depth"] = depth.ToString(),
            ["limit"] = limit.ToString(),
            ["type"] = string.IsNullOrEmpty(type) ? null : CanonicalType(type),
        };
        var (found, data) = await TryRouteAsync(session, HttpMethod.Get, "/api/Element/Tree", query, null, ct);
        return found ? data : await WalkTreeAsync(session, reference, depth, type, limit, ct);
    }

    /// <summary>Old add-in: walk with Children, breadth first, at most 200 lookups.</summary>
    private async Task<JsonObject> WalkTreeAsync(Session session, string reference, int depth, string? type, int limit,
        CancellationToken ct)
    {
        var root = await ToDbrefAsync(session, reference, ct);
        var items = new JsonArray();
        var frontier = new Queue<(string Ref, int Level)>([(root, 0)]);
        var calls = 0;
        var truncated = false;
        while (frontier.Count > 0 && !truncated)
        {
            var (node, level) = frontier.Dequeue();
            if (level >= depth)
                continue;
            if (calls++ >= 200)
            {
                truncated = true;
                break;
            }
            var children = await client.CallAsync(session, HttpMethod.Get, "/api/Element/Children",
                [KeyValuePair.Create("dbref", (string?)node)], ct: ct);
            foreach (var child in children?["Children"] as JsonArray ?? [])
            {
                var childType = Nodes.Text(child?["type"]);
                if (string.IsNullOrEmpty(type) || SameType(childType, type))
                {
                    if (items.Count >= limit)
                    {
                        truncated = true;
                        break;
                    }
                    items.Add(new JsonObject
                    {
                        ["Dbref"] = child?["dbref"]?.DeepClone(),
                        ["Type"] = childType,
                        ["Name"] = child?["name"]?.DeepClone(),
                        ["Depth"] = level + 1,
                        ["Owner"] = node,
                    });
                }
                if (Nodes.Text(child?["dbref"]) is { } childRef)
                    frontier.Enqueue((childRef, level + 1));
            }
        }
        return new JsonObject { ["Root"] = root, ["Items"] = items, ["Truncated"] = truncated };
    }

    private static bool SameType(string? a, string b) =>
        !string.IsNullOrEmpty(a) && Prefix(CanonicalType(a)) == Prefix(CanonicalType(b));

    private static string Prefix(string type) => type[..Math.Min(4, type.Length)].ToUpperInvariant();

    // --- describe ----------------------------------------------------------------------------

    public async Task<JsonObject> DescribeElementAsync(Session session, string reference, CancellationToken ct)
    {
        var dbref = await ToDbrefAsync(session, reference, ct);
        var first = await BatchAsync(session,
        [
            new JsonObject
            {
                ["method"] = "POST", ["path"] = "/api/Element/Get",
                ["body"] = new JsonObject { ["refs"] = Nodes.Array([dbref]), ["attributes"] = Nodes.Array(Core) },
            },
            new JsonObject
            {
                ["method"] = "GET", ["path"] = "/api/Element/Children",
                ["query"] = new JsonObject { ["dbref"] = dbref, ["limit"] = 500 },
            },
        ], ct) as JsonArray ?? [];
        var row = FirstRow(EntryData(first.ElementAtOrDefault(0)));
        var type = Nodes.Text(row["TYPE"]);
        var info = new JsonObject
        {
            ["dbref"] = dbref,
            ["type"] = row["TYPE"]?.DeepClone(),
            ["name"] = row["NAME"]?.DeepClone(),
            ["owner"] = row["OWNER"]?.DeepClone(),
        };
        if (type is not null)
        {
            var valid = await ValidAttributesAsync(session, type, ct);
            var extra = Wanted.Where(valid.Contains).ToList();
            if (extra.Count > 0)
            {
                var got = FirstRow(await client.CallAsync(session, HttpMethod.Post, "/api/Element/Get",
                    body: new JsonObject { ["refs"] = Nodes.Array([dbref]), ["attributes"] = Nodes.Array(extra) }, ct: ct));
                var attributes = new JsonObject();
                foreach (var name in extra)
                    if (got[name] is { } value && Nodes.QueryValue(value) != "unset")
                        attributes[name] = value.DeepClone();
                info["attributes"] = attributes;
            }
        }
        var kids = EntryData(first.ElementAtOrDefault(1)) as JsonObject;
        var children = kids?["Children"] as JsonArray ?? [];
        var byType = new JsonObject();
        foreach (var group in children.GroupBy(c => Nodes.Text(c?["type"]) ?? "?"))
            byType[group.Key] = group.Count();
        info["children"] = new JsonObject
        {
            ["total"] = children.Count,
            ["by_type"] = byType,
            ["truncated"] = Nodes.Flag(kids?["Truncated"]) ?? false,
        };
        return info;
    }

    private async Task<HashSet<string>> ValidAttributesAsync(Session session, string type, CancellationToken ct)
    {
        if (attributeCache.TryGetValue((session.SessionId, type), out var cached))
            return cached;
        var list = await client.CallAsync(session, HttpMethod.Get, "/api/Element/AttributeList",
            [KeyValuePair.Create("type", (string?)type)], ct: ct);
        var names = (list as JsonArray ?? []).Select(Nodes.Text).OfType<string>().ToHashSet(StringComparer.Ordinal);
        return attributeCache[(session.SessionId, type)] = names;
    }

    private static JsonObject FirstRow(JsonNode? data) =>
        (data?["Rows"] as JsonArray)?.FirstOrDefault() as JsonObject ?? throw new McpException("Element not found.");

    // --- query helpers -----------------------------------------------------------------------

    public static JsonObject BuildQuery(string type, string? scope, string? where, string? nameLike,
        IReadOnlyList<string>? attributes = null, int? limit = null, int? offset = null)
    {
        if (!string.IsNullOrEmpty(nameLike))
        {
            if (nameLike.IndexOfAny(['|', '\r', '\n']) >= 0)
                throw new McpException("name_like cannot contain '|' or line breaks.");
            var pattern = nameLike.StartsWith('*') || nameLike.StartsWith('/') ? nameLike : "/" + nameLike; // E3D names start with '/'
            var clause = $"MATCHWILD(NAME,|{pattern}|)";
            where = string.IsNullOrEmpty(where) ? clause : $"({where}) AND {clause}";
        }
        var body = new JsonObject { ["type"] = CanonicalType(type) };
        if (scope is not null) body["scope"] = scope;
        if (where is not null) body["where"] = where;
        if (attributes is not null) body["attributes"] = Nodes.Array(attributes);
        if (limit is not null) body["limit"] = limit;
        if (offset is not null) body["offset"] = offset;
        return body;
    }

    /// <summary>Offset of the next page, or null when this page reached the end of the result.</summary>
    public static int? NextOffset(JsonNode? data, int? offset)
    {
        var start = Nodes.Int(data?["Offset"]) ?? offset ?? 0;
        var rows = (data?["Rows"] as JsonArray)?.Count ?? 0;
        var next = start + rows;
        var total = Nodes.Int(data?["Total"]);
        return rows == 0 || (total is not null && next >= total) ? null : next;
    }

    /// <summary>{total, offset, columns, rows: [[...]], next_offset}: far fewer tokens than one object per row.</summary>
    public static JsonObject CompactTable(JsonNode? data, int? offset)
    {
        var columns = (data?["Columns"] as JsonArray ?? []).Select(c => c?.ToString() ?? "").ToList();
        var rows = new JsonArray((data?["Rows"] as JsonArray ?? [])
            .Select(row => (JsonNode?)new JsonArray(columns.Select(c => row?[c]?.DeepClone()).ToArray()))
            .ToArray());
        var table = new JsonObject
        {
            ["total"] = data?["Total"]?.DeepClone(),
            ["offset"] = data?["Offset"]?.DeepClone(),
            ["columns"] = Nodes.Array(columns),
            ["rows"] = rows,
            ["next_offset"] = NextOffset(data, offset),
        };
        if (Nodes.Flag(data?["Truncated"]) == true)
            table["truncated"] = true;
        return table;
    }
}
