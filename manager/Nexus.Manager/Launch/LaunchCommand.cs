namespace Nexus.Manager.Launch;

/// <summary>
/// What starts one E3D: the command line for Win32_Process.Create (it holds the password, so it is never logged, shown
/// or returned: use <see cref="Redacted"/>), the folder it runs in, and the session macro E3D runs at start.
/// </summary>
public sealed class LaunchCommand
{
    public required string CommandLine { get; init; }

    /// <summary>The command line with the password replaced by ***: the only form that may be logged.</summary>
    public required string Redacted { get; init; }

    public required string WorkingDirectory { get; init; }

    public required string RunDirectory { get; init; }

    public required string MacroPath { get; init; }

    public required string MacroText { get; init; }

    /// <summary>stdout and stderr of mon.exe (TTY only); null for a graphical E3D (its output is not redirected).</summary>
    public string? LogPath { get; init; }

    public required bool Graphical { get; init; }

    public override string ToString() => Redacted;
}

/// <summary>Raised when a launch cannot be prepared (unknown project, missing setting, unsafe value).</summary>
public sealed class LaunchException(string message) : Exception(message);
