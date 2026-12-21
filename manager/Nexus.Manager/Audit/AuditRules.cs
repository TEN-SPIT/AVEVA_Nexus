using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ModelContextProtocol;
using Nexus.Manager.AddIn;

namespace Nexus.Manager.Audit;

/// <summary>One audit rule: the rule's JSON object as written in its file (params always present) and that file's name.</summary>
public sealed record AuditRule(JsonObject Json, string Source)
{
    public string Id => AuditRules.Str(Json["id"]);
    public string Kind => (string)Json["kind"]!;
    public string Severity => (string)Json["severity"]!;
    public JsonObject Params => (JsonObject)Json["params"]!;
    public IEnumerable<string> Types => ((JsonArray)Json["types"]!).Select(t => (string)t!);
    public string? Where => Nodes.Text(Json["where"]);
    public bool IsDefault => !Json.TryGetPropertyValue("default", out var value) || AuditRules.Truthy(value);
}

/// <summary>
/// The rule files of the audit (port of the rule part of mcp/model_audit.py). The built-in pack is
/// mcp/rules/*.json, embedded in this assembly; NEXUS_AUDIT_RULES may name one more file or a folder of them for
/// project packs that must stay out of the repository. A later file overrides a built-in id.
/// </summary>
public static class AuditRules
{
    public static readonly string[] Kinds = ["required", "pattern", "unique", "range", "reference", "children"];
    public static readonly string[] Severities = ["error", "warning", "info"];
    public const string ExtraVariable = "NEXUS_AUDIT_RULES";
    private const string ResourcePrefix = "Nexus.Manager.Audit.rules.";

    /// <summary>Built-in rules, then the extra file or folder (default: NEXUS_AUDIT_RULES). Read on every call.</summary>
    public static List<AuditRule> Load(string? extra = null)
    {
        extra ??= Environment.GetEnvironmentVariable(ExtraVariable);
        var files = new List<(string Name, Func<string> Read)>();
        var assembly = typeof(AuditRules).Assembly;
        foreach (var resource in assembly.GetManifestResourceNames().Where(n => n.StartsWith(ResourcePrefix)).Order(StringComparer.Ordinal))
            files.Add((resource[ResourcePrefix.Length..], () => ReadResource(assembly, resource)));
        if (!string.IsNullOrEmpty(extra))
        {
            var paths = Directory.Exists(extra)
                ? Directory.GetFiles(extra, "*.json").Order(StringComparer.Ordinal)
                : (IEnumerable<string>)[extra];
            foreach (var path in paths)
                files.Add((Path.GetFileName(path), () => File.ReadAllText(path)));
        }

        var order = new List<string>();
        var rules = new Dictionary<string, AuditRule>(StringComparer.Ordinal);
        foreach (var (name, read) in files)
        {
            JsonNode? data;
            try
            {
                data = JsonNode.Parse(read());
            }
            catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
            {
                throw new McpException($"Audit rule file {name} cannot be read: {e.Message}");
            }
            foreach (var item in (data as JsonObject)?["rules"] as JsonArray ?? [])
            {
                var rule = Validate(item, name);
                if (!rules.ContainsKey(rule.Id))
                    order.Add(rule.Id); // as a Python dict: an overridden id keeps its place
                rules[rule.Id] = rule;
            }
        }
        return order.Select(id => rules[id]).ToList();
    }

    private static string ReadResource(Assembly assembly, string name)
    {
        using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
        return reader.ReadToEnd();
    }

    /// <summary>Checks a rule as validate_rule does; the returned rule always has a params object.</summary>
    public static AuditRule Validate(JsonNode? node, string source = "?")
    {
        var json = node as JsonObject;
        var id = json is not null && json.TryGetPropertyValue("id", out var given) ? Str(given) : "?";
        void Bad(string message) => throw new McpException($"Rule {id} in {source}: {message}");

        if (json is null || !Truthy(json["id"]))
            Bad("missing id");
        var kind = Nodes.Text(json!["kind"]);
        if (kind is null || !Kinds.Contains(kind))
            Bad($"kind must be one of {Tuple(Kinds)}");
        var severity = Nodes.Text(json["severity"]);
        if (severity is null || !Severities.Contains(severity))
            Bad($"severity must be one of {Tuple(Severities)}");
        if (json["types"] is not JsonArray { Count: > 0 } types || types.Any(t => Nodes.Text(t) is null))
            Bad("types must be a non-empty list of element types");
        if (json["title"] is not JsonObject title || !Truthy(title["en"]))
            Bad("""title must be {"en": ..., "es": ...}""");
        if (!json.ContainsKey("params"))
            json["params"] = new JsonObject();
        if (json["params"] is not JsonObject p)
            throw new McpException($"Rule {id} in {source}: params must be an object");
        if (kind is "required" or "reference"
            && (p["attributes"] is not JsonArray { Count: > 0 } attributes || attributes.Any(a => Nodes.Text(a) is null)))
            Bad("params.attributes must be a non-empty list");
        if (kind is "pattern" or "unique" or "range" && Nodes.Text(p["attribute"]) is null)
            Bad("params.attribute is required");
        if (kind == "pattern")
        {
            var regex = Nodes.Text(p["regex"]);
            try
            {
                FullMatch(regex ?? "");
            }
            catch (ArgumentException e)
            {
                Bad($"invalid regex: {e.Message}");
            }
            if (regex is null)
                Bad("params.regex is required");
        }
        if (kind == "range" && p["min"] is null && p["max"] is null)
            Bad("params.min or params.max is required");
        return new AuditRule(json, source);
    }

    /// <summary>The rule's regex anchored at both ends, as Python's re.fullmatch.</summary>
    public static Regex FullMatch(string pattern) =>
        new($@"\A(?:{pattern})\z", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

    /// <summary>The summary of audit_rules: id, title, severity, kind, types, params, where, default, source.</summary>
    public static JsonArray Summary(IEnumerable<AuditRule> rules) => new(rules.Select(r => (JsonNode?)new JsonObject
    {
        ["id"] = r.Json["id"]?.DeepClone(),
        ["title"] = r.Json["title"]?.DeepClone(),
        ["severity"] = r.Severity,
        ["kind"] = r.Kind,
        ["types"] = r.Json["types"]?.DeepClone(),
        ["params"] = r.Params.DeepClone(),
        ["where"] = r.Json["where"]?.DeepClone(),
        ["default"] = r.Json.TryGetPropertyValue("default", out var value) ? value?.DeepClone() : true,
        ["source"] = r.Source,
    }).ToArray());

    /// <summary>Python's truth value of a JSON value: null, false, 0, "", [] and {} are false.</summary>
    public static bool Truthy(JsonNode? node) => node switch
    {
        null => false,
        JsonArray array => array.Count > 0,
        JsonObject obj => obj.Count > 0,
        _ => node.GetValueKind() switch
        {
            JsonValueKind.False or JsonValueKind.Null => false,
            JsonValueKind.String => node.GetValue<string>().Length > 0,
            JsonValueKind.Number => node.GetValue<double>() != 0,
            _ => true,
        },
    };

    /// <summary>Python's str() of a JSON value: None, True, False, the text of a string, the digits of a number.</summary>
    public static string Str(JsonNode? node) => node switch
    {
        null => "None",
        JsonValue when node.GetValueKind() == JsonValueKind.String => node.GetValue<string>(),
        JsonValue when node.GetValueKind() == JsonValueKind.True => "True",
        JsonValue when node.GetValueKind() == JsonValueKind.False => "False",
        _ => node.ToJsonString(),
    };

    private static string Tuple(IEnumerable<string> items) => "(" + string.Join(", ", items.Select(i => $"'{i}'")) + ")";
}
