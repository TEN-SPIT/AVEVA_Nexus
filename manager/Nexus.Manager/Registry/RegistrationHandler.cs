using System.Text.Json;

namespace Nexus.Manager.Registry;

/// <summary>
/// The protocol logic of one add-in pipe connection, without I/O: takes a line, returns the reply (or null).
/// A connection may only refer to the sessions it registered itself.
/// </summary>
/// <param name="onRegistered">Called after a register was accepted (before the ack is written).</param>
/// <param name="onRemoved">Called when a session of this connection is gone (bye, or the pipe closed).</param>
/// <param name="onResult">Called for each <c>result</c> line (answer to a Manager command).</param>
public sealed class RegistrationHandler(
    SessionRegistry registry,
    Action<Session>? onRegistered = null,
    Action<string>? onRemoved = null,
    Action<PipeMessage>? onResult = null)
{
    private readonly HashSet<string> owned = new(StringComparer.OrdinalIgnoreCase);

    public PipeMessage? Handle(string line)
    {
        PipeMessage? message;
        try
        {
            message = JsonSerializer.Deserialize<PipeMessage>(line, Json.Options);
        }
        catch (JsonException e)
        {
            return PipeMessage.Error($"Invalid JSON: {e.Message}");
        }
        if (message is null)
            return PipeMessage.Error("Expected a JSON object.");

        if (message.Type == "register")
            return Register(message);
        if (message.Type == "result")
        {
            if (string.IsNullOrEmpty(message.Id))
                return PipeMessage.Error("result needs an id.");
            onResult?.Invoke(message);
            return null;
        }
        if (string.IsNullOrEmpty(message.SessionId) || !owned.Contains(message.SessionId))
            return PipeMessage.Error($"Unknown sessionId '{message.SessionId}' on this connection; send register first.");

        switch (message.Type)
        {
            case "heartbeat":
                registry.Touch(message.SessionId);
                return null;
            case "update":
                return Update(message);
            case "bye":
                registry.Remove(message.SessionId);
                owned.Remove(message.SessionId);
                onRemoved?.Invoke(message.SessionId);
                return null;
            default:
                return PipeMessage.Error($"Unknown message type '{message.Type}'.");
        }
    }

    /// <summary>The pipe closed: its sessions are gone.</summary>
    public void Close()
    {
        foreach (var id in owned)
        {
            registry.Remove(id);
            onRemoved?.Invoke(id);
        }
        owned.Clear();
    }

    private PipeMessage Register(PipeMessage m)
    {
        if (string.IsNullOrWhiteSpace(m.SessionId))
            return PipeMessage.Error("register needs a sessionId.");
        if (m.Pid is not > 0)
            return PipeMessage.Error("register needs a pid.");

        // A v1 add-in sends no `enabled`: it registers only once its listener runs.
        var enabled = m.Enabled ?? true;
        int? port = null;
        string? baseUrl = null;
        string? token = null;
        if (enabled)
        {
            var endpoint = Endpoint(m.Port, m.BaseUrl, "register");
            if (endpoint.Error is not null)
                return endpoint.Error;
            (port, baseUrl, token) = (m.Port, endpoint.BaseUrl, m.Token);
        }

        var session = registry.Register(new Session(
            m.SessionId, m.LaunchId, m.Pid.Value, port, baseUrl, token, m.Project, m.Mdb, m.Module, m.User,
            m.E3dVersion, m.Graphical ?? false, m.Writable ?? false, m.AddinVersion, default, default, enabled));
        owned.Add(m.SessionId);
        onRegistered?.Invoke(session);
        return PipeMessage.Ack(m.SessionId);
    }

    /// <summary>
    /// Null fields mean "unchanged". <c>enabled:false</c> clears port, baseUrl and token; <c>enabled:true</c> needs a
    /// port, given now or kept from before.
    /// </summary>
    private PipeMessage? Update(PipeMessage m)
    {
        var id = m.SessionId!;
        PipeMessage? error = null;
        registry.Touch(id, s =>
        {
            s = s with
            {
                Project = m.Project ?? s.Project,
                Module = m.Module ?? s.Module,
                Mdb = m.Mdb ?? s.Mdb,
                User = m.User ?? s.User,
                E3dVersion = m.E3dVersion ?? s.E3dVersion,
                Writable = m.Writable ?? s.Writable,
            };
            if (m.Enabled == false)
                return s with { Enabled = false, Port = null, BaseUrl = null, Token = null };

            var enabled = m.Enabled ?? s.Enabled;
            if (!enabled)
                return s; // still off: a port without enabled:true is ignored
            var port = m.Port ?? s.Port;
            var givenUrl = m.BaseUrl ?? (m.Port is null ? s.BaseUrl : null);
            var endpoint = Endpoint(port, givenUrl, "update");
            if (endpoint.Error is not null)
            {
                error = endpoint.Error;
                return s;
            }
            return s with { Enabled = true, Port = port, BaseUrl = endpoint.BaseUrl, Token = m.Token ?? s.Token };
        });
        return error;
    }

    private static (string? BaseUrl, PipeMessage? Error) Endpoint(int? port, string? baseUrl, string what)
    {
        if (port is not (> 0 and <= 65535))
            return (null, PipeMessage.Error($"{what} with Nexus on needs a port between 1 and 65535."));
        var url = string.IsNullOrWhiteSpace(baseUrl) ? $"http://localhost:{port}" : baseUrl.TrimEnd('/');
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttp || !uri.IsLoopback)
            return (null, PipeMessage.Error($"baseUrl must be an http URL on this machine (loopback); got '{baseUrl}'."));
        return (url, null);
    }
}
