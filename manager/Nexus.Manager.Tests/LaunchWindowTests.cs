using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Nexus.Manager.Commands;
using Nexus.Manager.Launch;
using Nexus.Manager.Pipes;
using Nexus.Manager.Registry;
using Nexus.Manager.Ui;

namespace Nexus.Manager.Tests;

/// <summary>The window's launch, close and Credenciales routes over real HTTP, with a fake launcher.</summary>
public sealed class LaunchWindowTests : IAsyncLifetime
{
    private const string NewPassword = "N3w-Pass_word";
    private readonly LaunchFixture fixture = new();
    private readonly FakeLauncher launcher = new();
    private readonly SessionRegistry registry = new(TimeProvider.System, new FakeProcesses());
    private readonly CapturingLogger<ManagerWindow> windowLog = new();
    private readonly CapturingLogger<LaunchService> launchLog = new();
    private readonly HttpClient http = new(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false });
    private readonly CancellationTokenSource stop = new();
    private ManagerWindow window = null!;
    private Task serving = Task.CompletedTask;
    private string cookie = null!;

    public async Task InitializeAsync()
    {
        var connections = new AddInConnections(TimeSpan.FromMilliseconds(200));
        var launches = new LaunchService(fixture.Store, fixture.Credentials, launcher, registry, connections,
            new PipeNames("nexus-test"), TimeProvider.System, new FakePorts(), new LaunchTimings
            {
                Poll = TimeSpan.FromMilliseconds(20), Timeout = TimeSpan.FromSeconds(1), StopWait = TimeSpan.FromSeconds(1),
            }, launchLog);
        window = new ManagerWindow(new ManagerWindowOptions(FakeAddIn.FreePort()), registry, connections, fixture.Store,
            TimeProvider.System, windowLog, launches, fixture.Credentials);
        serving = window.RunAsync(stop.Token);
        for (var i = 0; i < 50 && window.BaseUrl is null; i++)
            await Task.Delay(20);
        http.BaseAddress = new Uri(window.BaseUrl + "/");
        var response = await http.GetAsync("/?nonce=" + window.Auth.IssueNonce());
        cookie = response.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
    }

    public async Task DisposeAsync()
    {
        await stop.CancelAsync();
        await serving;
        http.Dispose();
        fixture.Dispose();
    }

    private async Task<(HttpStatusCode Status, string Body)> SendAsync(HttpMethod method, string path, object? body = null,
        bool withCookie = true, bool uiHeader = true)
    {
        var request = new HttpRequestMessage(method, path);
        if (withCookie)
            request.Headers.Add("Cookie", cookie);
        if (uiHeader && method == HttpMethod.Post)
            request.Headers.Add(ManagerWindow.UiHeader, "1");
        if (body is not null)
            request.Content = JsonContent.Create(body);
        var response = await http.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("GET", "/api/launches")]
    [InlineData("POST", "/api/launches")]
    [InlineData("POST", "/api/launches/x/cancel")]
    [InlineData("POST", "/api/sessions/x/stop")]
    [InlineData("POST", "/api/projects/Car/credentials")]
    [InlineData("POST", "/api/projects/Car/credentials/remove")]
    public async Task New_routes_need_the_cookie_and_POST_the_header(string method, string path)
    {
        var (status, _) = await SendAsync(new HttpMethod(method), path, new { password = NewPassword }, withCookie: false);
        Assert.Equal(HttpStatusCode.Unauthorized, status);
        if (method == "POST")
        {
            (status, _) = await SendAsync(HttpMethod.Post, path, new { password = NewPassword }, uiHeader: false);
            Assert.Equal(HttpStatusCode.Forbidden, status);
        }
        Assert.Empty(fixture.Credentials.Stored.Values.Where(v => v == NewPassword));
    }

    [Fact]
    public async Task Credentials_are_stored_never_echoed_and_never_logged()
    {
        var (status, body) = await SendAsync(HttpMethod.Post, "/api/projects/Car/credentials", new { password = NewPassword });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(NewPassword, fixture.Credentials.Read("CARMCP", "SYSTEM"));
        Assert.DoesNotContain(NewPassword, body);
        var (_, projects) = await SendAsync(HttpMethod.Get, "/api/projects");
        Assert.DoesNotContain(NewPassword, projects);
        Assert.DoesNotContain(LaunchFixture.Secret, projects);
        Assert.Contains("\"login\":\"stored\"", projects);
        Assert.DoesNotContain(NewPassword, windowLog.Text);
        Assert.Contains("NexusMCP/CARMCP/SYSTEM", windowLog.Text);

        (status, body) = await SendAsync(HttpMethod.Post, "/api/projects/Car/credentials", new { password = "bad pass" });
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.DoesNotContain("bad pass", body);
        (status, _) = await SendAsync(HttpMethod.Post, "/api/projects/Ad/credentials", new { password = NewPassword });
        Assert.Equal(HttpStatusCode.Conflict, status);
        (status, _) = await SendAsync(HttpMethod.Post, "/api/projects/Nope/credentials", new { password = NewPassword });
        Assert.Equal(HttpStatusCode.NotFound, status);

        (status, _) = await SendAsync(HttpMethod.Post, "/api/projects/Car/credentials/remove", new { });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Null(fixture.Credentials.Read("CARMCP", "SYSTEM"));
        (_, projects) = await SendAsync(HttpMethod.Get, "/api/projects");
        Assert.Contains("\"login\":\"missing\"", projects);
    }

    [Fact]
    public async Task Nueva_sesion_launches_read_only_and_Cerrar_closes_only_launched_sessions()
    {
        launcher.OnStart = (command, launched) =>
        {
            var id = FakeLauncher.LaunchIdOf(command);
            launched.OnKill = () => registry.Remove("s-launched");
            _ = Task.Run(async () =>
            {
                await Task.Delay(100);
                registry.Register(LaunchFixture.Registered(id, "PARAGON", enabled: true));
            });
        };
        registry.Register(Sessions.Make("s-person"));

        var (status, body) = await SendAsync(HttpMethod.Post, "/api/launches",
            new { project = "Car", mdb = "/CATA", module = "PARAGON", graphical = true });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True((bool)JsonNode.Parse(body)!["ok"]!);
        var command = launcher.Commands.Single();
        Assert.True(command.Graphical);
        Assert.Contains("NEXUS_READONLY=1", command.CommandLine);

        JsonArray launches = [];
        for (var i = 0; i < 100; i++)
        {
            launches = JsonNode.Parse((await SendAsync(HttpMethod.Get, "/api/launches")).Body)!.AsArray();
            if ((string?)launches[0]!["state"] == "ready")
                break;
            await Task.Delay(20);
        }
        Assert.Equal("ready", (string?)launches[0]!["state"]);
        Assert.DoesNotContain(LaunchFixture.Secret, launches.ToJsonString());

        var sessions = JsonNode.Parse((await SendAsync(HttpMethod.Get, "/api/sessions")).Body)!.AsArray();
        Assert.True((bool)sessions.Single(s => (string?)s!["id"] == "s-launched")!["launched"]!);
        Assert.False((bool)sessions.Single(s => (string?)s!["id"] == "s-person")!["launched"]!);

        (status, body) = await SendAsync(HttpMethod.Post, "/api/sessions/s-person/stop", new { });
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Contains("opened by the person", body);
        (status, body) = await SendAsync(HttpMethod.Post, "/api/sessions/s-launched/stop", new { });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains(registry.Live(), s => s.SessionId == "s-person");
        Assert.DoesNotContain(LaunchFixture.Secret, windowLog.Text + launchLog.Text);
    }

    [Fact]
    public async Task A_launch_that_cannot_start_answers_409_with_the_reason()
    {
        fixture.Credentials.Stored.Clear();
        var (status, body) = await SendAsync(HttpMethod.Post, "/api/launches", new { project = "Car" });
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Contains("nexus login set Car", body);
        (status, _) = await SendAsync(HttpMethod.Post, "/api/launches", new { mdb = "/X" });
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Empty(launcher.Commands);
    }

    [Fact]
    public async Task A_failed_launch_shows_its_log_tail_and_Cancelar_stops_a_starting_one()
    {
        launcher.OnStart = (command, _) => File.WriteAllText(command.LogPath!, $"args SYSTEM/{LaunchFixture.Secret}\nstuck in MONITOR\n");
        var (status, body) = await SendAsync(HttpMethod.Post, "/api/launches", new { project = "Car" });
        Assert.Equal(HttpStatusCode.OK, status);
        var launchId = (string?)JsonNode.Parse(body)!["launchId"];
        (status, _) = await SendAsync(HttpMethod.Post, $"/api/launches/{launchId}/cancel", new { });
        Assert.Equal(HttpStatusCode.OK, status);
        JsonNode launch = null!;
        for (var i = 0; i < 100; i++)
        {
            launch = JsonNode.Parse((await SendAsync(HttpMethod.Get, "/api/launches")).Body)!.AsArray()[0]!;
            if ((string?)launch["state"] == "failed")
                break;
            await Task.Delay(20);
        }
        Assert.Equal("failed", (string?)launch["state"]);
        Assert.Contains("cancelled", (string?)launch["message"]);
        Assert.Contains("stuck in MONITOR", (string?)launch["logTail"]);
        Assert.DoesNotContain(LaunchFixture.Secret, launch.ToJsonString());
        Assert.Equal(1, launcher.Started.Single().Kills);
    }

    [Fact]
    public async Task Page_has_the_new_session_form_and_the_credentials_dialog_with_a_password_field()
    {
        var (_, page) = await SendAsync(HttpMethod.Get, "/");
        Assert.Contains("id=\"launch-form\"", page);
        Assert.Contains("type=\"password\"", page);
        Assert.Contains("Nueva sesión", page);
        Assert.DoesNotContain("innerHTML", page);
    }
}
