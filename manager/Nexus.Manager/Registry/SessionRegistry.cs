namespace Nexus.Manager.Registry;

/// <summary>The sessions known to this Manager. Thread-safe.</summary>
public sealed class SessionRegistry(TimeProvider time, IProcessProbe processes)
{
    /// <summary>A session that sent nothing for this long is hidden until its next message.</summary>
    public static readonly TimeSpan Silence = TimeSpan.FromSeconds(15);

    private readonly Dictionary<string, Session> sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock gate = new();

    public Session Register(Session session)
    {
        var now = time.GetUtcNow();
        session = session with { RegisteredAt = now, LastSeen = now };
        lock (gate)
            sessions[session.SessionId] = session;
        return session;
    }

    /// <summary>Marks the session as alive and applies <paramref name="change"/>; false if it is not registered.</summary>
    public bool Touch(string sessionId, Func<Session, Session>? change = null)
    {
        lock (gate)
        {
            if (!sessions.TryGetValue(sessionId, out var session))
                return false;
            sessions[sessionId] = (change?.Invoke(session) ?? session) with { LastSeen = time.GetUtcNow() };
            return true;
        }
    }

    public void Remove(string sessionId)
    {
        lock (gate)
            sessions.Remove(sessionId);
    }

    /// <summary>
    /// Live sessions, oldest first. Sessions whose process died are removed; silent ones are left out but
    /// kept, so a heartbeat after a long E3D freeze brings them back.
    /// </summary>
    public IReadOnlyList<Session> Live()
    {
        var now = time.GetUtcNow();
        lock (gate)
        {
            foreach (var dead in sessions.Values.Where(s => !processes.IsAlive(s.Pid)).ToList())
                sessions.Remove(dead.SessionId);
            return sessions.Values
                .Where(s => now - s.LastSeen <= Silence)
                .OrderBy(s => s.RegisteredAt)
                .ToList();
        }
    }
}
