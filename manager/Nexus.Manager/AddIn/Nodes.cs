using System.Text.Json;
using System.Text.Json.Nodes;

namespace Nexus.Manager.AddIn;

/// <summary>Tolerant readers for the loosely typed JSON Nexus returns.</summary>
public static class Nodes
{
    public static string? Text(JsonNode? node) =>
        node?.GetValueKind() == JsonValueKind.String && node.GetValue<string>() is { Length: > 0 } text ? text : null;

    public static int? Int(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<int>(out var number) ? number : null;

    public static bool? Flag(JsonNode? node) =>
        node?.GetValueKind() is JsonValueKind.True or JsonValueKind.False ? node.GetValue<bool>() : null;

    /// <summary>A JSON value as a URL query value: strings bare, everything else as JSON text (true, 2, ...).</summary>
    public static string? QueryValue(JsonNode? node) =>
        node is null ? null : node.GetValueKind() == JsonValueKind.String ? node.GetValue<string>() : node.ToJsonString();

    public static JsonArray Array(IEnumerable<string> items) => new(items.Select(i => (JsonNode?)i).ToArray());
}
