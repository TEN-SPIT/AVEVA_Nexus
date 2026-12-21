namespace Nexus.Manager.Config;

/// <summary>
/// How to start one E3D project (the fields of launcher/config/projects.example.json without port and password).
/// Never holds a secret: the port is chosen at launch and the password lives in the Windows Credential Manager.
/// </summary>
public sealed record ProjectConfig
{
    public string Product { get; init; } = "E3D";
    public string? Module3d { get; init; }
    public string Module { get; init; } = "DESIGN";
    public string? Init { get; init; }
    public string? Mon { get; init; }
    public required string Project { get; init; }
    public string? User { get; init; }
    public string? Auth { get; init; }
    public string? Mdb { get; init; }

    /// <summary>
    /// Turn Nexus on by itself in every E3D of this project (matched by <see cref="Project"/>, ignoring case) as soon
    /// as it shows up in the Manager. Off by default: Nexus stays off until the person turns it on.
    /// </summary>
    public bool AutoEnable { get; init; }
}

public sealed record ManagerConfig
{
    public SortedDictionary<string, ProjectConfig> Projects { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}
