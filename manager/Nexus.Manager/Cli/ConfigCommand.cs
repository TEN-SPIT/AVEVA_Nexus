using Nexus.Manager.Config;

namespace Nexus.Manager.Cli;

/// <summary><c>nexus config show | set &lt;key&gt; &lt;value&gt; | unset &lt;key&gt;</c>: the launch settings of config.json.</summary>
public static class ConfigCommand
{
    private const string Usage = """
        Usage: nexus config show
               nexus config set <key> <value>
               nexus config unset <key>
        Keys: runtime         Nexus runtime folder (current.txt, versions\<v>\AVEVA_Nexux_Addin.dll): the add-in E3D imports
              addin           the add-in DLL itself (wins over runtime)
              rundir          folder for the macros and logs of launched sessions (no spaces); default: run\ next to config.json
              launch-timeout  seconds start_session waits for E3D (default 600)
        """;

    public static int Run(string[] args, ConfigStore store, TextWriter output, TextWriter error)
    {
        var config = store.Load();
        switch (args)
        {
            case ["show"]:
                output.WriteLine($"Config file: {store.Path}");
                output.WriteLine($"runtime         {config.RuntimeDir ?? "(not set)"}");
                output.WriteLine($"addin           {config.AddinPath ?? "(not set)"}");
                output.WriteLine($"rundir          {config.RunDir ?? "(default: run next to the config file)"}");
                output.WriteLine($"launch-timeout  {config.LaunchTimeoutSeconds?.ToString() ?? $"(default {ManagerConfig.DefaultLaunchTimeoutSeconds})"}");
                output.WriteLine($"projects        {config.Projects.Count}");
                return 0;
            case ["set", var key, var value]:
                return Save(key, value, config, store, output, error);
            case ["unset", var key]:
                return Save(key, null, config, store, output, error);
            default:
                error.WriteLine(Usage);
                return 1;
        }
    }

    private static int Save(string key, string? value, ManagerConfig config, ConfigStore store, TextWriter output, TextWriter error)
    {
        value = value?.Trim();
        ManagerConfig updated;
        switch (key.ToLowerInvariant())
        {
            case "runtime":
                if (value is not null && !Directory.Exists(value))
                    output.WriteLine($"Note: folder '{value}' does not exist (yet).");
                updated = config with { RuntimeDir = value };
                break;
            case "addin":
                updated = config with { AddinPath = value };
                break;
            case "rundir":
                if (value is not null && value.Contains(' '))
                {
                    error.WriteLine("rundir may not contain spaces: E3D takes the macro path on its command line.");
                    return 1;
                }
                updated = config with { RunDir = value };
                break;
            case "launch-timeout":
                int? seconds = null;
                if (value is not null)
                {
                    if (!int.TryParse(value, out var s) || s is < 10 or > 7200)
                    {
                        error.WriteLine("launch-timeout is a number of seconds between 10 and 7200.");
                        return 1;
                    }
                    seconds = s;
                }
                updated = config with { LaunchTimeoutSeconds = seconds };
                break;
            default:
                error.WriteLine($"Unknown key '{key}'.\n{Usage}");
                return 1;
        }
        store.Save(updated);
        output.WriteLine(value is null ? $"Unset {key} in {store.Path}." : $"Set {key} = {value} in {store.Path}.");
        return 0;
    }
}
