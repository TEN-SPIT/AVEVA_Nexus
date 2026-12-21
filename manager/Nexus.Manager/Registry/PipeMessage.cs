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
    public bool? Enabled { get; init; }
    [System.Text.Json.Serialization.JsonPropertyName("error")]
    public string? Failure { get; init; }

    public static PipeMessage Ack(string sessionId) => new() { Type = "ack", SessionId = sessionId };

    /// <summary>Asks the add-in to start or stop its HTTP listener.</summary>
    public static PipeMessage Switch(string sessionId, bool on) =>
        new() { Type = on ? "enable" : "disable", SessionId = sessionId };

    /// <summary>Asks the add-in for read-only (false) or edit (true). Only a person asks: no MCP tool sends it.</summary>
    public static PipeMessage Access(string sessionId, bool writable) =>
        new() { Type = "access", SessionId = sessionId, Writable = writable };

    public static PipeMessage Error(string message) => new() { Type = "error", Message = message };
}
