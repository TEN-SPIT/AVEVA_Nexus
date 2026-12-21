using System.Diagnostics;
using Nexus.Manager.Registry;

namespace Nexus.Manager.Launch;

/// <summary>
/// Closes a background (TTY) E3D that Nexus started. Never a graphical E3D: that one is the person's own session and
/// only they close it. Nothing is saved: unsaved changes in that session are lost, as when E3D is killed.
/// </summary>
public static class SessionStopper
{
    /// <summary>Why this session cannot be closed from Nexus, or null when it can.</summary>
    public static string? WhyNot(Session session) =>
        session.Graphical ? "That E3D has a window: it is the user's own session, and only they close it."
        : session.LaunchId is null ? "That background E3D was not started by Nexus; close it where it was started."
        : null;

    /// <summary>Kills the E3D process (and its children) of that session. Throws with the reason when it may not.</summary>
    public static void Stop(Session session)
    {
        if (WhyNot(session) is { } reason)
            throw new InvalidOperationException(reason);
        Process e3d;
        try { e3d = Process.GetProcessById(session.Pid); }
        catch (ArgumentException) { return; } // already gone
        using (e3d)
        {
            // des: Design, cata: Paragon, mon: a session that stayed in the Monitor.
            if (!new[] { "des", "cata", "mon" }.Contains(e3d.ProcessName, StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException($"PID {session.Pid} is {e3d.ProcessName}, not E3D: not stopped.");
            var consoles = ProcessTree.SiblingConsoles(ProcessTree.Snapshot(), session.Pid);
            e3d.Kill(entireProcessTree: true);
            e3d.WaitForExit(10_000);
            foreach (var id in consoles)
            {
                try
                {
                    using var console = Process.GetProcessById(id);
                    console.Kill(entireProcessTree: true);
                }
                catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // already gone
                }
            }
        }
    }
}
