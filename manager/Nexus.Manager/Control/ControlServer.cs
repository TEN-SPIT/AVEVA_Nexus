using System.Text.Json;
using Nexus.Manager.Commands;
using Nexus.Manager.Pipes;
using Nexus.Manager.Registry;

namespace Nexus.Manager.Control;

/// <summary>
/// Serves the control pipe of the owner Manager: other Manager processes and the CLI ask it for the live sessions,
/// hand it commands for a session (only the owner holds the add-in pipes) and ask it for a Manager window link.
/// Same transport as the registration pipe (current user only, JSON lines).
/// </summary>
public sealed class ControlServer(SessionRegistry registry, AddInConnections? connections = null, Func<string>? uiLink = null)
{
    public async Task ServeAsync(Stream stream, CancellationToken ct)
    {
        var connection = new LineConnection(stream);
        while (await connection.ReadLineAsync(ct) is { } line)
            await connection.WriteAsync(await AnswerAsync(line, ct), ct);
    }

    private async Task<ControlResponse> AnswerAsync(string line, CancellationToken ct)
    {
        ControlRequest? request;
        try
        {
            request = JsonSerializer.Deserialize<ControlRequest>(line, Json.Options);
        }
        catch (JsonException e)
        {
            return new ControlResponse(Error: $"Invalid JSON: {e.Message}");
        }
        switch (request?.Op)
        {
            case "list":
                return new ControlResponse(registry.Live());
            case "command" when connections is null:
                return new ControlResponse(Error: "This Manager does not accept commands.");
            case "command" when string.IsNullOrWhiteSpace(request.SessionId):
                return new ControlResponse(Error: "command needs a sessionId.");
            case "command":
                return new ControlResponse(Result: await connections.SendAsync(
                    request.SessionId, request.Command ?? "", request.Writable, ct));
            case "uiLink":
                try
                {
                    return uiLink is null
                        ? new ControlResponse(Error: "The Manager window is not running in this Manager.")
                        : new ControlResponse(Url: uiLink());
                }
                catch (InvalidOperationException e)
                {
                    return new ControlResponse(Error: e.Message);
                }
            default:
                return new ControlResponse(Error: $"Unknown op '{request?.Op}'.");
        }
    }
}
