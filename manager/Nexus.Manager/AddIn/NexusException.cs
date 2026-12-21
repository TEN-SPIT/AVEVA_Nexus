using ModelContextProtocol;

namespace Nexus.Manager.AddIn;

/// <summary>
/// A readable failure talking to a Nexus add-in. An McpException, so the model sees the message.
/// <see cref="RouteMissing"/>: Nexus answered 404 because the route itself does not exist (an older add-in).
/// </summary>
public sealed class NexusException(string message, int? status = null, bool routeMissing = false) : McpException(message)
{
    public int? Status { get; } = status;

    public bool RouteMissing { get; } = routeMissing;
}
