using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ModelContextProtocol;
using Nexus.Manager.Registry;

namespace Nexus.Manager.AddIn;

/// <summary>
/// The write operations behind run_pml, pml_eval, call_pml_function, save_work and the sandbox tools (port of
/// mcp/pml_dev.py and the PML part of mcp/ops.py). Every rule (what may run, what may be written, where files may
/// go) lives in the add-in's guard; this only builds requests and hands its answers back, refusals included.
/// Each request is sent once and never repeated (<see cref="NexusClient.SendAsync"/>).
/// </summary>
public sealed partial class PmlOperations(NexusClient client)
{
    public const int MaxEvals = 20;
    public const string NotCaptured = "(not captured: this Nexus returned no log)";

    [GeneratedRegex(@"^(?:!!)?([A-Za-z][A-Za-z0-9_]*)$")]
    private static partial Regex FunctionName();

    [GeneratedRegex(@"[\r\n;]")]
    private static partial Regex NotOneLine();

    [GeneratedRegex(@"[|$\r\n]")]
    private static partial Regex NotQuotable();

    /// <summary>POST /api/PML/Run with log:true. Returns {Ok, Errors, Values, Log} (+ Warnings, Violations).</summary>
    public async Task<JsonObject> RunAsync(Session session, string script, IReadOnlyList<string>? variables,
        CancellationToken ct)
    {
        var body = new JsonObject { ["script"] = script, ["log"] = true };
        if (variables is not null)
            body["return"] = Nodes.Array(variables);
        var data = await client.SendAsync(session, HttpMethod.Post, "/api/PML/Run", body, ct) as JsonObject ?? [];
        var errors = data["Errors"] as JsonArray ?? [];
        var result = new JsonObject
        {
            ["Ok"] = Nodes.Flag(data["Ok"]) ?? errors.Count == 0,
            ["Errors"] = errors.DeepClone(),
            ["Values"] = data["Values"] is JsonObject values ? values.DeepClone() : new JsonObject(),
            ["Log"] = data["Log"] is { } log ? log.DeepClone() : NotCaptured,
        };
        PassNotes(data, result);
        return result;
    }

    public async Task<JsonObject> EvalAsync(Session session, IReadOnlyList<string> expressions, CancellationToken ct)
    {
        if (expressions.Count == 0)
            throw new McpException("expressions is empty.");
        if (expressions.Count > MaxEvals)
            throw new McpException($"At most {MaxEvals} expressions per call.");
        if (expressions.Any(e => string.IsNullOrWhiteSpace(e) || e.Length > 1000 || NotOneLine().IsMatch(e)))
            throw new McpException("Each expression must be one non-empty line without ';' (max 1000 chars).");
        var tag = Tag(); // unique per call: a leftover variable of another type cannot clash
        var names = expressions.Select((_, i) => $"mcpEval{tag}x{i + 1}").ToList();
        var script = string.Join("\n", names.Zip(expressions, (n, e) => $"!!{n} = {e.Trim()}"));
        JsonObject result;
        try
        {
            result = await RunAsync(session, script, names, ct); // a Nexus refusal reaches the caller unchanged
        }
        finally
        {
            await CleanupAsync(session, names);
        }
        var values = result["Values"] as JsonObject ?? [];
        var output = new JsonObject
        {
            ["values"] = new JsonArray(names.Select(n => values[n]?.DeepClone()).ToArray()),
            ["ok"] = result["Ok"]?.DeepClone(),
        };
        if (Nodes.Flag(result["Ok"]) != true)
        {
            output["errors"] = result["Errors"]?.DeepClone();
            output["log"] = result["Log"]?.DeepClone();
        }
        PassNotes(result, output);
        return output;
    }

    public async Task<JsonObject> CallFunctionAsync(Session session, string name, IReadOnlyList<JsonNode?>? args,
        bool returns, CancellationToken ct)
    {
        var match = FunctionName().Match(name ?? "");
        if (!match.Success)
            throw new McpException(
                "Invalid function name: use an identifier like mcpecho or !!mcpecho (no spaces, dots or arguments).");
        var call = $"!!{match.Groups[1].Value}({string.Join(", ", (args ?? []).Select(PmlLiteral))})";
        var variable = $"mcpCall{Tag()}"; // unique: a PML variable cannot change type
        JsonObject result;
        try
        {
            result = await RunAsync(session, returns ? $"!!{variable} = {call}" : call, returns ? [variable] : null, ct);
        }
        finally
        {
            if (returns)
                await CleanupAsync(session, [variable]);
        }
        var output = new JsonObject
        {
            ["ok"] = result["Ok"]?.DeepClone(),
            ["errors"] = result["Errors"]?.DeepClone(),
            ["log"] = result["Log"]?.DeepClone(),
        };
        if (returns)
            output["value"] = result["Values"]?[variable]?.DeepClone();
        PassNotes(result, output);
        return output;
    }

    public Task<JsonNode?> SaveWorkAsync(Session session, string db, CancellationToken ct) =>
        client.SendAsync(session, HttpMethod.Post, "/api/Work/Save", new JsonObject { ["db"] = db }, ct);

    public Task<JsonNode?> SaveSandboxAsync(Session session, string kind, string name, string content, CancellationToken ct) =>
        client.SendAsync(session, HttpMethod.Post, "/api/Sandbox/Save",
            new JsonObject { ["kind"] = kind, ["name"] = name, ["content"] = content }, ct);

    public Task<JsonNode?> DeleteSandboxAsync(Session session, string kind, string name, CancellationToken ct) =>
        client.SendAsync(session, HttpMethod.Post, "/api/Sandbox/Delete",
            new JsonObject { ["kind"] = kind, ["name"] = name }, ct);

    public Task<JsonNode?> ListSandboxAsync(Session session, CancellationToken ct) =>
        client.CallAsync(session, HttpMethod.Get, "/api/Sandbox/List", ct: ct);

    /// <summary>A PML literal for a JSON string, number or boolean: |text|, 12, 0.5, true.</summary>
    public static string PmlLiteral(JsonNode? value)
    {
        if (value is JsonValue v)
        {
            switch (v.GetValueKind())
            {
                case JsonValueKind.True:
                    return "true";
                case JsonValueKind.False:
                    return "false";
                case JsonValueKind.String:
                    var text = v.GetValue<string>();
                    if (NotQuotable().IsMatch(text))
                        throw new McpException("String arguments cannot contain '|', '$' or line breaks.");
                    return $"|{text}|";
                case JsonValueKind.Number:
                    var raw = v.ToJsonString();
                    if (long.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var whole))
                        return whole.ToString(CultureInfo.InvariantCulture);
                    var number = double.Parse(raw, NumberStyles.Float, CultureInfo.InvariantCulture);
                    if (!double.IsFinite(number))
                        throw new McpException("Numbers must be finite.");
                    var fixedText = number.ToString("F12", CultureInfo.InvariantCulture).TrimEnd('0'); // PML reads no exponents
                    return fixedText.EndsWith('.') ? fixedText + "0" : fixedText;
            }
        }
        throw new McpException(
            $"Unsupported argument {value?.ToJsonString() ?? "null"}: use strings, numbers or booleans (arrays and objects: use run_pml).");
    }

    private async Task CleanupAsync(Session session, IEnumerable<string> names)
    {
        try
        {
            await RunAsync(session, string.Join("\n", names.Select(n => $"!!{n}.delete()")), null, CancellationToken.None);
        }
        catch (McpException)
        {
            // Best effort: read-only by now, or Nexus gone.
        }
    }

    /// <summary>Hands Nexus' Warnings and Violations to the model when there are any.</summary>
    private static void PassNotes(JsonObject from, JsonObject to)
    {
        foreach (var key in new[] { "Warnings", "Violations" })
            if (from[key] is { } notes && notes is not JsonArray { Count: 0 } && Nodes.Flag(notes) != false
                && Nodes.QueryValue(notes) is not "")
                to[key] = notes.DeepClone();
    }

    private static string Tag() => Guid.NewGuid().ToString("N")[..6];
}
