using ModelContextProtocol;
using Nexus.Manager.Registry;

namespace Nexus.Manager.Sessions;

/// <summary>
/// Picks the session a tool call goes to: the explicit <c>session</c> argument, else the one chosen with
/// use_session (while it is alive), else the only live session. Anything else is an error that lists the sessions.
/// Only sessions with Nexus on (<see cref="Session.Enabled"/>) can receive a call: a session that is present but off
/// is an error telling the person to turn it on in the Manager window.
/// </summary>
public sealed class SessionSelector(ISessionSource source)
{
    private volatile string? activeId;

    public string? ActiveId => activeId;

    public async Task<Session> ResolveAsync(string? session, CancellationToken ct)
    {
        var live = await source.ListAsync(ct);
        if (!string.IsNullOrWhiteSpace(session))
            return EnsureOn(Find(live, session.Trim()));
        if (live.FirstOrDefault(s => s.SessionId == activeId) is { } active)
            return EnsureOn(active);
        var on = live.Where(s => s.Enabled).ToList();
        return on.Count switch
        {
            1 => on[0],
            0 when live.Count == 0 => throw new McpException(NoSessions),
            0 when live.Count == 1 => EnsureOn(live[0]),
            0 => throw new McpException(
                "Nexus is off in every E3D session: the person turns it on from the Manager window (nexus ui).\n" +
                Describe(live)),
            _ => throw new McpException(
                "Several E3D sessions have Nexus on; pass `session` or call use_session first.\n" + Describe(live)),
        };
    }

    public static string OffMessage(Session s) =>
        $"Nexus is off in session {s.SessionId} ({s.Label}, mdb {s.Mdb ?? "?"}): turn it on from the Manager " +
        "window (nexus ui). Ask the person to do it; it cannot be done from here.";

    private static Session EnsureOn(Session s) => s.Enabled ? s : throw new McpException(OffMessage(s));

    public async Task<Session> UseAsync(string session, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(session))
            throw new McpException("session is empty.");
        var chosen = Find(await source.ListAsync(ct), session.Trim());
        activeId = chosen.SessionId;
        return chosen;
    }

    private const string NoSessions =
        "No E3D session is registered with the Nexus Manager. Start E3D and Nexus (the add-in registers by itself), " +
        "then call list_sessions.";

    /// <summary>Matches a session id, a unique prefix of one, or "PROJECT/MODULE" (case-insensitive).</summary>
    private static Session Find(IReadOnlyList<Session> live, string key)
    {
        if (live.Count == 0)
            throw new McpException(NoSessions);
        var exact = live.FirstOrDefault(s => s.SessionId.Equals(key, StringComparison.OrdinalIgnoreCase));
        if (exact is not null)
            return exact;
        var matches = live.Where(s => s.SessionId.StartsWith(key, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 0)
            matches = live.Where(s => s.Label.Equals(key, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count > 1 && matches.Count(s => s.Enabled) == 1)
            return matches.Single(s => s.Enabled); // the same PROJECT/MODULE open twice, only one with Nexus on
        return matches.Count switch
        {
            1 => matches[0],
            0 => throw new McpException($"No session matches '{key}'.\n" + Describe(live)),
            _ => throw new McpException($"'{key}' matches several sessions; use more of the id.\n" + Describe(matches)),
        };
    }

    private static string Describe(IEnumerable<Session> sessions) =>
        "Sessions: " + string.Join("; ", sessions.Select(s =>
            $"{s.SessionId} ({s.Label}, mdb {s.Mdb ?? "?"}, " +
            (s.Enabled ? $"port {s.Port}{(s.Writable ? ", writable" : "")}" : "Nexus off") + ")"));
}
