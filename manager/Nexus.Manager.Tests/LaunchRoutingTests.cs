using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Nexus.Manager.Commands;
using Nexus.Manager.Control;
using Nexus.Manager.Launch;
using Nexus.Manager.Mcp;
using Nexus.Manager.Pipes;
using Nexus.Manager.Registry;
using Nexus.Manager.Sessions;

namespace Nexus.Manager.Tests;

/// <summary>start / stop from a client Manager go through the owner's control pipe; the MCP tools on top.</summary>
public sealed class LaunchRoutingTests : IAsyncLifetime
{
    private readonly PipeNames names = new("nexus-test-" + Guid.NewGuid().ToString("N")[..12]);
    private readonly LaunchFixture fixture = new();
    private readonly FakeLauncher launcher = new();
    private readonly SessionRegistry registry = new(TimeProvider.System, new FakeProcesses());
    private LaunchService ownerLaunches = null!;
    private ManagerHost owner = null!;
    private ManagerHost client = null!;
    private SessionLaunches clientLaunches = null!;

    public async Task InitializeAsync()
    {
        var connections = new AddInConnections(TimeSpan.FromMilliseconds(200));
        ownerLaunches = new LaunchService(fixture.Store, fixture.Credentials, launcher, registry, connections, names,
            TimeProvider.System, new FakePorts(), new LaunchTimings
            {
                Poll = TimeSpan.FromMilliseconds(20), ProgressEvery = TimeSpan.FromMilliseconds(30),
                Timeout = TimeSpan.FromSeconds(2), StopWait = TimeSpan.FromSeconds(1), Maintain = TimeSpan.FromMilliseconds(50),
            });
        owner = new ManagerHost(names, registry, new ControlClient(names), TimeProvider.System,
            NullLogger<ManagerHost>.Instance, connections, null, null, ownerLaunches);
        await owner.StartAsync(CancellationToken.None);
        Assert.True(await owner.FirstClaim);
        var clientRegistry = new SessionRegistry(TimeProvider.System, new FakeProcesses());
        // The client has its own LaunchService (never used: it is not the owner) with a launcher that fails the test.
        var unused = new LaunchService(fixture.Store, fixture.Credentials, new UnsupportedSessionLauncher(), clientRegistry,
            new AddInConnections(), names, TimeProvider.System);
        client = new ManagerHost(names, clientRegistry, new ControlClient(names), TimeProvider.System,
            NullLogger<ManagerHost>.Instance);
        await client.StartAsync(CancellationToken.None);
        Assert.False(await client.FirstClaim);
        clientLaunches = new SessionLaunches(client, unused, new ControlClient(names), fixture.Store);
        launcher.OnStart = (command, launched) =>
        {
            var id = FakeLauncher.LaunchIdOf(command);
            launched.OnKill = () => registry.Remove("s-launched");
            _ = Task.Run(async () =>
            {
                await Task.Delay(150);
                registry.Register(LaunchFixture.Registered(id, "DESIGN", enabled: true));
            });
        };
    }

    public async Task DisposeAsync()
    {
        await client.StopAsync(CancellationToken.None);
        await owner.StopAsync(CancellationToken.None);
        fixture.Dispose();
    }

    private sealed class Collect : IProgress<LaunchProgress>
    {
        public List<LaunchProgress> Items { get; } = [];
        public void Report(LaunchProgress value)
        {
            lock (Items)
                Items.Add(value);
        }
    }

    [Fact]
    public async Task Start_and_stop_from_a_client_run_in_the_owner_with_progress()
    {
        var progress = new Collect();
        var outcome = await clientLaunches.StartAsync(new LaunchRequest("Car"), progress, CancellationToken.None);

        Assert.True(outcome.Ok, outcome.Message);
        Assert.Equal("s-launched", outcome.Session!.SessionId);
        Assert.Single(launcher.Commands);
        Assert.NotEmpty(progress.Items);

        var refused = await clientLaunches.StopAsync("nope", CancellationToken.None);
        Assert.False(refused.Ok);
        var stopped = await clientLaunches.StopAsync("s-launched", CancellationToken.None);
        Assert.True(stopped.Ok, stopped.Message);
        Assert.Equal(1, launcher.Started.Single().Kills);
    }

    [Fact]
    public async Task Cli_session_start_and_stop_go_through_the_control_pipe()
    {
        var output = new StringWriter();
        var error = new StringWriter();
        Assert.Equal(0, await Cli.SessionCommand.RunAsync(["start", "Car", "--module", "design"], new ControlClient(names),
            fixture.Store, output, error));
        Assert.Contains("is ready", output.ToString());
        Assert.Equal(1, await Cli.SessionCommand.RunAsync(["start", "Car", "--bogus"], new ControlClient(names),
            fixture.Store, output, error));
        Assert.Equal(0, await Cli.SessionCommand.RunAsync(["stop", "s-launched"], new ControlClient(names),
            fixture.Store, output, error));
        Assert.DoesNotContain(LaunchFixture.Secret, output.ToString() + error.ToString());
        Assert.Equal(1, await Cli.SessionCommand.RunAsync(["stop", "s-launched"], new ControlClient(new PipeNames("nexus-none-" + Guid.NewGuid().ToString("N")[..8])),
            fixture.Store, output, error));
    }

    [Fact]
    public async Task Stop_through_the_owner_refuses_the_persons_E3D()
    {
        registry.Register(Sessions.Make("s-person"));
        var outcome = await clientLaunches.StopAsync("s-person", CancellationToken.None);
        Assert.False(outcome.Ok);
        Assert.Equal(LaunchService.OpenedByPerson, outcome.Message);
    }

    [Fact]
    public async Task Control_start_without_project_is_an_error_and_no_login_crosses_the_pipe()
    {
        var control = new ControlClient(names);
        var outcome = await control.StartAsync(new LaunchRequest(""), null, TimeSpan.FromSeconds(5));
        Assert.False(outcome!.Ok);
        Assert.Contains("needs a project", outcome.Message);
        // The request record has no field for a login at all.
        Assert.DoesNotContain(typeof(ControlRequest).GetProperties(), p => p.Name.Contains("Pass", StringComparison.OrdinalIgnoreCase)
            || p.Name.Contains("User", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Mcp_tools_start_read_only_and_never_return_the_password()
    {
        var selector = new SessionSelector(owner);
        var tools = new LaunchTools(new SessionLaunches(owner, ownerLaunches, new ControlClient(names), fixture.Store),
            fixture.Store, fixture.Credentials, selector, TimeProvider.System);

        var projects = tools.E3dProjects().ToJsonString();
        Assert.Contains("\"login\":\"stored\"", projects);
        Assert.Contains("\"login\":\"windows\"", projects);
        Assert.DoesNotContain(LaunchFixture.Secret, projects);

        var started = await tools.StartSession("Car");
        Assert.True((bool)started["readOnly"]!);
        Assert.Equal("s-launched", (string?)started["session"]!["id"]);
        Assert.Equal("s-launched", selector.ActiveId);
        Assert.DoesNotContain(LaunchFixture.Secret, started.ToJsonString());
        Assert.Contains("NEXUS_READONLY=1", launcher.Commands.Single().CommandLine);

        registry.Register(Sessions.Make("s-person", port: 5999, pid: 101));
        var refused = await Assert.ThrowsAsync<McpException>(() => tools.StopSession("s-person"));
        Assert.Equal(LaunchService.OpenedByPerson, refused.Message);
        var stopped = await tools.StopSession("s-launched");
        Assert.True((bool)stopped["ok"]!);

        fixture.Credentials.Stored.Clear();
        var noLogin = await Assert.ThrowsAsync<McpException>(() => tools.StartSession("Car"));
        Assert.Contains("nexus login set", noLogin.Message);
    }

    [Fact]
    public void Tool_schemas_take_no_login_and_progress_is_not_an_argument()
    {
        foreach (var name in new[] { nameof(LaunchTools.StartSession), nameof(LaunchTools.StopSession), nameof(LaunchTools.E3dProjects) })
        {
            var tool = McpServerTool.Create(typeof(LaunchTools).GetMethod(name)!, _ => null!, new McpServerToolCreateOptions());
            var schema = JsonSerializer.Serialize(tool.ProtocolTool.InputSchema);
            Assert.DoesNotContain("password", schema, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("progress", schema, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("\"user\"", schema, StringComparison.OrdinalIgnoreCase);
        }
    }
}
