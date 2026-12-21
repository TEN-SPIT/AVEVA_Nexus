using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text.Json.Nodes;
using Nexus.Manager.Pipes;

namespace Nexus.Manager.Tests;

/// <summary>
/// A stand-in for the add-in's side of the registration pipe (protocol v2): registers, then answers every
/// <c>command</c> with <see cref="Answer"/> and records it. Answering enable/disable/setWritable also sends the
/// matching <c>update</c>, as the add-in does.
/// </summary>
public sealed class FakePipeAddIn : IAsyncDisposable
{
    private readonly NamedPipeClientStream pipe;
    private readonly LineConnection connection;
    private readonly CancellationTokenSource stop = new();
    private Task loop = Task.CompletedTask;

    private FakePipeAddIn(NamedPipeClientStream pipe, string sessionId)
    {
        this.pipe = pipe;
        connection = new LineConnection(pipe);
        SessionId = sessionId;
    }

    public string SessionId { get; }

    public int AnswerPort { get; set; } = 5999;

    public ConcurrentQueue<JsonObject> Commands { get; } = new();

    /// <summary>How to answer a command: (ok, message, url); null means never answer.</summary>
    public Func<JsonObject, (bool Ok, string? Message, string? Url)?> Answer { get; set; } = _ => (true, null, null);

    public static async Task<FakePipeAddIn> ConnectAsync(string pipeName, string sessionId, bool enabled,
        string project = "DEMO", int? port = null)
    {
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(5000);
        var addIn = new FakePipeAddIn(pipe, sessionId);
        await addIn.connection.WriteAsync(new
        {
            type = "register", sessionId, pid = Environment.ProcessId, enabled,
            port = enabled ? port ?? 5998 : (int?)null, project, mdb = "/" + project, module = "DESIGN",
            user = "SYSTEM", graphical = true, writable = false,
        }, CancellationToken.None);
        var ack = JsonNode.Parse((await addIn.connection.ReadLineAsync(CancellationToken.None))!);
        Assert.Equal("ack", (string?)ack?["type"]);
        addIn.loop = Task.Run(addIn.ReadAsync);
        return addIn;
    }

    private async Task ReadAsync()
    {
        try
        {
            while (await connection.ReadLineAsync(stop.Token) is { } line)
            {
                if (JsonNode.Parse(line) is not JsonObject message || (string?)message["type"] != "command")
                    continue;
                Commands.Enqueue(message);
                if (Answer(message) is not { } answer)
                    continue;
                var id = (string?)message["id"];
                await connection.WriteAsync(new { type = "result", id, ok = answer.Ok, message = answer.Message, url = answer.Url },
                    stop.Token);
                if (!answer.Ok)
                    continue;
                object? update = (string?)message["command"] switch
                {
                    "enable" => new { type = "update", sessionId = SessionId, enabled = true, port = AnswerPort },
                    "disable" => new { type = "update", sessionId = SessionId, enabled = false },
                    "setWritable" => new { type = "update", sessionId = SessionId, writable = (bool?)message["writable"] },
                    _ => null,
                };
                if (update is not null)
                    await connection.WriteAsync(update, stop.Token);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
    }

    public async Task WaitForCommandAsync(int count = 1)
    {
        for (var i = 0; i < 100 && Commands.Count < count; i++)
            await Task.Delay(50);
        Assert.True(Commands.Count >= count, $"expected {count} command(s), got {Commands.Count}");
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        await pipe.DisposeAsync();
        try
        {
            await loop;
        }
        catch (Exception)
        {
        }
    }
}
