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
}

public sealed record ManagerConfig
{
    /// <summary>The Nexus runtime folder that starts E3D sessions (Start-Nexus.ps1, versions, config\projects.json).</summary>
    public string? Runtime { get; init; }

    public SortedDictionary<string, ProjectConfig> Projects { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}
