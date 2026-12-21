using ModelContextProtocol;
using Nexus.Manager.Registry;

namespace Nexus.Manager.Sessions;

/// <summary>
/// Picks the session a tool call goes to: the explicit <c>session</c> argument, else the one chosen with
/// use_session (while it is alive), else the only live session. Anything else is an error that lists the sessions.
/// </summary>
public sealed class SessionSelector(ISessionSource source)
{
    private volatile string? activeId;

    public string? ActiveId => activeId;

    public async Task<Session> ResolveAsync(string? session, CancellationToken ct)
    {
        var live = await source.ListAsync(ct);
        if (!string.IsNullOrWhiteSpace(session))
            return On(Find(live, session.Trim()));
        var all = live;
        live = live.Where(s => s.Enabled).ToList();
        if (live.Count == 0 && all.Count > 0)
            throw new McpException("Nexus is off in every open E3D session. " + AskToEnable + "\n" + Describe(all));
        if (live.FirstOrDefault(s => s.SessionId == activeId) is { } active)
            return active;
        return live.Count switch
        {
            1 => live[0],
            0 => throw new McpException(NoSessions),
            _ => throw new McpException(
                "Several E3D sessions are running; pass `session` or call use_session first.\n" + Describe(live)),
        };
    }

    public async Task<Session> UseAsync(string session, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(session))
            throw new McpException("session is empty.");
        var chosen = On(Find(await source.ListAsync(ct), session.Trim()));
        activeId = chosen.SessionId;
        return chosen;
    }

    private const string AskToEnable =
        "The user can switch it on with `nexus enable <session>`; do not do it for them unless they ask.";

    private static Session On(Session session) => session.Enabled
        ? session
        : throw new McpException($"Nexus is off in session {session.SessionId} ({session.Label}). {AskToEnable}");

    private const string NoSessions =
        "No E3D session is registered with the Nexus Manager. Start E3D and Nexus (the add-in registers by itself), " +
        "then call list_sessions.";

    /// <summary>
    /// Matches a session id, a unique prefix of one, "PROJECT/MODULE", "PROJECT/MDB" or the MDB alone (case-insensitive,
    /// with or without the MDB's leading '/'). When a name fits several sessions and only one of them has Nexus on,
    /// that one is chosen.
    /// </summary>
    public static Session Find(IReadOnlyList<Session> live, string key)
    {
        if (live.Count == 0)
            throw new McpException(NoSessions);
        var exact = live.FirstOrDefault(s => s.SessionId.Equals(key, StringComparison.OrdinalIgnoreCase));
        if (exact is not null)
            return exact;
        var matches = live.Where(s => s.SessionId.StartsWith(key, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 0)
            matches = live.Where(s => s.Label.Equals(key, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 0)
            matches = live.Where(s => MdbMatches(s, key)).ToList();
        if (matches.Count > 1 && matches.Count(s => s.Enabled) == 1)
            return matches.Single(s => s.Enabled);
        return matches.Count switch
        {
            1 => matches[0],
            0 => throw new McpException($"No session matches '{key}'.\n" + Describe(live)),
            _ => throw new McpException($"'{key}' matches several sessions; use more of the id.\n" + Describe(matches)),
        };
    }

    private static bool MdbMatches(Session s, string key)
    {
        static string Bare(string? mdb) => (mdb ?? "").TrimStart('/');
        if (s.Mdb is null)
            return false;
        var slash = key.IndexOf('/', 1);
        return slash > 0
            ? key[..slash].Equals(s.Project, StringComparison.OrdinalIgnoreCase)
              && Bare(key[(slash + 1)..]).Equals(Bare(s.Mdb), StringComparison.OrdinalIgnoreCase)
            : Bare(key).Equals(Bare(s.Mdb), StringComparison.OrdinalIgnoreCase);
    }

    private static string Describe(IEnumerable<Session> sessions) =>
        "Sessions: " + string.Join("; ", sessions.Select(s =>
            $"{s.SessionId} ({s.Label}, mdb {s.Mdb ?? "?"}, {(s.Enabled ? $"port {s.Port}" : "Nexus off")}{(s.Writable ? ", writable" : "")})"));
}
