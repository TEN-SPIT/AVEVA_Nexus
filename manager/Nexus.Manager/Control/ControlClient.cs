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
    public Task<IReadOnlyList<Session>?> ListAsync(CancellationToken ct = default) =>
        AskAsync(new ControlRequest("list"), ct);

    /// <summary>Switches Nexus on or off in that session; null when no Manager answers. Throws with the reason if it failed.</summary>
    public async Task<Session?> SwitchAsync(string sessionId, bool on, CancellationToken ct = default) =>
        (await AskAsync(new ControlRequest(on ? "enable" : "disable", sessionId), ct))?.SingleOrDefault();

    /// <summary>Edit (true) or read-only (false) in that session; null when no Manager answers. Throws with the reason.</summary>
    public async Task<Session?> SetAccessAsync(string sessionId, bool writable, CancellationToken ct = default) =>
        (await AskAsync(new ControlRequest(writable ? "edit" : "readonly", sessionId), ct))?.SingleOrDefault();

    private async Task<IReadOnlyList<Session>?> AskAsync(ControlRequest request, CancellationToken ct)
    {
        await using var pipe = new NamedPipeClientStream(".", names.Control, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await pipe.ConnectAsync(ConnectTimeout, ct);
            var connection = new LineConnection(pipe);
            await connection.WriteAsync(request, ct);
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
