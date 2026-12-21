using System.Text.Json.Nodes;
using Nexus.Manager.Launch;
using Nexus.Manager.Sessions;

namespace Nexus.Manager.Tests;

public sealed class ProjectsAndSessionsTests : IDisposable
{
    private readonly string runtime = Path.Combine(Path.GetTempPath(), "nexus-projects-" + Guid.NewGuid().ToString("N"));
    private string File_ => Path.Combine(runtime, "config", "projects.json");

    public ProjectsAndSessionsTests()
    {
        Directory.CreateDirectory(Path.Combine(runtime, "config"));
        File.WriteAllText(File_, """
            { "DEMO": { "project": "DEMO", "mdb": "/DEMO", "module": "DESIGN", "user": "SYSTEM", "password": "old-secret",
                        "product": "E3D", "mon": "e3d/bin/mon.exe", "init": "e3d/bin/init.bat", "port": 5001, "write_dbs": ["X"] } }
            """);
    }

    public void Dispose() => Directory.Delete(runtime, true);

    private JsonObject Root() => (JsonObject)JsonNode.Parse(File.ReadAllText(File_))!;

    [Fact]
    public void Editing_a_project_keeps_the_launch_fields_and_drops_an_old_password()
    {
        RuntimeFolder.Save(runtime, new RuntimeProject("DEMO", "DEMO", "/OTHER", "PARAGON", "SYSTEM", "password"));

        var demo = (JsonObject)Root()["DEMO"]!;
        Assert.Equal("/OTHER", (string?)demo["mdb"]);
        Assert.Equal("PARAGON", (string?)demo["module"]);
        Assert.Equal("e3d/bin/mon.exe", (string?)demo["mon"]);
        Assert.NotNull(demo["write_dbs"]);
        Assert.Null(demo["password"]);
        Assert.True(File.Exists(File_ + ".bak"));
    }

    [Fact]
    public void A_new_project_borrows_the_launch_fields_and_can_be_renamed_and_removed()
    {
        RuntimeFolder.Save(runtime, new RuntimeProject("TWO", "TST", null, "DESIGN", "ME", "password"));
        Assert.Equal("e3d/bin/mon.exe", (string?)Root()["TWO"]!["mon"]);
        Assert.Null(Root()["TWO"]!["password"]);

        RuntimeFolder.Save(runtime, new RuntimeProject("THREE", "TST", null, "DESIGN", "ME", "password"), previousName: "two");
        Assert.Equal(["DEMO", "THREE"], RuntimeFolder.Projects(runtime).Select(p => p.Name));

        RuntimeFolder.Remove(runtime, "three");
        Assert.Equal(["DEMO"], RuntimeFolder.Projects(runtime).Select(p => p.Name));
    }

    [Theory]
    [InlineData("bad name", "DEMO", "DESIGN")]
    [InlineData("OK", "DE-MO", "DESIGN")]
    [InlineData("OK", "DEMO", "DESIGN 2")]
    public void Odd_values_are_refused(string name, string project, string module) =>
        Assert.Throws<InvalidOperationException>(() =>
            RuntimeFolder.Save(runtime, new RuntimeProject(name, project, null, module, "ME", "password")));

    [Fact]
    public void A_name_already_used_is_refused()
    {
        RuntimeFolder.Save(runtime, new RuntimeProject("TWO", "TST", null, "DESIGN", "ME", "password"));
        Assert.Throws<InvalidOperationException>(() =>
            RuntimeFolder.Save(runtime, new RuntimeProject("demo", "TST", null, "DESIGN", "ME", "password"), previousName: "TWO"));
    }

    [Fact]
    public void Sessions_are_found_by_their_mdb()
    {
        var a = Sessions.Make("aaaa1111", 5001) with { Mdb = "/MDB-A" };
        var b = Sessions.Make("bbbb2222", 5002) with { Mdb = "/MDB-B" };
        Assert.Same(b, SessionSelector.Find([a, b], "MDB-B"));
        Assert.Same(a, SessionSelector.Find([a, b], "DEMO/MDB-A"));
        Assert.Same(a, SessionSelector.Find([a, b], "/mdb-a"));
    }

    [Fact]
    public void A_name_that_fits_two_sessions_picks_the_one_with_Nexus_on()
    {
        var off = Sessions.Make("aaaa1111", 5001) with { Enabled = false };
        var on = Sessions.Make("bbbb2222", 5002);
        Assert.Same(on, SessionSelector.Find([off, on], "DEMO/DESIGN"));
        Assert.Throws<ModelContextProtocol.McpException>(() => SessionSelector.Find([on, on with { SessionId = "cccc" }], "DEMO/DESIGN"));
    }

    [Fact]
    public void Only_a_background_session_Nexus_started_can_be_closed()
    {
        var mine = Sessions.Make("a") with { LaunchId = "L1" };
        Assert.Null(SessionStopper.WhyNot(mine));
        Assert.NotNull(SessionStopper.WhyNot(mine with { Graphical = true }));
        Assert.NotNull(SessionStopper.WhyNot(mine with { LaunchId = null }));
        Assert.Throws<InvalidOperationException>(() => SessionStopper.Stop(mine with { Graphical = true }));
    }

    [Fact]
    public void Closing_refuses_a_pid_that_is_not_E3D()
    {
        var notE3d = Sessions.Make("a", pid: Environment.ProcessId) with { LaunchId = "L1" };
        var e = Assert.Throws<InvalidOperationException>(() => SessionStopper.Stop(notE3d));
        Assert.Contains("not E3D", e.Message);
    }
}

public sealed class LaunchLockTests
{
    [Fact]
    public async Task A_second_launch_waits_for_the_first()
    {
        var runtime = Path.Combine(Path.GetTempPath(), "nexus-lock-" + Guid.NewGuid().ToString("N"));
        try
        {
            var first = await LaunchLock.AcquireAsync(runtime, TimeSpan.FromSeconds(5), CancellationToken.None);
            var second = LaunchLock.AcquireAsync(runtime, TimeSpan.FromSeconds(5), CancellationToken.None);
            await Task.Delay(700);
            Assert.False(second.IsCompleted);
            first.Dispose();
            (await second).Dispose();
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                using var held = await LaunchLock.AcquireAsync(runtime, TimeSpan.FromSeconds(5), CancellationToken.None);
                await LaunchLock.AcquireAsync(runtime, TimeSpan.FromSeconds(1), CancellationToken.None);
            });
        }
        finally
        {
            Directory.Delete(runtime, true);
        }
    }
}
