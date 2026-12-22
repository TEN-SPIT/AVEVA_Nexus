using System.IO.Pipes;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Nexus.Manager.AddIn;
using Nexus.Manager.Control;
using Nexus.Manager.Mcp;
using Nexus.Manager.Pipes;
using Nexus.Manager.Registry;
using Nexus.Manager.Sessions;

namespace Nexus.Manager.Tests;

/// <summary>Real pipes: a fake add-in registers with an owner Manager; a second Manager process reads it over the control pipe.</summary>
public sealed class EndToEndTests : IAsyncLifetime
{
    private readonly PipeNames names = new("nexus-test-" + Guid.NewGuid().ToString("N")[..12]);
    private readonly FakeAddIn addIn = new();
    private readonly NexusClient client = new();
    private ManagerHost owner = null!;
    private ManagerHost second = null!;

    private ManagerHost NewHost() =>
        new(names, new SessionRegistry(TimeProvider.System, new SystemProcessProbe()), new ControlClient(names),
            TimeProvider.System, NullLogger<ManagerHost>.Instance);

    public async Task InitializeAsync()
    {
        owner = NewHost();
        await owner.StartAsync(CancellationToken.None);
        Assert.True(await owner.FirstClaim);
        second = NewHost();
        await second.StartAsync(CancellationToken.None);
        Assert.False(await second.FirstClaim);
    }

    public async Task DisposeAsync()
    {
        await second.StopAsync(CancellationToken.None);
        await owner.StopAsync(CancellationToken.None);
        client.Dispose();
        await addIn.DisposeAsync();
    }

    [Fact]
    public async Task Registered_add_in_is_listed_and_reachable_from_both_managers()
    {
        await using var pipe = new NamedPipeClientStream(".", names.Registry, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(5000);
        var connection = new LineConnection(pipe);
        await connection.WriteAsync(new
        {
            type = "register", sessionId = "e2e-session", pid = Environment.ProcessId, port = addIn.Port,
            baseUrl = $"http://localhost:{addIn.Port}", token = "tok", project = "DEMO", module = "DESIGN",
            graphical = false, writable = false,
        }, CancellationToken.None);
        Assert.Equal("""{"type":"ack","sessionId":"e2e-session"}""", await connection.ReadLineAsync(CancellationToken.None));

        addIn.Ok("/api/Element/Query", """{"Total":1,"Offset":0,"Columns":["NAME"],"Rows":[{"NAME":"/SITE"}]}""");
        foreach (var host in new[] { owner, second })
        {
            var selector = new SessionSelector(host);
            var listed = await new SessionTools(host, selector, new NexusOperations(client, TimeProvider.System), TimeProvider.System)
                .ListSessions(CancellationToken.None);
            Assert.Equal("e2e-session", (string?)listed.Single()?["id"]);

            var tools = new ElementTools(selector, new NexusOperations(client, TimeProvider.System));
            var table = await tools.QueryElements("SITE", attributes: ["NAME"], ct: CancellationToken.None);
            Assert.Equal("/SITE", (string?)table?["rows"]?[0]?[0]);
            Assert.Equal("tok", addIn.Requests.Last().Token);
        }

        await connection.WriteAsync(new { type = "bye", sessionId = "e2e-session" }, CancellationToken.None);
        await WaitUntil(async () => (await second.ListAsync(CancellationToken.None)).Count == 0);
    }

    [Fact]
    public async Task Nexus_is_switched_off_over_the_control_pipe()
    {
        await using var pipe = new NamedPipeClientStream(".", names.Registry, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(5000);
        var connection = new LineConnection(pipe);
        await connection.WriteAsync(new { type = "register", sessionId = "sw", pid = Environment.ProcessId, port = addIn.Port, graphical = true },
            CancellationToken.None);
        await connection.ReadLineAsync(CancellationToken.None);

        var switching = new ControlClient(names).SwitchAsync("sw", false);
        Assert.Equal("""{"type":"disable","sessionId":"sw"}""", await connection.ReadLineAsync(CancellationToken.None));
        await connection.WriteAsync(new { type = "update", sessionId = "sw", enabled = false, port = 0 }, CancellationToken.None);

        Assert.False((await switching)!.Enabled);
        Assert.False(Assert.Single(await second.ListAsync(CancellationToken.None)).Enabled);
        Assert.Contains("No session", (await Assert.ThrowsAsync<InvalidOperationException>(
            () => new ControlClient(names).SwitchAsync("nobody", true))).Message);
    }

    [Fact]
    public async Task Closing_the_pipe_drops_the_session()
    {
        var pipe = new NamedPipeClientStream(".", names.Registry, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(5000);
        var connection = new LineConnection(pipe);
        await connection.WriteAsync(new { type = "register", sessionId = "gone", pid = Environment.ProcessId, port = addIn.Port },
            CancellationToken.None);
        await connection.ReadLineAsync(CancellationToken.None);
        Assert.Single(await owner.ListAsync(CancellationToken.None));

        await pipe.DisposeAsync();

        await WaitUntil(async () => (await owner.ListAsync(CancellationToken.None)).Count == 0);
    }

    [Fact]
    public async Task Invalid_line_gets_an_error_reply()
    {
        await using var pipe = new NamedPipeClientStream(".", names.Registry, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(5000);
        var connection = new LineConnection(pipe);
        await connection.WriteAsync("not an object", CancellationToken.None);

        var reply = JsonNode.Parse((await connection.ReadLineAsync(CancellationToken.None))!);

        Assert.Equal("error", (string?)reply?["type"]);
    }

    private static async Task WaitUntil(Func<Task<bool>> condition)
    {
        for (var i = 0; i < 50 && !await condition(); i++)
            await Task.Delay(100);
        Assert.True(await condition());
    }
}
