using Nexus.Manager.Pipes;

namespace Nexus.Manager.Registry;

/// <summary>Serves one add-in connection of the registration pipe until it closes.</summary>
public sealed class RegistrationServer(SessionRegistry registry)
{
    public async Task ServeAsync(Stream stream, CancellationToken ct)
    {
        var connection = new LineConnection(stream);
        var handler = new RegistrationHandler(registry, connection.WriteAsync);
        try
        {
            while (await connection.ReadLineAsync(ct) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;
                if (handler.Handle(line) is { } reply)
                    await connection.WriteAsync(reply, ct);
            }
        }
        finally
        {
            handler.Close();
        }
    }
}
