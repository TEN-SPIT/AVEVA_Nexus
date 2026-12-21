using Nexus.Manager.Registry;

namespace Nexus.Manager.Control;

/// <summary>Request on the control pipe. Only <c>list</c> exists in phase 1.</summary>
public sealed record ControlRequest(string? Op);

public sealed record ControlResponse(IReadOnlyList<Session>? Sessions = null, string? Error = null);
