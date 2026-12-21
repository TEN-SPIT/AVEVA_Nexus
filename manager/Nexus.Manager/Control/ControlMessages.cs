using Nexus.Manager.Commands;
using Nexus.Manager.Launch;
using Nexus.Manager.Registry;

namespace Nexus.Manager.Control;

/// <summary>
/// Request on the control pipe: <c>{"op":"list"}</c>, <c>{"op":"command","sessionId":..,"command":..,"writable":..}</c>,
/// <c>{"op":"uiLink"}</c>, <c>{"op":"start","project":..,"mdb":..,"module":..,"graphical":..}</c> or
/// <c>{"op":"stop","session":..}</c>. A start never carries a login: the owner reads it from its credential store.
/// </summary>
public sealed record ControlRequest(string? Op, string? SessionId = null, string? Command = null, bool? Writable = null)
{
    public string? Project { get; init; }
    public string? Mdb { get; init; }
    public string? Module { get; init; }
    public bool? Graphical { get; init; }
    public string? Session { get; init; }
}

/// <summary>
/// Answer on the control pipe: <c>sessions</c> for list, <c>result</c> for command, <c>url</c> for uiLink,
/// <c>launch</c> for start (after any number of <c>{"progress":..}</c> lines), <c>stop</c> for stop.
/// </summary>
public sealed record ControlResponse(
    IReadOnlyList<Session>? Sessions = null, string? Error = null, CommandResult? Result = null, string? Url = null)
{
    public LaunchOutcome? Launch { get; init; }
    public LaunchProgress? Progress { get; init; }
    public StopOutcome? Stop { get; init; }
}
