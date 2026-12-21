using Nexus.Manager.Control;
using Nexus.Manager.Sessions;

namespace Nexus.Manager.Commands;

/// <summary>
/// Turns Nexus on or off, switches read-only / edit and asks for the permissions-panel link of one E3D session.
/// In the owner Manager the command goes down the session's pipe; in any other Manager process it is handed to the
/// owner over the control pipe. Used by the Manager window only: never exposed as an MCP tool.
/// </summary>
public sealed class SessionCommands(ManagerHost host, AddInConnections local, ControlClient control)
{
    public Task<CommandResult> EnableAsync(string sessionId, CancellationToken ct = default) =>
        SendAsync(sessionId, CommandNames.Enable, null, ct);

    public Task<CommandResult> DisableAsync(string sessionId, CancellationToken ct = default) =>
        SendAsync(sessionId, CommandNames.Disable, null, ct);

    public Task<CommandResult> SetWritableAsync(string sessionId, bool writable, CancellationToken ct = default) =>
        SendAsync(sessionId, CommandNames.SetWritable, writable, ct);

    public Task<CommandResult> PanelLinkAsync(string sessionId, CancellationToken ct = default) =>
        SendAsync(sessionId, CommandNames.PanelLink, null, ct);

    public async Task<CommandResult> SendAsync(string sessionId, string command, bool? writable, CancellationToken ct = default)
    {
        if (host.IsOwner)
            return await local.SendAsync(sessionId, command, writable, ct);
        return await control.CommandAsync(sessionId, command, writable, ct)
            ?? CommandResult.Fail("No Nexus Manager answers on the control pipe.");
    }
}
