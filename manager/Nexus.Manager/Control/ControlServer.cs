using System.Text.Json;
using Nexus.Manager.Pipes;
using Nexus.Manager.Registry;

namespace Nexus.Manager.Control;

/// <summary>
/// Serves the control pipe of the owner Manager: other Manager processes and <c>nexus sessions</c> ask it for
/// the live sessions. Same transport as the registration pipe (current user only, JSON lines).
/// </summary>
public sealed class ControlServer(SessionRegistry registry)
{
    public async Task ServeAsync(Stream stream, CancellationToken ct)
    {
        var connection = new LineConnection(stream);
        while (await connection.ReadLineAsync(ct) is { } line)
            await connection.WriteAsync(await AnswerAsync(line, ct), ct);
    }

    /// <summary>Longer than the add-in's own wait for E3D's interface thread (30 s).</summary>
    public static readonly TimeSpan SwitchTimeout = TimeSpan.FromSeconds(35);

    private async Task<ControlResponse> AnswerAsync(string line, CancellationToken ct)
    {
        try
        {
            var request = JsonSerializer.Deserialize<ControlRequest>(line, Json.Options);
            return request?.Op switch
            {
                "list" => new ControlResponse(registry.Live()),
                "enable" or "disable" => new ControlResponse(
                    [await registry.SwitchAsync(request.SessionId ?? "", request.Op == "enable", SwitchTimeout, ct)]),
                "edit" or "readonly" => new ControlResponse(
                    [await registry.SetAccessAsync(request.SessionId ?? "", request.Op == "edit", SwitchTimeout, ct)]),
                var op => new ControlResponse(Error: $"Unknown op '{op}'."),
            };
        }
        catch (Exception e) when (e is InvalidOperationException or IOException)
        {
            return new ControlResponse(Error: e.Message);
        }
        catch (JsonException e)
        {
            return new ControlResponse(Error: $"Invalid JSON: {e.Message}");
        }
    }
}
