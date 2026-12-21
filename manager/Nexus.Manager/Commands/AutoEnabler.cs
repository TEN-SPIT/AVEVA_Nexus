using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Nexus.Manager.Config;
using Nexus.Manager.Registry;

namespace Nexus.Manager.Commands;

/// <summary>
/// Sends <c>enable</c> to a session that registers with Nexus off when its project has <c>autoEnable</c> in the
/// config file. Once per session id in this Manager: a re-register after a pipe reconnect does not turn back on a
/// session the person turned off.
/// </summary>
public sealed class AutoEnabler(ConfigStore store, ILogger<AutoEnabler>? logger = null)
{
    private readonly ILogger logger = logger ?? NullLogger<AutoEnabler>.Instance;
    private readonly HashSet<string> done = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock gate = new();

    public bool ShouldEnable(Session session)
    {
        if (session.Enabled || string.IsNullOrWhiteSpace(session.Project))
            return false;
        bool auto;
        try
        {
            auto = store.Load().Projects.Values.Any(p =>
                p.AutoEnable && p.Project.Equals(session.Project.Trim(), StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            logger.LogWarning("Cannot read {Config} for autoEnable: {Error}", store.Path, e.Message);
            return false;
        }
        if (!auto)
            return false;
        lock (gate)
            return done.Add(session.SessionId);
    }

    /// <summary>Starts the enable in the background (the result arrives on the reader that called this).</summary>
    public void Run(Session session, AddInConnections connections)
    {
        if (!ShouldEnable(session))
            return;
        logger.LogInformation("Turning Nexus on in {Session} ({Label}): project has autoEnable", session.SessionId, session.Label);
        _ = Task.Run(async () =>
        {
            var result = await connections.SendAsync(session.SessionId, CommandNames.Enable, null, CancellationToken.None);
            if (!result.Ok)
                logger.LogWarning("autoEnable of {Session} failed: {Message}", session.SessionId, result.Message);
        });
    }
}
