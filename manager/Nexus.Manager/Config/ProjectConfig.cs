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
    /// <summary>Default for <see cref="LaunchTimeoutSeconds"/>: E3D can take minutes to open a big project.</summary>
    public const int DefaultLaunchTimeoutSeconds = 600;

    public SortedDictionary<string, ProjectConfig> Projects { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The Nexus runtime folder (the one with current.txt and versions\&lt;version&gt;\AVEVA_Nexux_Addin.dll, or bin\):
    /// where the Manager takes the add-in DLL that E3D imports when the Manager launches a session.
    /// </summary>
    public string? RuntimeDir { get; init; }

    /// <summary>The add-in DLL to import (with or without .dll). Wins over <see cref="RuntimeDir"/>.</summary>
    public string? AddinPath { get; init; }

    /// <summary>
    /// Where launched sessions keep their macro and stdout.log (one folder per launch). Default: a "run" folder next
    /// to the config file. E3D takes the macro path on its command line, so it may not contain spaces.
    /// </summary>
    public string? RunDir { get; init; }

    /// <summary>How long start_session waits for the session to register in the right module with Nexus on.</summary>
    public int? LaunchTimeoutSeconds { get; init; }
}
