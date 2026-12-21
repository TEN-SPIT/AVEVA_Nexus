using Microsoft.Extensions.Logging.Abstractions;
using Nexus.Manager.Cli;
using Nexus.Manager.Commands;
using Nexus.Manager.Config;
using Nexus.Manager.Control;
using Nexus.Manager.Pipes;
using Nexus.Manager.Registry;
using Nexus.Manager.Sessions;

namespace Nexus.Manager.Tests;

public sealed class AutoEnableTests : IAsyncLifetime
{
    private readonly string directory = Directory.CreateTempSubdirectory("nexus-auto-").FullName;
    private readonly PipeNames names = new("nexus-test-" + Guid.NewGuid().ToString("N")[..12]);
    private ConfigStore store = null!;
    private SessionRegistry registry = null!;
    private ManagerHost owner = null!;

    public async Task InitializeAsync()
    {
        store = new ConfigStore(Path.Combine(directory, "config.json"));
        var config = new ManagerConfig();
        config.Projects["Car"] = new ProjectConfig { Project = "CARMCP", AutoEnable = true };
        config.Projects["Demo"] = new ProjectConfig { Project = "DEMO" };
        store.Save(config);
        registry = new SessionRegistry(TimeProvider.System, new SystemProcessProbe());
        owner = new ManagerHost(names, registry, new ControlClient(names), TimeProvider.System,
            NullLogger<ManagerHost>.Instance, new AddInConnections(TimeSpan.FromSeconds(2)), new AutoEnabler(store));
        await owner.StartAsync(CancellationToken.None);
        Assert.True(await owner.FirstClaim);
    }

    public async Task DisposeAsync()
    {
        await owner.StopAsync(CancellationToken.None);
        Directory.Delete(directory, recursive: true);
    }

    [Fact]
    public async Task A_session_of_an_auto_enable_project_is_turned_on_once()
    {
        await using var addIn = await FakePipeAddIn.ConnectAsync(names.Registry, "auto-1", enabled: false, project: "carmcp");

        await addIn.WaitForCommandAsync();
        Assert.Equal("enable", (string?)Assert.Single(addIn.Commands)["command"]);
        for (var i = 0; i < 50 && registry.Live().Single() is { Enabled: false }; i++)
            await Task.Delay(50);
        Assert.True(registry.Live().Single().Enabled);

        // The person turns it off; the add-in re-registers after a reconnect: it stays off.
        var autoEnabler = new AutoEnabler(store);
        var session = registry.Live().Single() with { Enabled = false };
        Assert.True(autoEnabler.ShouldEnable(session));
        Assert.False(autoEnabler.ShouldEnable(session));
    }

    [Fact]
    public async Task Other_projects_and_sessions_already_on_are_left_alone()
    {
        await using var demo = await FakePipeAddIn.ConnectAsync(names.Registry, "demo-1", enabled: false, project: "DEMO");
        await using var on = await FakePipeAddIn.ConnectAsync(names.Registry, "car-on", enabled: true, project: "CARMCP");

        await Task.Delay(300);

        Assert.Empty(demo.Commands);
        Assert.Empty(on.Commands);
    }

    [Fact]
    public void Project_add_auto_enable_flag_is_stored_and_listed()
    {
        var output = new StringWriter();
        var error = new StringWriter();

        Assert.Equal(0, ProjectCommand.Run(["add", "X", "--auto-enable", "--mdb", "/X"], store, output, error));
        Assert.Equal(0, ProjectCommand.Run(["add", "Y", "--mdb", "/Y"], store, output, error));
        Assert.Equal(0, ProjectCommand.Run(["list"], store, output, error));

        Assert.True(store.Load().Projects["x"].AutoEnable);
        Assert.Equal("/X", store.Load().Projects["X"].Mdb);
        Assert.False(store.Load().Projects["Y"].AutoEnable);
        Assert.Contains("AUTO-ENABLE", output.ToString());
        Assert.Contains("\"autoEnable\": true", File.ReadAllText(store.Path));
    }
}
