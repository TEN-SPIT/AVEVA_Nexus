using System.Text.Json;

namespace Nexus.Manager.Launch;

/// <summary>One launch as kept in launches.json: enough for a later Manager process to recognise and stop it.</summary>
public sealed record LaunchRecord
{
    public required string LaunchId { get; init; }
    public required string Name { get; init; }
    public required string Project { get; init; }
    public string? Mdb { get; init; }
    public required string Module { get; init; }
    public bool Graphical { get; init; }
    public DateTimeOffset StartedAt { get; init; }
    public string? LogPath { get; init; }
    public string? SessionId { get; init; }
    public List<ProcessIdentity> Processes { get; init; } = [];
}

/// <summary>
/// launches.json in the run folder: the sessions this Manager (or an earlier one) launched and that may still run.
/// The owner Manager can exit (it is often a `nexus mcp` of a Claude Code window) while its E3D keep running; the
/// next owner reads this file to know which sessions it may stop, and exactly which processes are theirs. No secret.
/// </summary>
public sealed class LaunchStore(string path)
{
    private readonly Lock gate = new();

    public string Path { get; } = path;

    public List<LaunchRecord> Load()
    {
        lock (gate)
        {
            try
            {
                if (!File.Exists(Path))
                    return [];
                return JsonSerializer.Deserialize<List<LaunchRecord>>(File.ReadAllText(Path), Json.Options) ?? [];
            }
            catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
            {
                return [];
            }
        }
    }

    public void Save(IEnumerable<LaunchRecord> records)
    {
        lock (gate)
        {
            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(Path))!);
                var temporary = Path + ".tmp";
                File.WriteAllText(temporary, JsonSerializer.Serialize(records.ToList(), Json.Indented));
                File.Move(temporary, Path, overwrite: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // best effort: losing the file only means a later Manager cannot stop these sessions
            }
        }
    }
}
