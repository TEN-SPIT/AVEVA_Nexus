using System.IO.Pipes;
using System.Text.Json;
using Nexus.Manager.Pipes;
using Nexus.Manager.Registry;

namespace Nexus.Manager.Control;

/// <summary>Asks the owner Manager, over its control pipe, for the live sessions.</summary>
public sealed class ControlClient(PipeNames names)
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(2);

    /// <summary>The owner's live sessions, or null when no Manager answers on the control pipe.</summary>
    public async Task<IReadOnlyList<Session>?> ListAsync(CancellationToken ct = default)
    {
        await using var pipe = new NamedPipeClientStream(".", names.Control, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await pipe.ConnectAsync(ConnectTimeout, ct);
            var connection = new LineConnection(pipe);
            await connection.WriteAsync(new ControlRequest("list"), ct);
            var line = await connection.ReadLineAsync(ct);
            if (line is null)
                return null;
            var response = JsonSerializer.Deserialize<ControlResponse>(line, Json.Options);
            if (response?.Error is { } error)
                throw new InvalidOperationException($"Nexus Manager: {error}");
            return response?.Sessions ?? [];
        }
        catch (Exception e) when (e is TimeoutException or IOException or JsonException)
        {
            return null;
        }
    }
}
