namespace Nexus.Manager.Registry;

/// <summary>
/// One line of the registration pipe (docs/manager/protocol.md). A single shape for every message type:
/// each type uses only some of the fields.
/// </summary>
public sealed record PipeMessage
{
    public string? Type { get; init; }
    public string? SessionId { get; init; }
    public string? LaunchId { get; init; }
    public int? Pid { get; init; }
    public int? Port { get; init; }
    public string? BaseUrl { get; init; }
    public string? Token { get; init; }
    public string? Project { get; init; }
    public string? Mdb { get; init; }
    public string? Module { get; init; }
    public string? User { get; init; }
    public string? E3dVersion { get; init; }
    public bool? Graphical { get; init; }
    public bool? Writable { get; init; }
    public string? AddinVersion { get; init; }
    public string? Message { get; init; }

    /// <summary>v2, register / update: whether the add-in's HTTP listener runs. Absent from v1 add-ins.</summary>
    public bool? Enabled { get; init; }

    /// <summary>v2, command / result: correlation id.</summary>
    public string? Id { get; init; }

    /// <summary>v2, command: enable, disable, setWritable or panelLink.</summary>
    public string? Command { get; init; }

    /// <summary>v2, result.</summary>
    public bool? Ok { get; init; }

    /// <summary>v2, result of panelLink.</summary>
    public string? Url { get; init; }

    public static PipeMessage Ack(string sessionId) => new() { Type = "ack", SessionId = sessionId };

    public static PipeMessage Error(string message) => new() { Type = "error", Message = message };
}
