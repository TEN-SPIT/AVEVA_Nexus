using Nexus.Manager.Commands;
using Nexus.Manager.Registry;

namespace Nexus.Manager.Control;

/// <summary>
/// Request on the control pipe: <c>{"op":"list"}</c>, <c>{"op":"command","sessionId":..,"command":..,"writable":..}</c>
/// or <c>{"op":"uiLink"}</c>.
/// </summary>
public sealed record ControlRequest(string? Op, string? SessionId = null, string? Command = null, bool? Writable = null);

/// <summary>Answer on the control pipe: <c>sessions</c> for list, <c>result</c> for command, <c>url</c> for uiLink.</summary>
public sealed record ControlResponse(
    IReadOnlyList<Session>? Sessions = null, string? Error = null, CommandResult? Result = null, string? Url = null);
