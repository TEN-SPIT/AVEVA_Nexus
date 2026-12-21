using System.Text.Json;

namespace Nexus.Manager.Config;

/// <summary>The Manager's config file: %LOCALAPPDATA%\Nexus\config.json, or the path in NEXUS_CONFIG.</summary>
public sealed class ConfigStore(string path)
{
    public string Path { get; } = path;

    public static ConfigStore FromEnvironment()
    {
        var overridden = Environment.GetEnvironmentVariable("NEXUS_CONFIG");
        return new ConfigStore(string.IsNullOrWhiteSpace(overridden)
            ? System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Nexus", "config.json")
            : overridden);
    }

    public ManagerConfig Load()
    {
        if (!File.Exists(Path))
            return new ManagerConfig();
        using var stream = File.OpenRead(Path);
        var loaded = JsonSerializer.Deserialize<ManagerConfig>(stream, Json.Options) ?? new ManagerConfig();
        // Rebuild so the lookup ignores case whatever the deserializer created.
        return loaded with { Projects = new(loaded.Projects, StringComparer.OrdinalIgnoreCase) };
    }

    /// <summary>Writes to a temporary file first, so a crash never leaves half a config.</summary>
    public void Save(ManagerConfig config)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(Path))!);
        var temporary = Path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(config, Json.Indented));
        File.Move(temporary, Path, overwrite: true);
    }
}
