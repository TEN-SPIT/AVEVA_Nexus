using Nexus.Manager.Config;
using Nexus.Manager.Credentials;

namespace Nexus.Manager.Cli;

/// <summary><c>nexus project add|list|remove</c>: the projects the Manager can launch (no password: see <c>nexus login</c>).</summary>
public static class ProjectCommand
{
    private static readonly string[] Options = ["project", "mdb", "module", "module3d", "user", "auth", "product", "init", "mon"];

    public static int Run(string[] args, ConfigStore store, TextWriter output, TextWriter error, ICredentialStore? credentials = null)
    {
        credentials ??= new UnavailableCredentialStore();
        switch (args)
        {
            case ["list"]:
                List(store.Load(), store, output, credentials);
                return 0;
            case ["add", var name, .. var rest] when !name.StartsWith("--"):
                return Add(name, rest, store, output, error);
            case ["remove", var name]:
                var config = store.Load();
                if (!config.Projects.Remove(name))
                {
                    error.WriteLine($"No project '{name}' in {store.Path}.");
                    return 1;
                }
                store.Save(config);
                output.WriteLine($"Removed project '{name}'.");
                return 0;
            default:
                error.WriteLine("Usage: nexus project list | add <name> [--option value ...] [--auto-enable] | remove <name>");
                return 1;
        }
    }

    private static int Add(string name, string[] rest, ConfigStore store, TextWriter output, TextWriter error)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var autoEnable = false;
        for (var i = 0; i < rest.Length; i += 2)
        {
            if (rest[i].Equals("--auto-enable", StringComparison.OrdinalIgnoreCase))
            {
                autoEnable = true;
                i--; // a flag without value
                continue;
            }
            var key = rest[i].StartsWith("--") ? rest[i][2..] : null;
            if (key is null || !Options.Contains(key, StringComparer.OrdinalIgnoreCase) || i + 1 >= rest.Length)
            {
                error.WriteLine($"Unexpected '{rest[i]}'. Options: {string.Join(" ", Options.Select(o => "--" + o))} (each with a value), --auto-enable.");
                return 1;
            }
            values[key] = rest[i + 1];
        }

        var defaults = new ProjectConfig { Project = name };
        var project = new ProjectConfig
        {
            Project = values.GetValueOrDefault("project", name),
            Product = values.GetValueOrDefault("product", defaults.Product),
            Module = values.GetValueOrDefault("module", defaults.Module),
            Module3d = values.GetValueOrDefault("module3d"),
            Mdb = values.GetValueOrDefault("mdb"),
            User = values.GetValueOrDefault("user"),
            Auth = values.GetValueOrDefault("auth"),
            Init = values.GetValueOrDefault("init"),
            Mon = values.GetValueOrDefault("mon"),
            AutoEnable = autoEnable,
        };
        var config = store.Load();
        var replaced = config.Projects.ContainsKey(name);
        config.Projects[name] = project;
        store.Save(config);
        output.WriteLine($"{(replaced ? "Replaced" : "Added")} project '{name}' in {store.Path}.");
        return 0;
    }

    private static void List(ManagerConfig config, ConfigStore store, TextWriter output, ICredentialStore credentials)
    {
        if (config.Projects.Count == 0)
        {
            output.WriteLine($"No projects in {store.Path}. Add one with `nexus project add <name> --mdb /MDB ...`.");
            return;
        }
        Table.Write(output,
            ["NAME", "PRODUCT", "PROJECT", "MDB", "MODULE", "USER", "AUTH", "LOGIN", "AUTO-ENABLE"],
            config.Projects.Select(p => new[]
            {
                p.Key, p.Value.Product, p.Value.Project, p.Value.Mdb ?? "", p.Value.Module, p.Value.User ?? "", p.Value.Auth ?? "",
                ProjectLookup.LoginState(p.Value, credentials),
                p.Value.AutoEnable ? "yes" : "no",
            }));
    }
}
