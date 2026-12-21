using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Nexus.Manager.Config;
using Nexus.Manager.Launch;
using Nexus.Manager.Registry;

namespace Nexus.Manager.Tests;

public sealed class FakeLaunched : ILaunchedProcess
{
    public string Mechanism => "fake";
    public int RootPid { get; init; } = 7000;
    public volatile bool Alive = true;
    public bool IsAlive => Alive;
    public List<ProcessIdentity> Known { get; } = [];
    public IReadOnlyCollection<ProcessIdentity> Members => Known;
    public ConcurrentQueue<int> Adopted { get; } = new();
    public int Kills;
    public Action? OnKill { get; set; }
    public void Refresh() { }
    public void Adopt(int pid) => Adopted.Enqueue(pid);
    public void Kill()
    {
        Interlocked.Increment(ref Kills);
        Alive = false;
        OnKill?.Invoke();
    }
    public void Dispose() { }
}

/// <summary>Records each launch; <see cref="OnStart"/> plays the E3D side (registrations) for a test.</summary>
public sealed class FakeLauncher : ISessionLauncher
{
    public ConcurrentQueue<LaunchCommand> Commands { get; } = new();
    public ConcurrentQueue<FakeLaunched> Started { get; } = new();
    public Action<LaunchCommand, FakeLaunched>? OnStart { get; set; }
    public List<IReadOnlyList<ProcessIdentity>> Reattached { get; } = [];

    public ILaunchedProcess Start(LaunchCommand command)
    {
        var launched = new FakeLaunched { Known = { new ProcessIdentity(7000, DateTime.UnixEpoch) } };
        Commands.Enqueue(command);
        Started.Enqueue(launched);
        OnStart?.Invoke(command, launched);
        return launched;
    }

    public ILaunchedProcess Reattach(IEnumerable<ProcessIdentity> known)
    {
        var list = known.ToList();
        Reattached.Add(list);
        var launched = new FakeLaunched();
        launched.Known.AddRange(list);
        Started.Enqueue(launched);
        return launched;
    }

    public static string LaunchIdOf(LaunchCommand command) =>
        Regex.Match(command.CommandLine, "NEXUS_LAUNCH_ID=([0-9a-f-]+)&&").Groups[1].Value;
}

public sealed class FakePorts : IPortProbe
{
    public HashSet<int> Busy { get; } = [];
    public bool InUse(int port) => Busy.Contains(port);
}

/// <summary>Keeps every formatted log line, to check what a log would show.</summary>
public sealed class CapturingLogger<T> : ILogger<T>
{
    public ConcurrentQueue<string> Lines { get; } = new();
    public string Text => string.Join("\n", Lines);
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        Lines.Enqueue(formatter(state, exception) + (exception is null ? "" : " " + exception));
}

/// <summary>A config with one password project and one Windows-auth project, an add-in DLL and a run folder.</summary>
public sealed class LaunchFixture : IDisposable
{
    public const string Secret = "Top-Secret9";
    public string Directory { get; } = System.IO.Directory.CreateTempSubdirectory("nexus-launch-").FullName;
    public ConfigStore Store { get; }
    public FakeCredentialStore Credentials { get; } = new();

    public LaunchFixture()
    {
        Store = new ConfigStore(Path.Combine(Directory, "config.json"));
        var dll = Path.Combine(Directory, "AVEVA_Nexux_Addin.dll");
        File.WriteAllText(dll, "");
        var config = new ManagerConfig { AddinPath = dll, RunDir = Path.Combine(Directory, "run") };
        config.Projects["Car"] = new ProjectConfig
        {
            Project = "CARMCP", User = "SYSTEM", Mdb = "/CAR", Module = "DESIGN", Module3d = "DESIGN",
            Mon = "/opt/aveva/mon.exe", Init = "/opt/aveva/e3d.init",
        };
        config.Projects["Ad"] = config.Projects["Car"] with { Project = "ADPROJ", Auth = "windows", User = "JDOE" };
        Store.Save(config);
        Credentials.Write("CARMCP", "SYSTEM", Secret);
    }

    public static Session Registered(string launchId, string? module, bool enabled, int pid = 8100, int port = 5333,
        string id = "s-launched") =>
        new(id, launchId, pid, enabled ? port : null, enabled ? $"http://localhost:{port}" : null, null, "CARMCP", "/CAR",
            module, "SYSTEM", "3.1", false, false, "1.0", default, default, enabled);

    public void Dispose() => System.IO.Directory.Delete(Directory, recursive: true);
}
