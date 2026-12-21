using Nexus.Manager.Commands;
using Nexus.Manager.Launch;
using Nexus.Manager.Pipes;
using Nexus.Manager.Registry;

namespace Nexus.Manager.Tests;

public sealed class LaunchServiceTests : IDisposable
{
    private readonly LaunchFixture fixture = new();
    private readonly FakeLauncher launcher = new();
    private readonly FakePorts ports = new();
    private readonly SessionRegistry registry = new(TimeProvider.System, new FakeProcesses());
    private readonly CapturingLogger<LaunchService> logger = new();
    private readonly List<LaunchProgress> progress = [];
    private LaunchService service;

    private static readonly LaunchTimings Fast = new()
    {
        Poll = TimeSpan.FromMilliseconds(20), ProgressEvery = TimeSpan.FromMilliseconds(40),
        Timeout = TimeSpan.FromSeconds(1), StopWait = TimeSpan.FromSeconds(1), DisableWait = TimeSpan.FromMilliseconds(200),
        Maintain = TimeSpan.FromMilliseconds(30),
    };

    public LaunchServiceTests() => service = NewService();

    private LaunchService NewService() => new(fixture.Store, fixture.Credentials, launcher, registry,
        new AddInConnections(TimeSpan.FromMilliseconds(200)), new PipeNames("nexus-test"), TimeProvider.System, ports, Fast, logger);

    public void Dispose() => fixture.Dispose();

    private sealed class Collect(List<LaunchProgress> into) : IProgress<LaunchProgress>
    {
        public void Report(LaunchProgress value)
        {
            lock (into)
                into.Add(value);
        }
    }

    /// <summary>E3D registers <paramref name="after"/> the launch, as the add-in would with NEXUS_LAUNCH_ID.</summary>
    private void PlayE3d(Func<string, Session> registration, int afterMs = 100, Action<string>? then = null) =>
        launcher.OnStart = (command, launched) =>
        {
            var id = FakeLauncher.LaunchIdOf(command);
            _ = Task.Run(async () =>
            {
                await Task.Delay(afterMs);
                registry.Register(registration(id));
                then?.Invoke(id);
            });
        };

    private void AssertNoSecret(params string?[] texts)
    {
        foreach (var text in texts.Append(logger.Text))
            Assert.DoesNotContain(LaunchFixture.Secret, text ?? "");
    }

    [Fact]
    public async Task Ready_when_the_session_registers_with_the_launch_id_in_the_module_with_Nexus_on()
    {
        PlayE3d(id => LaunchFixture.Registered(id, "design", enabled: true), afterMs: 150);

        var outcome = await service.StartAsync(new LaunchRequest("car"), new Collect(progress), CancellationToken.None);

        Assert.True(outcome.Ok, outcome.Message);
        Assert.Equal("s-launched", outcome.Session!.SessionId);
        Assert.Equal(LaunchStates.Ready, outcome.Launch!.State);
        var command = Assert.Single(launcher.Commands);
        Assert.Contains("set NEXUS_READONLY=1&&", command.CommandLine);
        Assert.Contains("NEXUS_MANAGER_PIPE=nexus-test", command.CommandLine);
        Assert.Contains("SYSTEM/" + LaunchFixture.Secret, command.CommandLine); // only there
        Assert.True(File.Exists(command.MacroPath));
        Assert.Equal(0, launcher.Started.Single().Kills);
        Assert.Contains(8100, launcher.Started.Single().Adopted);
        Assert.True(service.IsLaunched(outcome.Session));
        Assert.Contains("SYSTEM/***", logger.Text);
        AssertNoSecret(outcome.Message, System.Text.Json.JsonSerializer.Serialize(outcome.Launch));
    }

    [Fact]
    public async Task Waits_while_Nexus_is_off_or_the_module_not_read_yet()
    {
        var enabledAt = DateTimeOffset.MaxValue;
        PlayE3d(id => LaunchFixture.Registered(id, null, enabled: false), afterMs: 50, then: _ =>
        {
            Thread.Sleep(150);
            registry.Touch("s-launched", s => s with { Module = "DESIGN" });
            Thread.Sleep(150);
            enabledAt = DateTimeOffset.UtcNow;
            registry.Touch("s-launched", s => s with { Enabled = true, Port = 5333, BaseUrl = "http://localhost:5333" });
        });

        var outcome = await service.StartAsync(new LaunchRequest("Car"), null, CancellationToken.None);

        Assert.True(outcome.Ok, outcome.Message);
        Assert.True(DateTimeOffset.UtcNow >= enabledAt);
        Assert.True(outcome.Session!.Enabled);
    }

    [Fact]
    public async Task A_session_left_in_MONITOR_fails_stops_the_launch_and_shows_the_log_without_the_password()
    {
        PlayE3d(id => LaunchFixture.Registered(id, "MONITOR", enabled: true), afterMs: 100);
        launcher.OnStart += (command, _) => File.WriteAllText(command.LogPath!,
            string.Join("\n", Enumerable.Range(1, 60).Select(i => $"line {i}")) +
            $"\nmon args: CARMCP SYSTEM/{LaunchFixture.Secret} /CAR\nEntering MONITOR\n");

        var outcome = await service.StartAsync(new LaunchRequest("Car"), null, CancellationToken.None);

        Assert.False(outcome.Ok);
        Assert.Contains("module MONITOR, not DESIGN", outcome.Message);
        Assert.Contains("Entering MONITOR", outcome.Message);
        Assert.Contains("SYSTEM/***", outcome.Message);
        Assert.DoesNotContain("line 20\n", outcome.Message); // ~40 last lines only
        Assert.Equal(1, launcher.Started.Single().Kills);
        Assert.Equal(LaunchStates.Failed, outcome.Launch!.State);
        AssertNoSecret(outcome.Message, outcome.Launch.LogTail);
    }

    [Fact]
    public async Task Present_but_off_in_another_module_keeps_waiting_and_times_out_naming_it()
    {
        PlayE3d(id => LaunchFixture.Registered(id, "MONITOR", enabled: false));
        var outcome = await service.StartAsync(new LaunchRequest("Car"), null, CancellationToken.None);
        Assert.False(outcome.Ok);
        Assert.Contains("registered in module MONITOR, Nexus off", outcome.Message);
        Assert.Equal(1, launcher.Started.Single().Kills);
    }

    [Fact]
    public async Task Nothing_registering_before_the_timeout_fails_and_stops_the_launch()
    {
        var outcome = await service.StartAsync(new LaunchRequest("Car"), new Collect(progress), CancellationToken.None);

        Assert.False(outcome.Ok);
        Assert.Contains("within 1 s", outcome.Message);
        Assert.Equal(1, launcher.Started.Single().Kills);
        lock (progress)
            Assert.NotEmpty(progress);
        AssertNoSecret(outcome.Message);
    }

    [Fact]
    public async Task A_tree_that_exits_before_registering_fails_at_once()
    {
        launcher.OnStart = (command, launched) => _ = Task.Run(async () => { await Task.Delay(50); launched.Alive = false; });
        var outcome = await service.StartAsync(new LaunchRequest("Car"), null, CancellationToken.None);
        Assert.False(outcome.Ok);
        Assert.Contains("exited before Nexus registered", outcome.Message);
    }

    [Fact]
    public async Task A_refused_login_in_the_log_fails_early()
    {
        launcher.OnStart = (command, _) => File.WriteAllText(command.LogPath!, "Monitor\n(41,5) Invalid password for user SYSTEM\n");
        var outcome = await service.StartAsync(new LaunchRequest("Car"), null, CancellationToken.None);
        Assert.False(outcome.Ok);
        Assert.Contains("refused the login", outcome.Message);
        Assert.Equal(1, launcher.Started.Single().Kills);
    }

    [Fact]
    public async Task No_stored_password_fails_before_launching_and_says_how_the_person_stores_it()
    {
        fixture.Credentials.Stored.Clear();
        var outcome = await service.StartAsync(new LaunchRequest("Car"), null, CancellationToken.None);
        Assert.False(outcome.Ok);
        Assert.Contains("nexus login set Car", outcome.Message);
        Assert.Contains("never ask for it in the chat", outcome.Message);
        Assert.Empty(launcher.Commands);
    }

    [Fact]
    public async Task Windows_auth_needs_no_password_and_overrides_apply()
    {
        fixture.Credentials.Stored.Clear();
        PlayE3d(id => LaunchFixture.Registered(id, "PARAGON", enabled: true));
        var outcome = await service.StartAsync(new LaunchRequest("Ad", Mdb: "/CATA", Module: "paragon", Graphical: true),
            null, CancellationToken.None);
        Assert.True(outcome.Ok, outcome.Message);
        var command = launcher.Commands.Single();
        Assert.Contains(" ADPROJ JDOE /CATA $M/", command.CommandLine);
        Assert.StartsWith("PARAGON\r\n", command.MacroText);
        Assert.True(command.Graphical);
    }

    [Fact]
    public async Task Unknown_project_lists_the_configured_ones()
    {
        var outcome = await service.StartAsync(new LaunchRequest("Nope"), null, CancellationToken.None);
        Assert.False(outcome.Ok);
        Assert.Contains("Ad, Car", outcome.Message);
    }

    [Fact]
    public async Task Stop_refuses_a_session_the_person_opened()
    {
        registry.Register(Sessions.Make("s-person"));
        var outcome = await service.StopAsync("s-person", CancellationToken.None);
        Assert.False(outcome.Ok);
        Assert.Equal(LaunchService.OpenedByPerson, outcome.Message);

        registry.Register(LaunchFixture.Registered(Guid.NewGuid().ToString(), "DESIGN", true, id: "s-unknown"));
        outcome = await service.StopAsync("s-unknown", CancellationToken.None);
        Assert.False(outcome.Ok);
        Assert.Contains("not launched by this Nexus Manager", outcome.Message);
        Assert.Empty(launcher.Started);
    }

    [Fact]
    public async Task Stop_kills_the_launch_and_waits_for_the_session_and_the_port_to_go()
    {
        PlayE3d(id => LaunchFixture.Registered(id, "DESIGN", enabled: true));
        launcher.OnStart += (command, launched) => launched.OnKill = () => _ = Task.Run(async () =>
        {
            await Task.Delay(100);
            registry.Remove("s-launched");   // the add-in pipe closes when E3D dies
            await Task.Delay(100);
            ports.Busy.Clear();
        });
        ports.Busy.Add(5333);
        var started = await service.StartAsync(new LaunchRequest("Car"), null, CancellationToken.None);
        Assert.True(started.Ok, started.Message);

        var outcome = await service.StopAsync("s-launched", CancellationToken.None);

        Assert.True(outcome.Ok, outcome.Message);
        Assert.True(launcher.Started.Single().Kills >= 1);
        Assert.Empty(registry.Live());
        Assert.Equal(LaunchStates.Stopped, service.List().Single().State);
        Assert.False(service.IsLaunched(started.Session!));
    }

    [Fact]
    public async Task Stop_reports_a_session_that_does_not_go_away()
    {
        PlayE3d(id => LaunchFixture.Registered(id, "DESIGN", enabled: true));
        await service.StartAsync(new LaunchRequest("Car"), null, CancellationToken.None);
        var outcome = await service.StopAsync("s-launched", CancellationToken.None);
        Assert.False(outcome.Ok);
        Assert.Contains("still listed", outcome.Message);
    }

    [Fact]
    public async Task A_later_Manager_takes_over_the_recorded_launches_and_can_stop_them()
    {
        var storePath = Path.Combine(fixture.Directory, "run", "launches.json");
        using var maintain = new CancellationTokenSource();
        var running = service.MaintainAsync(storePath, maintain.Token);
        PlayE3d(id => LaunchFixture.Registered(id, "DESIGN", enabled: true));
        var started = await service.StartAsync(new LaunchRequest("Car"), null, CancellationToken.None);
        Assert.True(started.Ok, started.Message);
        await maintain.CancelAsync();
        await running;
        var saved = File.ReadAllText(storePath);
        Assert.Contains(started.Launch!.LaunchId, saved);
        Assert.DoesNotContain(LaunchFixture.Secret, saved);

        // A new owner Manager (same registry: the add-in registered again with it).
        service = NewService();
        using var second = new CancellationTokenSource();
        var again = service.MaintainAsync(storePath, second.Token);
        await Task.Delay(50);
        Assert.Single(launcher.Reattached);
        Assert.True(service.IsLaunched(started.Session!));
        launcher.Started.Last().OnKill = () => registry.Remove("s-launched");
        var stopped = await service.StopAsync("s-launched", CancellationToken.None);
        Assert.True(stopped.Ok, stopped.Message);
        await second.CancelAsync();
        await again;
    }
}
