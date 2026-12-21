namespace Nexus.Manager.Registry;

/// <summary>A registered Nexus add-in: one E3D process with its HTTP listener.</summary>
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
    DateTimeOffset LastSeen)
{
    /// <summary>"PROJECT/MODULE", the short form a person uses to pick a session.</summary>
    public string Label => $"{Project ?? "?"}/{Module ?? "?"}";
}
