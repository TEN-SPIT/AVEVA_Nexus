using System.Text.Json;
using System.Text.Json.Nodes;

namespace Nexus.Manager.Launch;

/// <summary>A project the Nexus runtime can start (config\projects.json of the runtime). Never holds a password.</summary>
public sealed record RuntimeProject(string Name, string Project, string? Mdb, string Module, string? User, string Auth)
{
    /// <summary>How the session logs in: "windows", "stored" (password in the Credential Manager) or "missing".</summary>
    public string Login => Auth.Equals("windows", StringComparison.OrdinalIgnoreCase)
        ? "windows"
        : User is not null && CredentialStore.Has(Project, User) ? "stored" : "missing";
}

/// <summary>
/// The Nexus runtime folder (the one with Start-Nexus.ps1, versions\ and config\projects.json): NEXUS_RUNTIME, else
/// the <c>runtime</c> of the Manager's config file (<c>nexus runtime &lt;dir&gt;</c>).
/// </summary>
public static class RuntimeFolder
{
    public static string? Find(Config.ConfigStore store)
    {
        var fromEnvironment = Environment.GetEnvironmentVariable("NEXUS_RUNTIME");
        var dir = !string.IsNullOrWhiteSpace(fromEnvironment) ? fromEnvironment : store.Load().Runtime;
        return string.IsNullOrWhiteSpace(dir) ? null : dir.Trim();
    }

    public static string Require(Config.ConfigStore store) =>
        Find(store) ?? throw new InvalidOperationException(
            "No Nexus runtime folder is set: run `nexus runtime <folder>` (the folder with Start-Nexus.ps1).");

    /// <summary>Only the fields that say how to start; a "password" field (old setup) is never read.</summary>
    public static IReadOnlyList<RuntimeProject> Projects(string runtime)
    {
        var file = Path.Combine(runtime, "config", "projects.json");
        if (!File.Exists(file))
            throw new InvalidOperationException($"{file} does not exist.");
        var root = JsonNode.Parse(File.ReadAllText(file)) as JsonObject
                   ?? throw new InvalidOperationException($"{file} is not a JSON object.");
        var list = new List<RuntimeProject>();
        foreach (var (name, node) in root)
        {
            if (node is not JsonObject cfg)
                continue;
            string? Text(string key) => cfg[key] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;
            list.Add(new RuntimeProject(name, Text("project") ?? name, Text("mdb"), Text("module") ?? "DESIGN",
                Text("user"), Text("auth") ?? "password"));
        }
        return list;
    }

    public static RuntimeProject Project(string runtime, string name) =>
        Projects(runtime).FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
        ?? throw new InvalidOperationException(
            $"Unknown project '{name}'. Configured: {string.Join(", ", Projects(runtime).Select(p => p.Name))}.");
}
