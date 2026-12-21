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
            await connection.WriteAsync(Answer(line), ct);
    }

    private ControlResponse Answer(string line)
    {
        try
        {
            return JsonSerializer.Deserialize<ControlRequest>(line, Json.Options)?.Op switch
            {
                "list" => new ControlResponse(registry.Live()),
                var op => new ControlResponse(Error: $"Unknown op '{op}'."),
            };
        }
        catch (JsonException e)
        {
            return new ControlResponse(Error: $"Invalid JSON: {e.Message}");
        }
    }
}
