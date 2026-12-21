using Nexus.Manager.Registry;

namespace Nexus.Manager.Control;

/// <summary>Request on the control pipe: <c>list</c>, or <c>enable</c> / <c>disable</c> with a full session id.</summary>
public sealed record ControlRequest(string? Op, string? SessionId = null);

public sealed record ControlResponse(IReadOnlyList<Session>? Sessions = null, string? Error = null);
