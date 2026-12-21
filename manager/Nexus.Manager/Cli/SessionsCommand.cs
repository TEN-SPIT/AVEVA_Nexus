using Nexus.Manager.Control;
using Nexus.Manager.Sessions;

namespace Nexus.Manager.Cli;

public static class SessionsCommand
{
    public static async Task<int> RunAsync(ControlClient control, TextWriter output, TextWriter error)
    {
        var sessions = await control.ListAsync();
        if (sessions is null)
        {
            error.WriteLine("No Nexus Manager is running (start one with `nexus serve`, or let Claude Code start `nexus mcp`).");
            return 1;
        }
        if (sessions.Count == 0)
        {
            output.WriteLine("No E3D session is registered.");
            return 0;
        }
        var now = DateTimeOffset.UtcNow;
        Table.Write(output,
            ["ID", "PROJECT", "MODULE", "MDB", "USER", "NEXUS", "PORT", "MODE", "WRITABLE", "AGE"],
            sessions.Select(s => new[]
            {
                s.SessionId, s.Project ?? "", s.Module ?? "", s.Mdb ?? "", s.User ?? "", s.Enabled ? "on" : "off", s.Port?.ToString() ?? "",
                s.Graphical ? "graphical" : "tty", s.Writable ? "yes" : "no", SessionView.Age(now - s.RegisteredAt),
            }));
        return 0;
    }
}
