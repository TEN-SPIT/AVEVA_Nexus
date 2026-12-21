namespace Nexus.Manager.Registry;

/// <summary>
/// A registered Nexus add-in: one E3D process. While Nexus is off in it (<paramref name="Enabled"/> false) there is
/// no HTTP listener: port 0 and an empty base URL.
/// </summary>
public sealed record Session(
    string SessionId,
    string? LaunchId,
    int Pid,
    int Port,
    string BaseUrl,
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
    bool Enabled = true,
    string? LastError = null)
{
    /// <summary>"PROJECT/MODULE", the short form a person uses to pick a session.</summary>
    public string Label => $"{Project ?? "?"}/{Module ?? "?"}";
}
