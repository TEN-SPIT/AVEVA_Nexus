using System.ComponentModel;
using System.Text.Json.Nodes;
using ModelContextProtocol.Server;
using Nexus.Manager.AddIn;
using Nexus.Manager.Sessions;

namespace Nexus.Manager.Mcp;

[McpServerToolType]
public sealed class SessionTools(ISessionSource sessions, SessionSelector selector, NexusOperations nexus, TimeProvider time)
{
    public const string SessionDescription =
        "Session to use: its id, a unique prefix of the id, or PROJECT/MODULE. Omit to use the session chosen " +
        "with use_session, or the only one running.";

    [McpServerTool(Name = "list_sessions", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("""
        List the E3D sessions registered with the Nexus Manager: id, project, mdb, module, user, enabled, port,
        graphical, writable, age, and active (the session tool calls go to when they pass no `session`).

        Call this first when several E3D are open, then use_session or pass `session` to the other tools.
        `enabled: false` means Nexus is loaded in that E3D but turned off (no port): tool calls to it fail. Only the
        person can turn it on, from the Manager window (`nexus ui`); ask them to, there is no tool for it.
        """)]
    public async Task<JsonArray> ListSessions(CancellationToken ct) =>
        SessionView.ToJson(await sessions.ListAsync(ct), time.GetUtcNow(), selector.ActiveId);

    [McpServerTool(Name = "use_session", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("""
        Choose the session that later tool calls go to when they pass no `session`. Returns that session.
        Only for this MCP connection; it is forgotten when the session ends.
        """)]
    public async Task<JsonObject> UseSession(
        [Description("The session's id, a unique prefix of the id, or PROJECT/MODULE (see list_sessions).")] string session,
        CancellationToken ct)
    {
        var chosen = await selector.UseAsync(session, ct);
        return SessionView.ToJson(chosen, time.GetUtcNow(), selector.ActiveId);
    }

    [McpServerTool(Name = "session_info", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("""
        Return the E3D session: project, MDB, user, module, E3D version and whether Nexus is in read-only mode,
        plus `session`, the id of the session that answered.

        Call this first to check that E3D is running and which project you are looking at.
        """)]
    public async Task<JsonNode?> SessionInfo([Description(SessionDescription)] string? session = null,
        CancellationToken ct = default)
    {
        var target = await selector.ResolveAsync(session, ct);
        var info = await nexus.CallAsync(target, HttpMethod.Get, "/api/Session/Info", ct: ct);
        if (info is JsonObject fields)
            fields["session"] = target.SessionId;
        return info;
    }
}
