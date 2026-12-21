using Nexus.Manager.Config;
using Nexus.Manager.Control;
using Nexus.Manager.Sessions;

namespace Nexus.Manager.Launch;

/// <summary>
/// start_session / stop_session / <c>nexus session</c> from any Manager process: the owner launches and stops itself
/// (it holds the add-in pipes, the Job Objects and launches.json); any other process hands the request to the owner
/// over the control pipe. No login ever travels: the owner reads it from its credential store.
/// </summary>
public sealed class SessionLaunches(ManagerHost host, LaunchService local, ControlClient control, ConfigStore config)
{
    private static readonly TimeSpan Margin = TimeSpan.FromSeconds(60);

    public async Task<LaunchOutcome> StartAsync(LaunchRequest request, IProgress<LaunchProgress>? progress, CancellationToken ct)
    {
        if (host.IsOwner)
            return await local.StartAsync(request, progress, ct);
        var seconds = config.Load().LaunchTimeoutSeconds is > 0 and int s ? s : ManagerConfig.DefaultLaunchTimeoutSeconds;
        return await control.StartAsync(request, progress, TimeSpan.FromSeconds(seconds) + Margin, ct)
            ?? LaunchOutcome.Fail("No answer from the Nexus Manager that owns the sessions (it may have exited). " +
                "Call list_sessions: the session may still appear.");
    }

    public async Task<StopOutcome> StopAsync(string session, CancellationToken ct)
    {
        if (host.IsOwner)
            return await local.StopAsync(session, ct);
        return await control.StopAsync(session, ct)
            ?? new StopOutcome(false, "No Nexus Manager answers on the control pipe.");
    }
}

/// <summary>Where there is no WMI (not Windows): every launch fails with a clear message.</summary>
public sealed class UnsupportedSessionLauncher : ISessionLauncher
{
    public ILaunchedProcess Start(LaunchCommand command) =>
        throw new LaunchException("Launching E3D needs Windows (WMI). E3D was not started.");

    public ILaunchedProcess Reattach(IEnumerable<ProcessIdentity> known) => new LaunchedTree(new ProcessTree(new EmptyTable()), 0, null);

    private sealed class EmptyTable : IProcessTable
    {
        public IReadOnlyList<ProcessEntry> Snapshot() => [];
        public bool Kill(ProcessIdentity process) => false;
    }
}
