using System.Text.Json;
using System.Text.Json.Nodes;

namespace Nexus.Manager.Launch;

/// <summary>A project the Nexus runtime can start (config\projects.json of the runtime). Never holds a password.</summary>
/// <summary>How E3D is started for a project: init file, mon.exe, and the product/module words of its command line.</summary>
public sealed record LaunchSettings(string? Init, string? Mon, string? Product, string? Module3d);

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

    /// <summary>The init file and mon.exe a project starts E3D with (null when projects.json has none).</summary>
    public static (string? Init, string? Mon) LaunchFiles(string runtime, string name)
    {
        var l = LaunchOf(runtime, name);
        return (l.Init, l.Mon);
    }

    /// <summary>
    /// How a project starts E3D: what projects.json has for it, or, for a name it does not have yet, what a new
    /// project would get (the first project's values).
    /// </summary>
    public static LaunchSettings LaunchOf(string runtime, string? name)
    {
        var (_, root) = Load(runtime);
        var key = name is null ? null : root.Select(p => p.Key).FirstOrDefault(k => k.Equals(name, StringComparison.OrdinalIgnoreCase));
        var cfg = key is not null && root[key] is JsonObject found ? found : NewEntry(root);
        string? Text(string k) => cfg[k] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;
        return new LaunchSettings(Text("init"), Text("mon"), Text("product"), Text("module3d"));
    }

    private static readonly string[] Launch = ["product", "module3d", "init", "mon"];

    /// <summary>
    /// Adds or changes a project in the runtime's projects.json (a copy of the old file is kept as projects.json.bak).
    /// Fields this record does not know (product, init, mon, port...) are kept; a new project takes them from an
    /// existing one. A password is never written here: it goes to the Windows Credential Manager.
    /// </summary>
    public static void Save(string runtime, RuntimeProject project, string? previousName = null, LaunchSettings? launch = null)
    {
        Check(project);
        var (file, root) = Load(runtime);
        var key = root.Select(p => p.Key).FirstOrDefault(k => k.Equals(previousName ?? project.Name, StringComparison.OrdinalIgnoreCase));
        var entry = key is not null && root[key] is JsonObject old ? (JsonObject)old.DeepClone() : NewEntry(root);
        if (key is not null)
            root.Remove(key);
        var clash = root.Select(p => p.Key).FirstOrDefault(k => k.Equals(project.Name, StringComparison.OrdinalIgnoreCase));
        if (clash is not null)
            throw new InvalidOperationException($"There is already a project called '{clash}'.");
        entry.Remove("password"); // old setup: never kept once the project is edited here
        entry["project"] = project.Project;
        entry["mdb"] = project.Mdb;
        entry["module"] = project.Module;
        entry["user"] = project.User;
        entry["auth"] = project.Auth;
        if (launch is not null)
        {
            void Put(string field, string? value)
            {
                if (string.IsNullOrWhiteSpace(value)) entry.Remove(field); else entry[field] = value.Trim();
            }
            Put("init", launch.Init);
            Put("mon", launch.Mon);
            Put("product", launch.Product);
            Put("module3d", launch.Module3d);
        }
        root[project.Name] = entry;
        Write(file, root);
    }

    public static void Remove(string runtime, string name)
    {
        var (file, root) = Load(runtime);
        var key = root.Select(p => p.Key).FirstOrDefault(k => k.Equals(name, StringComparison.OrdinalIgnoreCase))
                  ?? throw new InvalidOperationException($"Unknown project '{name}'.");
        root.Remove(key);
        Write(file, root);
    }

    private static void Check(RuntimeProject p)
    {
        static bool Plain(string? s, string pattern) => s is not null && System.Text.RegularExpressions.Regex.IsMatch(s, pattern);
        if (!Plain(p.Name, @"^[A-Za-z0-9_\-]{1,40}$"))
            throw new InvalidOperationException("The name may only have letters, digits, '-' and '_'.");
        if (!Plain(p.Project, @"^[A-Za-z0-9]{1,10}$"))
            throw new InvalidOperationException("The E3D project code may only have letters and digits.");
        if (p.Mdb is not null && !Plain(p.Mdb, @"^/?[A-Za-z0-9_\-]+$"))
            throw new InvalidOperationException($"'{p.Mdb}' is not an MDB name.");
        if (!Plain(p.Module, @"^[A-Za-z]{1,20}$"))
            throw new InvalidOperationException("The module is a word such as DESIGN or PARAGON.");
        if (p.User is not null && !Plain(p.User, @"^[A-Za-z0-9_.\-]{1,40}$"))
            throw new InvalidOperationException("The user may only have letters, digits, '.', '-' and '_'.");
        if (p.Auth is not ("password" or "windows"))
            throw new InvalidOperationException("The login is 'password' or 'windows'.");
    }

    private static JsonObject NewEntry(JsonObject root)
    {
        var entry = new JsonObject();
        var template = root.Select(p => p.Value).OfType<JsonObject>().FirstOrDefault();
        foreach (var field in Launch)
            if (template?[field] is { } value)
                entry[field] = value.DeepClone();
        entry["product"] ??= "E3D";
        entry["port"] = 5000 + root.Count + 1; // only used when started by hand; Nexus picks a free port
        return entry;
    }

    private static (string File, JsonObject Root) Load(string runtime)
    {
        var file = Path.Combine(runtime, "config", "projects.json");
        var root = File.Exists(file)
            ? JsonNode.Parse(File.ReadAllText(file)) as JsonObject ?? throw new InvalidOperationException($"{file} is not a JSON object.")
            : new JsonObject();
        return (file, root);
    }

    private static void Write(string file, JsonObject root)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        if (File.Exists(file))
            File.Copy(file, file + ".bak", overwrite: true);
        var temporary = file + ".tmp";
        File.WriteAllText(temporary, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temporary, file, overwrite: true);
    }

    /// <summary>
    /// A new project filled from an open E3D (its code, MDB, module and user), under a name no project has yet, such
    /// as KEM_001-DES-ALL-MDS. Null fields stay for the person to fill in.
    /// </summary>
    public static RuntimeProject Draft(IEnumerable<string> existing, string? project, string? mdb, string? module, string? user)
    {
        static string Clean(string? s, string pattern) =>
            s is null ? "" : System.Text.RegularExpressions.Regex.Replace(s.Trim().TrimStart('/'), pattern, "");
        var code = Clean(project, "[^A-Za-z0-9]").ToUpperInvariant();
        var db = Clean(mdb, @"[^A-Za-z0-9_\-]");
        var stem = string.Join("_", new[] { code, db }.Where(x => x.Length > 0));
        if (stem.Length == 0) stem = "NUEVO";
        if (stem.Length > 36) stem = stem[..36];
        var taken = existing.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var name = stem;
        for (var n = 2; taken.Contains(name); n++) name = $"{stem}-{n}";
        var word = Clean(module, "[^A-Za-z]").ToUpperInvariant();
        return new RuntimeProject(name, code, db.Length > 0 ? "/" + db : null, word.Length > 0 ? word : "DESIGN",
            string.IsNullOrWhiteSpace(user) ? null : Clean(user, @"[^A-Za-z0-9_.\-]").ToUpperInvariant(), "password");
    }

    public static RuntimeProject Project(string runtime, string name) =>
        Projects(runtime).FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
        ?? throw new InvalidOperationException(
            $"Unknown project '{name}'. Configured: {string.Join(", ", Projects(runtime).Select(p => p.Name))}.");
}
