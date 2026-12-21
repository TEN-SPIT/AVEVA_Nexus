namespace Nexus.Manager.Registry;

/// <summary>The sessions known to this Manager. Thread-safe.</summary>
public sealed class SessionRegistry(TimeProvider time, IProcessProbe processes)
{
    /// <summary>A session that sent nothing for this long is hidden until its next message.</summary>
    public static readonly TimeSpan Silence = TimeSpan.FromSeconds(15);

    private readonly Dictionary<string, Session> sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Func<PipeMessage, CancellationToken, Task>> links = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock gate = new();

    /// <param name="send">Writes to the add-in's connection, for <see cref="SwitchAsync"/>.</param>
    public Session Register(Session session, Func<PipeMessage, CancellationToken, Task>? send = null)
    {
        var now = time.GetUtcNow();
        session = session with { RegisteredAt = now, LastSeen = now };
        lock (gate)
        {
            sessions[session.SessionId] = session;
            if (send is null)
                links.Remove(session.SessionId);
            else
                links[session.SessionId] = send;
        }
        return session;
    }

    /// <summary>
    /// Asks the add-in to switch Nexus on or off and waits until it reports so. Returns the session as it is then;
    /// throws <see cref="InvalidOperationException"/> with the reason when it did not happen.
    /// </summary>
    public Task<Session> SwitchAsync(string sessionId, bool on, TimeSpan timeout, CancellationToken ct)
    {
        lock (gate)
        {
            // A background E3D runs Nexus from its start macro: switched off, it leaves the registry and nothing can
            // reach it or switch it on again. It is closed instead.
            if (!on && sessions.TryGetValue(sessionId, out var session) && !session.Graphical)
                throw new InvalidOperationException(
                    "A background session cannot be switched off: close it instead (Cerrar sesión, nexus stop or stop_session).");
        }
        return RequestAsync(sessionId, PipeMessage.Switch(sessionId, on), s => s.Enabled == on, timeout, ct);
    }

    /// <summary>Read-only (false) or edit (true) in that session; waits until the add-in reports it, like SwitchAsync.</summary>
    public Task<Session> SetAccessAsync(string sessionId, bool writable, TimeSpan timeout, CancellationToken ct)
    {
        lock (gate)
        {
            if (sessions.TryGetValue(sessionId, out var session) && !session.Enabled && writable)
                throw new InvalidOperationException("Nexus is off in that session: switch it on first.");
        }
        return RequestAsync(sessionId, PipeMessage.Access(sessionId, writable), s => s.Writable == writable, timeout, ct);
    }

    private async Task<Session> RequestAsync(string sessionId, PipeMessage message, Func<Session, bool> done,
        TimeSpan timeout, CancellationToken ct)
    {
        Func<PipeMessage, CancellationToken, Task>? send;
        lock (gate)
        {
            if (!sessions.TryGetValue(sessionId, out var session))
                throw new InvalidOperationException($"No session '{sessionId}' is registered.");
            if (done(session))
                return session;
            if (!links.TryGetValue(sessionId, out send))
                throw new InvalidOperationException("That session's connection cannot take requests.");
            sessions[sessionId] = session with { LastError = null };
        }
        await send(message, ct);

        for (var waited = TimeSpan.Zero; waited < timeout; waited += SwitchPoll)
        {
            await Task.Delay(SwitchPoll, ct);
            lock (gate)
            {
                if (!sessions.TryGetValue(sessionId, out var session))
                    throw new InvalidOperationException("The E3D session ended.");
                if (done(session))
                    return session;
                if (session.LastError is { } error)
                    throw new InvalidOperationException(error);
            }
        }
        throw new InvalidOperationException(
            $"E3D did not confirm within {timeout.TotalSeconds:0} s (is it busy, or is its Nexus older than this command?).");
    }

    private static readonly TimeSpan SwitchPoll = TimeSpan.FromMilliseconds(50);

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
        {
            sessions.Remove(sessionId);
            links.Remove(sessionId);
        }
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
            {
                sessions.Remove(dead.SessionId);
                links.Remove(dead.SessionId);
            }
            return sessions.Values
                .Where(s => now - s.LastSeen <= Silence)
                .OrderBy(s => s.RegisteredAt)
                .ToList();
        }
    }
}
