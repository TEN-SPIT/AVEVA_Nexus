namespace Nexus.Manager.Launch;

/// <summary>Starts the E3D of a launch (Windows: WMI + Job Object) and gives back a handle on its process tree.</summary>
public interface ISessionLauncher
{
    /// <summary>Starts <paramref name="command"/>; the macro file is already written. Throws <see cref="LaunchException"/>.</summary>
    ILaunchedProcess Start(LaunchCommand command);

    /// <summary>
    /// A handle on the tree of a launch made by an earlier Manager process (from launches.json): only the processes
    /// recorded then (and still the same: pid and start time) and their descendants.
    /// </summary>
    ILaunchedProcess Reattach(IEnumerable<ProcessIdentity> known);
}

/// <summary>A process, told apart from a later one that reuses its pid by its start time.</summary>
public sealed record ProcessIdentity(int Pid, DateTime StartUtc);

/// <summary>The processes of one launch. Only these are ever killed.</summary>
public interface ILaunchedProcess : IDisposable
{
    /// <summary>"job" (Windows Job Object, plus the tree) or "tree" (parent-pid snapshots only).</summary>
    string Mechanism { get; }

    int RootPid { get; }

    /// <summary>Whether any process of the launch still runs (after the last <see cref="Refresh"/>).</summary>
    bool IsAlive { get; }

    /// <summary>The processes known to belong to the launch (alive or not), for launches.json.</summary>
    IReadOnlyCollection<ProcessIdentity> Members { get; }

    /// <summary>Looks for new descendants of the launch's processes and drops the ones that exited.</summary>
    void Refresh();

    /// <summary>A pid that registered with this launch's NEXUS_LAUNCH_ID (the E3D process itself) joins the tree.</summary>
    void Adopt(int pid);

    /// <summary>Terminates every process of the launch, and nothing else.</summary>
    void Kill();
}

/// <summary>One row of a process snapshot.</summary>
public sealed record ProcessEntry(int Pid, int ParentPid, DateTime? StartUtc, string Name);

/// <summary>The processes of the machine (Windows: Toolhelp32 snapshot), as the tree tracker sees them.</summary>
public interface IProcessTable
{
    IReadOnlyList<ProcessEntry> Snapshot();

    /// <summary>Terminates <paramref name="process"/> if it still runs with that start time; false otherwise.</summary>
    bool Kill(ProcessIdentity process);
}
