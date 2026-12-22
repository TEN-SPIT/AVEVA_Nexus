using Nexus.Manager.Launch;

namespace Nexus.Manager.Tests;

public sealed class LaunchTests : IDisposable
{
    private readonly string runtime = Path.Combine(Path.GetTempPath(), "nexus-runtime-" + Guid.NewGuid().ToString("N"));

    public LaunchTests()
    {
        Directory.CreateDirectory(Path.Combine(runtime, "config"));
        File.WriteAllText(Path.Combine(runtime, "config", "projects.json"), """
            {
              "DEMO":  { "project": "DEMO", "mdb": "/DEMO", "module": "DESIGN", "user": "SYSTEM", "password": "never-read", "port": 5001 },
              "WIN":   { "project": "TST", "auth": "windows", "user": "me" },
              "BROKEN": 42
            }
            """);
    }

    public void Dispose() => Directory.Delete(runtime, true);

    [Fact]
    public void Projects_come_from_the_runtime_without_their_password()
    {
        var projects = RuntimeFolder.Projects(runtime);

        Assert.Equal(["DEMO", "WIN"], projects.Select(p => p.Name));
        var demo = projects[0];
        Assert.Equal(("DEMO", "/DEMO", "DESIGN", "SYSTEM", "password"), (demo.Project, demo.Mdb, demo.Module, demo.User, demo.Auth));
        Assert.DoesNotContain("never-read", demo.ToString());
        Assert.Equal("windows", projects[1].Login);
        Assert.Equal("TST", RuntimeFolder.Project(runtime, "win").Project);
    }

    [Fact]
    public void An_unknown_project_names_the_configured_ones()
    {
        var e = Assert.Throws<InvalidOperationException>(() => RuntimeFolder.Project(runtime, "NOPE"));
        Assert.Contains("DEMO, WIN", e.Message);
    }

    [Fact]
    public async Task A_bad_mdb_name_is_refused_before_anything_starts()
    {
        var launcher = new SessionLauncher(runtime, new Pipes.PipeNames("nexus-test"));
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => launcher.StartAsync("DEMO", "/X; rm", _ => Task.FromResult<IReadOnlyList<Registry.Session>?>([]),
            TimeSpan.FromSeconds(1), null, CancellationToken.None));
        Assert.Contains("not an MDB name", e.Message);
    }

    [Fact]
    public void Credential_targets_match_the_Python_launcher() =>
        Assert.Equal("NexusMCP/DEMO/SYSTEM", CredentialStore.Target("demo", "system"));
}
