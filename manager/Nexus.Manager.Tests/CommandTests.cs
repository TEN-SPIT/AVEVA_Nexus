using Microsoft.Extensions.Logging.Abstractions;
using Nexus.Manager.Commands;
using Nexus.Manager.Control;
using Nexus.Manager.Pipes;
using Nexus.Manager.Registry;
using Nexus.Manager.Sessions;

namespace Nexus.Manager.Tests;

/// <summary>Protocol v2 commands over real pipes: owner Manager, a client Manager and a fake add-in.</summary>
public sealed class CommandTests : IAsyncLifetime
{
    private readonly PipeNames names = new("nexus-test-" + Guid.NewGuid().ToString("N")[..12]);
    private readonly AddInConnections ownerConnections = new(TimeSpan.FromSeconds(1));
    private SessionRegistry ownerRegistry = null!;
    private ManagerHost owner = null!;
    private ManagerHost client = null!;
    private SessionCommands ownerCommands = null!;
    private SessionCommands clientCommands = null!;

    public async Task InitializeAsync()
    {
        ownerRegistry = new SessionRegistry(TimeProvider.System, new SystemProcessProbe());
        owner = new ManagerHost(names, ownerRegistry, new ControlClient(names), TimeProvider.System,
            NullLogger<ManagerHost>.Instance, ownerConnections);
        await owner.StartAsync(CancellationToken.None);
        Assert.True(await owner.FirstClaim);
        var clientConnections = new AddInConnections();
        client = new ManagerHost(names, new SessionRegistry(TimeProvider.System, new SystemProcessProbe()),
            new ControlClient(names), TimeProvider.System, NullLogger<ManagerHost>.Instance, clientConnections);
        await client.StartAsync(CancellationToken.None);
        Assert.False(await client.FirstClaim);
        ownerCommands = new SessionCommands(owner, ownerConnections, new ControlClient(names));
        clientCommands = new SessionCommands(client, clientConnections, new ControlClient(names));
    }

    public async Task DisposeAsync()
    {
        await client.StopAsync(CancellationToken.None);
        await owner.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Enable_round_trip_sends_a_command_and_the_update_turns_the_session_on()
    {
        await using var addIn = await FakePipeAddIn.ConnectAsync(names.Registry, "s-enable", enabled: false);
        addIn.AnswerPort = 5321;
        Assert.False(Assert.Single(ownerRegistry.Live()).Enabled);

        var result = await ownerCommands.EnableAsync("s-enable");

        Assert.True(result.Ok);
        var sent = Assert.Single(addIn.Commands);
        Assert.Equal("enable", (string?)sent["command"]);
        Assert.False(string.IsNullOrEmpty((string?)sent["id"]));
        Assert.Null(sent["writable"]);
        await WaitUntil(() => ownerRegistry.Live().SingleOrDefault() is { Enabled: true, Port: 5321 });
    }

    [Fact]
    public async Task Set_writable_carries_the_flag_and_a_refusal_comes_back_as_not_ok()
    {
        await using var addIn = await FakePipeAddIn.ConnectAsync(names.Registry, "s-write", enabled: true);
        addIn.Answer = m => (bool?)m["writable"] == true ? (false, "A violation is not acknowledged.", null) : (true, null, null);

        var refused = await ownerCommands.SetWritableAsync("s-write", true);
        var accepted = await ownerCommands.SetWritableAsync("s-write", false);

        Assert.Equal((false, "A violation is not acknowledged."), (refused.Ok, refused.Message));
        Assert.True(accepted.Ok);
        Assert.Equal([true, false], addIn.Commands.Select(c => (bool?)c["writable"]));
        Assert.All(addIn.Commands, c => Assert.Equal("setWritable", (string?)c["command"]));
    }

    [Fact]
    public async Task Panel_link_returns_the_url()
    {
        await using var addIn = await FakePipeAddIn.ConnectAsync(names.Registry, "s-link", enabled: true);
        addIn.Answer = _ => (true, null, "http://localhost:5998/panel?nonce=abc");

        var result = await ownerCommands.PanelLinkAsync("s-link");

        Assert.Equal("http://localhost:5998/panel?nonce=abc", result.Url);
    }

    [Fact]
    public async Task A_command_without_answer_times_out_as_not_ok()
    {
        await using var addIn = await FakePipeAddIn.ConnectAsync(names.Registry, "s-mute", enabled: true);
        addIn.Answer = _ => null;

        var result = await ownerCommands.DisableAsync("s-mute");

        Assert.False(result.Ok);
        Assert.Contains("did not answer", result.Message);
    }

    [Fact]
    public async Task A_pending_command_fails_at_once_when_the_pipe_closes()
    {
        var addIn = await FakePipeAddIn.ConnectAsync(names.Registry, "s-gone", enabled: true);
        addIn.Answer = _ => null;
        var patient = new AddInConnections(TimeSpan.FromSeconds(30));
        // The fake is attached to the owner's connections (1 s timeout); the pipe closes well before that.
        var pending = ownerConnections.SendAsync("s-gone", "disable", null, CancellationToken.None);
        await addIn.WaitForCommandAsync();

        await addIn.DisposeAsync();

        var result = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(result.Ok);
        Assert.Contains("closed", result.Message);
        Assert.Contains("No E3D session", (await patient.SendAsync("s-gone", "enable", null, CancellationToken.None)).Message);
    }

    [Fact]
    public async Task Unknown_session_and_unknown_command_are_refused_without_sending()
    {
        await using var addIn = await FakePipeAddIn.ConnectAsync(names.Registry, "s-x", enabled: true);

        Assert.Contains("No E3D session", (await ownerCommands.EnableAsync("nobody")).Message);
        Assert.Contains("Unknown command", (await ownerCommands.SendAsync("s-x", "format-disk", null)).Message);
        Assert.Contains("writable", (await ownerCommands.SendAsync("s-x", "setWritable", null)).Message);
        Assert.Empty(addIn.Commands);
    }

    [Fact]
    public async Task A_client_process_routes_commands_through_the_control_pipe_to_the_owner()
    {
        await using var addIn = await FakePipeAddIn.ConnectAsync(names.Registry, "s-ctl", enabled: false);
        Assert.False(client.IsOwner);

        var enabled = await clientCommands.EnableAsync("s-ctl");
        var writable = await clientCommands.SetWritableAsync("s-ctl", true);

        Assert.True(enabled.Ok);
        Assert.True(writable.Ok);
        Assert.Equal(["enable", "setWritable"], addIn.Commands.Select(c => (string?)c["command"]));
        await WaitUntil(() => ownerRegistry.Live().SingleOrDefault() is { Enabled: true, Writable: true });
        var listed = Assert.Single(await client.ListAsync(CancellationToken.None));
        Assert.True(listed.Enabled);
    }

    [Fact]
    public async Task Control_pipe_lists_sessions_that_are_off()
    {
        await using var addIn = await FakePipeAddIn.ConnectAsync(names.Registry, "s-off", enabled: false);

        var listed = Assert.Single(await client.ListAsync(CancellationToken.None));

        Assert.Equal(("s-off", false, (int?)null), (listed.SessionId, listed.Enabled, listed.Port));
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++)
            await Task.Delay(50);
        Assert.True(condition());
    }
}
