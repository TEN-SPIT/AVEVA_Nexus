using System.Text.Json;

namespace Nexus.Manager.Registry;

/// <summary>
/// The protocol logic of one add-in pipe connection, without I/O: takes a line, returns the reply (or null).
/// A connection may only refer to the sessions it registered itself.
/// </summary>
/// <param name="send">Sends a request of the Manager to the add-in over this connection; null when it cannot.</param>
public sealed class RegistrationHandler(SessionRegistry registry, Func<PipeMessage, CancellationToken, Task>? send = null)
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
        if (string.IsNullOrEmpty(message.SessionId) || !owned.Contains(message.SessionId))
            return PipeMessage.Error($"Unknown sessionId '{message.SessionId}' on this connection; send register first.");

        switch (message.Type)
        {
            case "heartbeat":
                registry.Touch(message.SessionId);
                return null;
            case "update":
                var enabled = message.Enabled;
                var (port, url, problem) = enabled == true ? Address(message) : (0, "", null);
                if (problem is not null)
                    return PipeMessage.Error(problem);
                registry.Touch(message.SessionId, s =>
                {
                    s = s with
                    {
                        Module = message.Module ?? s.Module,
                        Mdb = message.Mdb ?? s.Mdb,
                        Writable = message.Writable ?? s.Writable,
                        LastError = message.Failure ?? s.LastError,
                    };
                    // An add-in older than enable/disable does not say whether it is on: nothing changes.
                    return enabled is null ? s : s with { Enabled = enabled.Value, Port = port, BaseUrl = url };
                });
                return null;
            case "bye":
                registry.Remove(message.SessionId);
                owned.Remove(message.SessionId);
                return null;
            default:
                return PipeMessage.Error($"Unknown message type '{message.Type}'.");
        }
    }

    /// <summary>The pipe closed: its sessions are gone.</summary>
    public void Close()
    {
        foreach (var id in owned)
            registry.Remove(id);
        owned.Clear();
    }

    private PipeMessage Register(PipeMessage m)
    {
        if (string.IsNullOrWhiteSpace(m.SessionId))
            return PipeMessage.Error("register needs a sessionId.");
        if (m.Pid is not > 0)
            return PipeMessage.Error("register needs a pid.");
        var enabled = m.Enabled ?? true;
        var (port, baseUrl, problem) = enabled ? Address(m) : (0, "", null);
        if (problem is not null)
            return PipeMessage.Error(problem);

        registry.Register(new Session(
            m.SessionId, m.LaunchId, m.Pid.Value, port, baseUrl, m.Token, m.Project, m.Mdb, m.Module, m.User,
            m.E3dVersion, m.Graphical ?? false, m.Writable ?? false, m.AddinVersion, default, default, enabled), send);
        owned.Add(m.SessionId);
        return PipeMessage.Ack(m.SessionId);
    }

    private static (int Port, string BaseUrl, string? Problem) Address(PipeMessage m)
    {
        if (m.Port is not (> 0 and <= 65535))
            return (0, "", $"{m.Type} needs a port between 1 and 65535.");
        var baseUrl = string.IsNullOrWhiteSpace(m.BaseUrl) ? $"http://localhost:{m.Port}" : m.BaseUrl.TrimEnd('/');
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttp || !uri.IsLoopback)
            return (0, "", $"baseUrl must be an http URL on this machine (loopback); got '{m.BaseUrl}'.");
        return (m.Port.Value, baseUrl, null);
    }
}
