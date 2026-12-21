using Nexus.Manager.Commands;
using Nexus.Manager.Pipes;

namespace Nexus.Manager.Registry;

/// <summary>
/// Serves one add-in connection of the registration pipe until it closes. Its sessions are attached to
/// <see cref="AddInConnections"/> so the Manager can send them commands over the same pipe.
/// </summary>
public sealed class RegistrationServer(
    SessionRegistry registry, AddInConnections? connections = null, AutoEnabler? autoEnabler = null)
{
    private readonly AddInConnections connections = connections ?? new AddInConnections();

    public async Task ServeAsync(Stream stream, CancellationToken ct)
    {
        var connection = new LineConnection(stream);
        var commands = new AddInConnection(connection);
        var registered = new List<Session>();
        var handler = new RegistrationHandler(
            registry,
            onRegistered: s =>
            {
                connections.Attach(s.SessionId, commands);
                registered.Add(s);
            },
            onRemoved: id => connections.Detach(id, commands),
            onResult: commands.Complete);
        try
        {
            while (await connection.ReadLineAsync(ct) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;
                // Queued, not awaited: this reader never waits for the add-in to read (protocol.md, deadlock).
                if (handler.Handle(line) is { } reply)
                    connection.Post(reply);
                foreach (var session in registered)
                    AfterRegister(session);
                registered.Clear();
            }
        }
        finally
        {
            handler.Close();
            commands.Close();
            await connection.CompleteAsync(FlushOnClose);
        }
    }

    private static readonly TimeSpan FlushOnClose = TimeSpan.FromSeconds(1);

    /// <summary>Runs after the ack was queued (it is written first). Must not wait for a command: the result comes on this reader.</summary>
    private void AfterRegister(Session session) => autoEnabler?.Run(session, connections);
}
