using System.Diagnostics;
using ModelContextProtocol;
using Nexus.Manager.Control;
using Nexus.Manager.Registry;
using Nexus.Manager.Sessions;

namespace Nexus.Manager.Cli;

public static class SessionsCommand
{
    public static async Task<int> RunAsync(ControlClient control, TextWriter output, TextWriter error)
    {
        var sessions = await control.ListAsync();
        if (sessions is null)
        {
            error.WriteLine(NoManager);
            return 1;
        }
        if (sessions.Count == 0)
            output.WriteLine("No E3D session is registered.");
        else
            Write(sessions, output);

        var known = sessions.Select(s => s.Pid).ToHashSet();
        var others = OpenE3d().Where(p => !known.Contains(p.Pid)).ToList();
        if (others.Count > 0)
            output.WriteLine("\nE3D open without the Nexus add-in (cannot be switched on from here): " +
                             string.Join(", ", others.Select(p => $"{p.Name} (PID {p.Pid})")));
        return 0;
    }

    private static void Write(IReadOnlyList<Session> sessions, TextWriter output)
    {
        var now = DateTimeOffset.UtcNow;
        Table.Write(output,
            ["ID", "NEXUS", "PROJECT", "MODULE", "MDB", "USER", "PORT", "MODE", "WRITABLE", "AGE"],
            sessions.Select(s => new[]
            {
                ShortId(s, sessions), s.Enabled ? "on" : "off", s.Project ?? "", s.Module ?? "", s.Mdb ?? "", s.User ?? "",
                s.Enabled ? s.Port.ToString() : "-", s.Graphical ? "graphical" : "tty", s.Writable ? "yes" : "no",
                SessionView.Age(now - s.RegisteredAt),
            }));
    }

    /// <summary><c>nexus enable|disable [session]</c>: the session may be left out when only one is open.</summary>
    public static Task<int> SwitchAsync(ControlClient control, bool on, string? key, TextWriter output, TextWriter error) =>
        ChangeAsync(control, on ? "enable" : "disable", key, output, error);

    /// <summary>
    /// <c>nexus enable|disable|edit|readonly [session]</c>. edit: Claude may change the model of that session (PML runs
    /// and every writable database open); readonly: it may only read. Saving still goes only through save_work.
    /// </summary>
    public static async Task<int> ChangeAsync(ControlClient control, string verb, string? key, TextWriter output, TextWriter error)
    {
        try
        {
            var sessions = await control.ListAsync();
            if (sessions is null)
            {
                error.WriteLine(NoManager);
                return 1;
            }
            if (string.IsNullOrWhiteSpace(key) && sessions.Count > 1)
            {
                error.WriteLine($"Several sessions are open: say which one, e.g. nexus {verb} {ShortId(sessions[0], sessions)}");
                Write(sessions, error);
                return 1;
            }
            var target = string.IsNullOrWhiteSpace(key) && sessions.Count == 1
                ? sessions[0]
                : SessionSelector.Find(sessions, (key ?? "").Trim());
            var now = verb switch
            {
                "enable" or "disable" => await control.SwitchAsync(target.SessionId, verb == "enable"),
                _ => await control.SetAccessAsync(target.SessionId, verb == "edit"),
            };
            if (now is null)
            {
                error.WriteLine("The Nexus Manager did not answer; check with `nexus sessions`.");
                return 1;
            }
            output.WriteLine(Describe(now));
            return 0;
        }
        catch (Exception e) when (e is McpException or InvalidOperationException)
        {
            error.WriteLine(e.Message);
            return 1;
        }
    }

    public static string Describe(Session s) =>
        $"Nexus is {(s.Enabled ? $"on (port {s.Port}), {(s.Writable ? "edit" : "read-only")}" : "off")} in {s.Label}, mdb {s.Mdb ?? "?"}.";

    private const string NoManager =
        "No Nexus Manager is running (start one with `nexus serve`, or let Claude Code start `nexus mcp`).";

    /// <summary>The first 8 characters, or the whole id if another session starts the same.</summary>
    private static string ShortId(Session s, IReadOnlyList<Session> all)
    {
        var head = s.SessionId.Length > 8 ? s.SessionId[..8] : s.SessionId;
        return all.Count(o => o.SessionId.StartsWith(head, StringComparison.OrdinalIgnoreCase)) == 1 ? head : s.SessionId;
    }

    private static readonly Dictionary<string, string> Modules = new() { ["des"] = "Design", ["cata"] = "Paragon" };

    private static IEnumerable<(string Name, int Pid)> OpenE3d()
    {
        foreach (var (process, module) in Modules)
            foreach (var p in Process.GetProcessesByName(process))
                using (p)
                    yield return (module, p.Id);
    }
}
