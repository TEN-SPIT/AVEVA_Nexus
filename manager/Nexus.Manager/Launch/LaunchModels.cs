using Nexus.Manager.Registry;

namespace Nexus.Manager.Launch;

/// <summary>A request to start a session: a configured project (its name, or its unique E3D code), MDB and module overrides.</summary>
public sealed record LaunchRequest(string Project, string? Mdb = null, string? Module = null, bool Graphical = false);

public sealed record LaunchProgress(int ElapsedSeconds, int TotalSeconds, string Message);

public static class LaunchStates
{
    public const string Starting = "starting";
    public const string Ready = "ready";
    public const string Failed = "failed";
    public const string Stopped = "stopped";
}

/// <summary>What the window, the CLI and the tools show of a launch. No login, no command line.</summary>
public sealed record LaunchInfo
{
    public required string LaunchId { get; init; }
    public required string Name { get; init; }
    public required string Project { get; init; }
    public string? Mdb { get; init; }
    public required string Module { get; init; }
    public bool Graphical { get; init; }
    public required string State { get; init; }
    public string? Message { get; init; }
    public string? SessionId { get; init; }
    public DateTimeOffset StartedAt { get; init; }
    public int ElapsedSeconds { get; init; }
    public string? Mechanism { get; init; }
    public string? LogPath { get; init; }

    /// <summary>The last lines of stdout.log when the launch failed (password removed).</summary>
    public string? LogTail { get; init; }
}

public sealed record LaunchOutcome(bool Ok, string Message, LaunchInfo? Launch = null, Session? Session = null)
{
    public static LaunchOutcome Fail(string message, LaunchInfo? launch = null) => new(false, message, launch);
}

public sealed record StopOutcome(bool Ok, string Message);

/// <summary>Whether something answers on a loopback port (the add-in's HTTP listener).</summary>
public interface IPortProbe
{
    bool InUse(int port);
}

public sealed class TcpPortProbe : IPortProbe
{
    public bool InUse(int port)
    {
        try
        {
            using var client = new System.Net.Sockets.TcpClient();
            return client.ConnectAsync("127.0.0.1", port).Wait(TimeSpan.FromMilliseconds(500)) && client.Connected;
        }
        catch (AggregateException)
        {
            return false;
        }
        catch (System.Net.Sockets.SocketException)
        {
            return false;
        }
    }
}

/// <summary>Timings of <see cref="LaunchService"/> (tests shorten them).</summary>
public sealed record LaunchTimings
{
    public TimeSpan Poll { get; init; } = TimeSpan.FromMilliseconds(500);
    public TimeSpan ProgressEvery { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan DisableWait { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan StopWait { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan Maintain { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Overrides the config's launchTimeoutSeconds (tests).</summary>
    public TimeSpan? Timeout { get; init; }
}
