namespace Nexus.Manager.Registry;

/// <summary>
/// A Nexus add-in loaded in one E3D process. <see cref="Enabled"/> is true while its HTTP listener runs; while it
/// is false (protocol v2: present but off) <see cref="Port"/>, <see cref="BaseUrl"/> and <see cref="Token"/> are null.
/// </summary>
public sealed record Session(
    string SessionId,
    string? LaunchId,
    int Pid,
    int? Port,
    string? BaseUrl,
    string? Token,
    string? Project,
    string? Mdb,
    string? Module,
    string? User,
    string? E3dVersion,
    bool Graphical,
    bool Writable,
    string? AddinVersion,
    DateTimeOffset RegisteredAt,
    DateTimeOffset LastSeen,
    bool Enabled = true)
{
    /// <summary>"PROJECT/MODULE", the short form a person uses to pick a session.</summary>
    public string Label => $"{Project ?? "?"}/{Module ?? "?"}";
}
