using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ModelContextProtocol;
using Nexus.Manager.AddIn;
using Nexus.Manager.Registry;

namespace Nexus.Manager.Audit;

/// <summary>
/// Read-only data-quality audit of an E3D model (port of mcp/model_audit.py): a small rule engine over Nexus queries.
///
/// One paged Element/Query per (rule, type) with only the attributes the rule needs. The first page of every query
/// goes out together through /api/Batch (at most 50 per round-trip); further pages are fetched one by one. A rule
/// stops after max_elements per type and is flagged truncated. An attribute that is null on every row is reported as
/// unknown for that type and skipped (Element/AttributeList is not trusted: on E3D 3.1 it leaves out readable
/// attributes). Only read routes are called. A result is kept for 5 minutes per session, scope, rules and
/// max_elements, so paging through findings costs no new queries.
/// </summary>
public sealed partial class ModelAudit(NexusOperations nexus, TimeProvider time)
{
    public const int Page = 1000;           // Nexus Query maximum
    public const int MaxElements = 20000;   // per rule and type
    private static readonly TimeSpan CacheTime = TimeSpan.FromSeconds(300);
    private const int CacheSize = 4;

    // How E3D/Nexus says "no value". Query keeps 'unset' as text; a null reference has been seen as =0/0.
    private static readonly HashSet<string> NullText = ["", "unset", "nulref", "=0/0", "0/0", "null"];

    public static readonly string[] Columns = ["rule", "severity", "type", "name", "dbref", "message", "value"];

    private readonly Dictionary<string, (DateTimeOffset At, Result Value)> cache = [];
    private readonly Lock cacheLock = new();

    /// <summary>Extra rule file or folder; null reads NEXUS_AUDIT_RULES.</summary>
    public string? ExtraRules { get; init; }

    /// <summary>Folder of audit_export when no path is given; null: %LOCALAPPDATA%\NexusMCP\audits as the Python server.</summary>
    public string? ExportDirectory { get; init; }

    [GeneratedRegex(@"^\s*([-+]?[0-9]+(?:\.[0-9]+)?)")]
    private static partial Regex LeadingNumber();

    /// <summary>An audit run: everything but the findings, and the findings, sorted.</summary>
    public sealed record Result(JsonObject Summary, IReadOnlyList<JsonObject> Findings);

    public List<AuditRule> LoadRules() => AuditRules.Load(ExtraRules);

    // --- values ------------------------------------------------------------------------------

    public static bool IsUnset(JsonNode? value) =>
        value is null || NullText.Contains(AuditRules.Str(value).Trim().ToLowerInvariant());

    /// <summary>Leading number of an E3D value such as '350mm' or '40degC'; null if there is none.</summary>
    public static double? NumberOf(JsonNode? value)
    {
        if (value is null)
            return null;
        if (value.GetValueKind() == JsonValueKind.Number)
            return value.GetValue<double>();
        var match = LeadingNumber().Match(AuditRules.Str(value));
        return match.Success ? double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) : null;
    }

    /// <summary>An unnamed element's NAME comes back as its dbref ("=123/45", seen live on E3D 3.1).</summary>
    private static bool IsDbref(JsonNode? value) =>
        Nodes.Text(value) is { } text && text.Trim().StartsWith('=');

    // --- selection ---------------------------------------------------------------------------

    private static List<AuditRule> Select(List<AuditRule> rules, IReadOnlyList<string>? ids)
    {
        if (ids is not { Count: > 0 })
            return rules.Where(r => r.IsDefault).ToList();
        var byId = rules.ToDictionary(r => r.Id, StringComparer.Ordinal);
        var unknown = ids.Where(i => !byId.ContainsKey(i)).ToList();
        if (unknown.Count > 0)
            throw new McpException(
                $"Unknown rule id(s): [{string.Join(", ", unknown.Select(u => $"'{u}'"))}]. Call audit_rules for the list.");
        return ids.Select(i => byId[i]).ToList();
    }

    // --- reading -----------------------------------------------------------------------------

    /// <summary>One paged query: elements of a type in scope with some attributes.</summary>
    private sealed class QueryTask(string type, string? scope, string? where, IEnumerable<string> attributes, int max)
    {
        public string Type { get; } = type;
        public List<string> Attributes { get; } = ["NAME", .. attributes];
        public List<JsonObject> Rows { get; } = [];
        public int Total { get; private set; }
        public bool Truncated { get; set; }
        public string? Error { get; set; }

        public JsonObject Body(int offset)
        {
            var body = new JsonObject
            {
                ["type"] = Type,
                ["attributes"] = Nodes.Array(Attributes.Distinct(StringComparer.Ordinal)),
                ["limit"] = Math.Min(Page, max - offset),
                ["offset"] = offset,
            };
            if (!string.IsNullOrEmpty(scope))
                body["scope"] = scope;
            if (!string.IsNullOrEmpty(where))
                body["where"] = where;
            return body;
        }

        public void Take(JsonNode? data)
        {
            Total = Nodes.Int(data?["Total"]) ?? 0;
            foreach (var row in data?["Rows"] as JsonArray ?? [])
                if (row is JsonObject fields)
                    Rows.Add((JsonObject)fields.DeepClone());
        }

        public bool More => Error is null && Rows.Count < Total && Rows.Count < max;
    }

    private static string? EntryError(JsonNode? entry)
    {
        var status = Nodes.Int(entry?["Status"]) is { } s and not 0 ? s : 200;
        return AuditRules.Truthy(entry?["Error"]) || status >= 400
            ? AuditRules.Truthy(entry?["Error"]) ? AuditRules.Str(entry?["Error"]) : $"Nexus status {status}"
            : null;
    }

    private async Task<List<JsonNode?>> BatchAsync(Session session, List<JsonNode?> requests, CancellationToken ct)
    {
        var results = new List<JsonNode?>();
        foreach (var chunk in requests.Chunk(NexusOperations.MaxBatch))
        {
            var answer = await nexus.BatchAsync(session, chunk, ct) as JsonArray ?? [];
            results.AddRange(chunk.Select((_, i) => answer.ElementAtOrDefault(i)));
        }
        return results;
    }

    private async Task RunTasksAsync(Session session, List<QueryTask> tasks, CancellationToken ct)
    {
        var first = await BatchAsync(session, tasks.Select(t => (JsonNode?)new JsonObject
        {
            ["method"] = "POST", ["path"] = "/api/Element/Query", ["body"] = t.Body(0),
        }).ToList(), ct);
        foreach (var (task, entry) in tasks.Zip(first))
        {
            if (entry is null)
                continue;
            if (EntryError(entry) is { } error)
                task.Error = error;
            else
                task.Take(entry["Data"]);
        }
        foreach (var task in tasks)
        {
            while (task.More)
            {
                var before = task.Rows.Count;
                try
                {
                    task.Take(await nexus.CallAsync(session, HttpMethod.Post, "/api/Element/Query",
                        body: task.Body(task.Rows.Count), ct: ct));
                }
                catch (NexusException e)
                {
                    task.Error = e.Message;
                }
                if (task.Rows.Count == before)
                    break; // no progress: do not loop forever on an odd answer
            }
            task.Truncated = task.Total > task.Rows.Count;
        }
    }

    // --- evaluation --------------------------------------------------------------------------

    private static JsonObject Finding(AuditRule rule, string type, JsonObject row, string message, JsonNode? value = null)
    {
        var name = row["NAME"];
        return new JsonObject
        {
            ["rule"] = rule.Id,
            ["severity"] = rule.Severity,
            ["dbref"] = row["dbref"]?.DeepClone(),
            ["name"] = IsUnset(name) || IsDbref(name) ? null : name!.DeepClone(),
            ["type"] = type,
            ["message"] = message,
            ["value"] = value?.DeepClone(),
        };
    }

    private static List<JsonObject> CheckRows(AuditRule rule, string type, List<JsonObject> rows, List<string> attributes)
    {
        var p = rule.Params;
        var found = new List<JsonObject>();
        switch (rule.Kind)
        {
            case "required" or "reference":
                var skip = (p["skip_when"] as JsonObject ?? []).ToDictionary(
                    k => k.Key.ToUpperInvariant(),
                    k => (k.Value as JsonArray ?? []).Select(v => AuditRules.Str(v).ToUpperInvariant()).ToHashSet());
                foreach (var row in rows)
                {
                    if (skip.Any(s => s.Value.Contains(
                            (row.TryGetPropertyValue(s.Key, out var held) ? AuditRules.Str(held) : "").Trim().ToUpperInvariant())))
                        continue;
                    foreach (var a in attributes)
                        if (IsUnset(row[a]))
                        {
                            var what = rule.Kind == "reference" ? "references nothing" : "is not set";
                            found.Add(Finding(rule, type, row, $"{a} {what}", row[a]));
                        }
                }
                break;
            case "pattern":
            {
                var a = attributes[0];
                var regex = (string)p["regex"]!;
                var rx = AuditRules.FullMatch(regex);
                var skipUnset = !p.TryGetPropertyValue("skip_unset", out var flag) || AuditRules.Truthy(flag);
                foreach (var row in rows)
                {
                    var v = row[a];
                    if (a == "NAME" && IsDbref(v))
                        continue; // unnamed element: no name to check
                    if (IsUnset(v))
                    {
                        if (!skipUnset)
                            found.Add(Finding(rule, type, row, $"{a} is not set", v));
                    }
                    else if (!rx.IsMatch(AuditRules.Str(v)))
                        found.Add(Finding(rule, type, row, $"{a} '{AuditRules.Str(v)}' does not match {regex}", v));
                }
                break;
            }
            case "range":
            {
                var a = attributes[0];
                var lo = NumberOf(p["min"]);
                var hi = NumberOf(p["max"]);
                foreach (var row in rows)
                {
                    var v = row[a];
                    if (IsUnset(v))
                        continue;
                    var n = NumberOf(v);
                    if (n is null)
                        found.Add(Finding(rule, type, row, $"{a} '{AuditRules.Str(v)}' is not a number", v));
                    else if ((lo is not null && n < lo) || (hi is not null && n > hi))
                        found.Add(Finding(rule, type, row,
                            $"{a} {AuditRules.Str(v)} outside [{AuditRules.Str(p["min"])}, {AuditRules.Str(p["max"])}]", v));
                }
                break;
            }
        }
        return found;
    }

    private static List<JsonObject> CheckUnique(AuditRule rule, List<(string Type, JsonObject Row)> typedRows)
    {
        var a = ((string)rule.Params["attribute"]!).ToUpperInvariant();
        var caseSensitive = AuditRules.Truthy(rule.Params["case_sensitive"]);
        var keys = new List<string>();
        var groups = new Dictionary<string, List<(string Type, JsonObject Row)>>(StringComparer.Ordinal);
        foreach (var (type, row) in typedRows)
        {
            var v = row[a];
            if (IsUnset(v))
                continue;
            var key = caseSensitive ? AuditRules.Str(v).Trim() : AuditRules.Str(v).Trim().ToUpperInvariant();
            if (!groups.TryGetValue(key, out var members))
            {
                groups[key] = members = [];
                keys.Add(key);
            }
            members.Add((type, row));
        }
        var found = new List<JsonObject>();
        foreach (var members in keys.Select(k => groups[k]).Where(m => m.Count > 1))
            foreach (var (type, row) in members)
                found.Add(Finding(rule, type, row, $"{a} '{AuditRules.Str(row[a])}' shared by {members.Count} elements", row[a]));
        return found;
    }

    /// <summary>Parents with no child (of child_types, if given).</summary>
    private async Task<(List<JsonObject> Findings, bool Truncated)> ChildrenFindingsAsync(Session session, AuditRule rule,
        string type, List<JsonObject> parents, string? scope, int maxElements, List<string> warnings, CancellationToken ct)
    {
        var childTypes = (rule.Params["child_types"] as JsonArray ?? [])
            .Select(t => NexusOperations.CanonicalType((string)t!)).ToList();
        var truncated = false;
        List<JsonObject> empty;
        if (childTypes.Count > 0)
        {
            // One query per child type in the same scope, reading OWNER: no per-parent call. OWNER may come back as a
            // dbref or a name, so a parent counts as having a child if either matches.
            var tasks = childTypes.Select(c => new QueryTask(c, scope, null, ["OWNER"], maxElements * 10)).ToList();
            await RunTasksAsync(session, tasks, ct);
            var hasChild = new HashSet<string>(StringComparer.Ordinal);
            foreach (var task in tasks)
            {
                if (task.Error is not null)
                {
                    warnings.Add($"{rule.Id}: query of {task.Type} failed ({task.Error}); rule skipped for {type}.");
                    return ([], false);
                }
                truncated |= task.Truncated;
                foreach (var row in task.Rows.Where(r => !IsUnset(r["OWNER"])))
                    hasChild.Add(AuditRules.Str(row["OWNER"]).Trim());
            }
            empty = parents.Where(r => !hasChild.Contains(AuditRules.Str(r["dbref"]))
                                       && !hasChild.Contains(AuditRules.Str(r["NAME"]).Trim())).ToList();
        }
        else
        {
            empty = [];
            var answers = await BatchAsync(session, parents.Select(r => (JsonNode?)new JsonObject
            {
                ["method"] = "GET", ["path"] = "/api/Element/Children",
                ["query"] = new JsonObject { ["dbref"] = r["dbref"]?.DeepClone(), ["limit"] = 1 },
            }).ToList(), ct);
            foreach (var (row, answer) in parents.Zip(answers))
            {
                if (answer is null)
                    continue;
                if (EntryError(answer) is not null)
                    warnings.Add($"{rule.Id}: children of {AuditRules.Str(row["dbref"])} unreadable ({AuditRules.Str(answer["Error"])}).");
                else if (!AuditRules.Truthy(answer["Data"]?["Children"]))
                    empty.Add(row);
            }
        }
        var wanted = childTypes.Count > 0 ? string.Join(", ", childTypes) : "any type";
        if (truncated)
            warnings.Add($"{rule.Id}: child query hit its cap; some parents may be reported as empty wrongly.");
        return (empty.Select(r => Finding(rule, type, r, $"has no child ({wanted})")).ToList(), truncated);
    }

    private static List<string> RuleAttributes(AuditRule rule)
    {
        var p = rule.Params;
        var names = (p["attributes"] as JsonArray ?? []).Select(a => (string)a!).ToList();
        if (Nodes.Text(p["attribute"]) is { } one)
            names.Add(one);
        names.AddRange((p["skip_when"] as JsonObject ?? []).Select(k => k.Key));
        return names.Select(n => n.ToUpperInvariant()).ToList();
    }

    private sealed class RuleStats(AuditRule rule)
    {
        public AuditRule Rule { get; } = rule;
        public int Checked { get; set; }
        public int Findings { get; set; }
        public bool Truncated { get; set; }
        public bool Ran { get; set; }

        public JsonObject ToJson() => new()
        {
            ["severity"] = Rule.Severity,
            ["title"] = Rule.Json["title"]?["en"]?.DeepClone(),
            ["checked"] = Checked,
            ["findings"] = Findings,
            ["truncated"] = Truncated,
            ["ran"] = Ran,
        };
    }

    public async Task<Result> RunAsync(Session session, string? scope, IReadOnlyList<string>? ruleIds, int maxElements,
        CancellationToken ct)
    {
        maxElements = Math.Max(1, maxElements);
        var selected = Select(LoadRules(), ruleIds);
        var warnings = new List<string>();
        var plan = new List<(AuditRule Rule, string Type, List<string> Checked, QueryTask Task)>();
        foreach (var rule in selected)
        {
            var needed = RuleAttributes(rule);
            var skipKeys = (rule.Params["skip_when"] as JsonObject ?? []).Select(k => k.Key.ToUpperInvariant()).ToHashSet();
            var check = needed.Where(a => !skipKeys.Contains(a)).ToList();
            foreach (var type in rule.Types.Select(NexusOperations.CanonicalType))
            {
                if (rule.Kind != "children" && check.Count == 0)
                    continue;
                plan.Add((rule, type, [.. check], new QueryTask(type, scope, rule.Where, needed, maxElements)));
            }
        }
        await RunTasksAsync(session, plan.Select(p => p.Task).ToList(), ct);

        var findings = new List<JsonObject>();
        var perRule = new Dictionary<string, RuleStats>(StringComparer.Ordinal);
        foreach (var rule in selected)
            perRule[rule.Id] = new RuleStats(rule);
        var uniqueRows = new Dictionary<string, List<(string, JsonObject)>>(StringComparer.Ordinal);
        foreach (var (rule, type, planned, task) in plan)
        {
            var stats = perRule[rule.Id];
            if (task.Error is not null)
            {
                warnings.Add($"{rule.Id}: query of {type} failed ({task.Error}).");
                continue;
            }
            stats.Ran = true;
            var check = planned;
            var unknown = check.Where(a => task.Rows.Count > 0 && task.Rows.All(r => r[a] is null)).ToList();
            if (unknown.Count > 0)
            {
                warnings.Add($"{rule.Id}: {type} has no attribute {string.Join(", ", unknown)} (null on every element); skipped.");
                check = check.Where(a => !unknown.Contains(a)).ToList();
                if (rule.Kind is not ("children" or "unique") && check.Count == 0)
                    continue;
            }
            stats.Checked += task.Rows.Count;
            stats.Truncated |= task.Truncated;
            if (task.Truncated)
                warnings.Add($"{rule.Id}: only the first {task.Rows.Count} of {task.Total} {type} checked (max_elements).");
            if (rule.Kind == "unique")
            {
                if (!uniqueRows.TryGetValue(rule.Id, out var rows))
                    uniqueRows[rule.Id] = rows = [];
                rows.AddRange(task.Rows.Select(r => (type, r)));
            }
            else if (rule.Kind == "children")
            {
                var (got, truncated) = await ChildrenFindingsAsync(session, rule, type, task.Rows, scope, maxElements, warnings, ct);
                stats.Truncated |= truncated;
                findings.AddRange(got);
            }
            else
                findings.AddRange(CheckRows(rule, type, task.Rows, check));
        }
        foreach (var (id, rows) in uniqueRows)
            findings.AddRange(CheckUnique(perRule[id].Rule, rows));

        var sorted = findings
            .OrderBy(f => Array.IndexOf(AuditRules.Severities, (string)f["severity"]!))
            .ThenBy(f => (string)f["rule"]!, StringComparer.Ordinal)
            .ThenBy(f => f["name"] is null ? "" : AuditRules.Str(f["name"]), StringComparer.Ordinal)
            .ThenBy(f => AuditRules.Str(f["dbref"]), StringComparer.Ordinal)
            .ToList();
        var bySeverity = new JsonObject();
        foreach (var finding in sorted)
        {
            perRule[(string)finding["rule"]!].Findings++;
            var severity = (string)finding["severity"]!;
            bySeverity[severity] = (Nodes.Int(bySeverity[severity]) ?? 0) + 1;
        }
        var rulesJson = new JsonObject();
        foreach (var (id, stats) in perRule)
            rulesJson[id] = stats.ToJson();
        var summary = new JsonObject
        {
            ["scope"] = scope,
            ["rules"] = rulesJson,
            ["by_severity"] = bySeverity,
            ["warnings"] = Nodes.Array(warnings),
            ["truncated"] = perRule.Values.Any(s => s.Truncated),
        };
        return new Result(summary, sorted);
    }

    /// <summary>RunAsync, remembered for a few minutes so paging through findings does not query E3D again.</summary>
    public async Task<Result> CachedAsync(Session session, string? scope, IReadOnlyList<string>? ruleIds, int maxElements,
        bool refresh, CancellationToken ct)
    {
        var key = string.Join("\u0001", [session.SessionId, session.BaseUrl, scope ?? "\u0002", maxElements.ToString(), .. ruleIds ?? []]);
        lock (cacheLock)
            if (!refresh && cache.TryGetValue(key, out var hit) && time.GetUtcNow() - hit.At < CacheTime)
                return hit.Value;
        var result = await RunAsync(session, scope, ruleIds, maxElements, ct);
        lock (cacheLock)
        {
            cache[key] = (time.GetUtcNow(), result);
            while (cache.Count > CacheSize)
                cache.Remove(cache.MinBy(e => e.Value.At).Key);
        }
        return result;
    }

    // --- tool bodies -------------------------------------------------------------------------

    public async Task<JsonObject> AuditModelAsync(Session session, string? scope, IReadOnlyList<string>? rules,
        int maxFindings, int offset, int maxElements, bool refresh, CancellationToken ct)
    {
        var result = await CachedAsync(session, scope, rules, maxElements, refresh, ct);
        maxFindings = Math.Clamp(maxFindings, 1, 1000);
        offset = Math.Max(0, offset);
        var page = result.Findings.Skip(offset).Take(maxFindings).Select(f => (JsonNode?)f.DeepClone()).ToArray();
        var output = (JsonObject)result.Summary.DeepClone();
        output["findings_total"] = result.Findings.Count;
        output["offset"] = offset;
        output["findings"] = new JsonArray(page);
        output["more"] = offset + page.Length < result.Findings.Count;
        return output;
    }

    public static string DefaultExportDirectory() =>
        Path.Combine(Environment.GetEnvironmentVariable("LOCALAPPDATA") is { Length: > 0 } local
            ? local
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share"),
            "NexusMCP", "audits");

    public async Task<JsonObject> AuditExportAsync(Session session, string? scope, string? path, IReadOnlyList<string>? rules,
        int maxElements, bool refresh, CancellationToken ct)
    {
        var result = await CachedAsync(session, scope, rules, maxElements, refresh, ct);
        var target = ExportPath(path, ExportDirectory ?? DefaultExportDirectory(), time.GetLocalNow());
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var titles = LoadRules().ToDictionary(r => r.Id, r => r.Json["title"] as JsonObject, StringComparer.Ordinal);
        var csv = new StringBuilder();
        WriteRow(csv, [.. Columns, "title_en", "title_es"]);
        foreach (var finding in result.Findings)
        {
            var title = titles.GetValueOrDefault((string)finding["rule"]!);
            WriteRow(csv, [
                .. Columns.Select(c => finding[c] is null ? "" : AuditRules.Str(finding[c])),
                Nodes.Text(title?["en"]) ?? "", Nodes.Text(title?["es"]) ?? "",
            ]);
        }
        await File.WriteAllTextAsync(target, csv.ToString(), new UTF8Encoding(true), ct); // BOM: Excel opens it as UTF-8
        return new JsonObject
        {
            ["path"] = target,
            ["findings_total"] = result.Findings.Count,
            ["rules"] = result.Summary["rules"]!.DeepClone(),
            ["by_severity"] = result.Summary["by_severity"]!.DeepClone(),
            ["warnings"] = result.Summary["warnings"]!.DeepClone(),
            ["truncated"] = result.Summary["truncated"]!.DeepClone(),
        };
    }

    /// <summary>
    /// Where audit_export writes, as the Python server: ~ and environment variables are expanded; a path whose last
    /// part has no extension is a folder and gets model-audit-&lt;time&gt;.csv; anything else must end in .csv.
    /// </summary>
    public static string ExportPath(string? path, string defaultDirectory, DateTimeOffset now)
    {
        var target = string.IsNullOrEmpty(path) ? defaultDirectory : ExpandVariables(ExpandHome(path));
        target = Path.GetFullPath(target);
        var suffix = Suffix(target);
        if (suffix.Length == 0)
            target = Path.Combine(target, $"model-audit-{now:yyyyMMdd-HHmmss}.csv");
        else if (!suffix.Equals(".csv", StringComparison.OrdinalIgnoreCase))
            throw new McpException("Only CSV export is supported: give a .csv file or a folder.");
        return target;
    }

    /// <summary>Python's PurePath.suffix: the last ".xxx" of the final part, not counting a leading dot.</summary>
    private static string Suffix(string path)
    {
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
        var dot = name.LastIndexOf('.');
        return dot > 0 && dot < name.Length - 1 ? name[dot..] : "";
    }

    private static string ExpandHome(string path) =>
        path == "~" || path.StartsWith("~/") || path.StartsWith("~\\")
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + path[1..]
            : path;

    /// <summary>%VAR%, $VAR and ${VAR}, as os.path.expandvars on Windows; unknown variables stay as written.</summary>
    private static string ExpandVariables(string path) =>
        EnvironmentReference().Replace(Environment.ExpandEnvironmentVariables(path), m =>
            Environment.GetEnvironmentVariable(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value) ?? m.Value);

    [GeneratedRegex(@"\$\{([^}]+)\}|\$([A-Za-z0-9_]+)")]
    private static partial Regex EnvironmentReference();

    /// <summary>One CSV row as Python's csv.writer writes it (excel dialect: minimal quoting, CRLF).</summary>
    private static void WriteRow(StringBuilder csv, IReadOnlyList<string> fields)
    {
        for (var i = 0; i < fields.Count; i++)
        {
            if (i > 0)
                csv.Append(',');
            var field = fields[i];
            if (field.IndexOfAny([',', '"', '\r', '\n']) >= 0)
                csv.Append('"').Append(field.Replace("\"", "\"\"")).Append('"');
            else
                csv.Append(field);
        }
        csv.Append("\r\n");
    }
}
