using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Nexus.Manager.Cli;
using Nexus.Manager.Commands;
using Nexus.Manager.Config;
using Nexus.Manager.Control;
using Nexus.Manager.Pipes;
using Nexus.Manager.Registry;
using Nexus.Manager.Sessions;
using Nexus.Manager.Ui;

namespace Nexus.Manager.Tests;

/// <summary>The Manager window over real HTTP (random port) with an owner Manager and fake add-ins on a real pipe.</summary>
public sealed class ManagerWindowTests : IAsyncLifetime
{
    private readonly string directory = Directory.CreateTempSubdirectory("nexus-ui-").FullName;
    private readonly PipeNames names = new("nexus-test-" + Guid.NewGuid().ToString("N")[..12]);
    private readonly CancellationTokenSource stop = new();
    private readonly HttpClient http = new(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false });
    private readonly MovableClock clock = new();
    private ConfigStore store = null!;
    private ManagerWindow window = null!;
    private ManagerHost owner = null!;
    private Task serving = Task.CompletedTask;

    /// <summary>Real time, plus an offset a test can add to expire nonces.</summary>
    private sealed class MovableClock : TimeProvider
    {
        public TimeSpan Offset { get; set; }

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Offset;
    }

    public async Task InitializeAsync()
    {
        store = new ConfigStore(Path.Combine(directory, "config.json"));
        var config = new ManagerConfig();
        config.Projects["Car"] = new ProjectConfig { Project = "CARMCP", Mdb = "/CAR" };
        store.Save(config);
        var registry = new SessionRegistry(TimeProvider.System, new SystemProcessProbe());
        var connections = new AddInConnections(TimeSpan.FromSeconds(2));
        window = new ManagerWindow(new ManagerWindowOptions(FakeAddIn.FreePort()), registry, connections, store, clock);
        owner = new ManagerHost(names, registry, new ControlClient(names), TimeProvider.System,
            NullLogger<ManagerHost>.Instance, connections, null, window);
        await owner.StartAsync(CancellationToken.None);
        Assert.True(await owner.FirstClaim);
        serving = window.RunAsync(stop.Token);
        for (var i = 0; i < 50 && window.BaseUrl is null; i++)
            await Task.Delay(20);
        Assert.NotNull(window.BaseUrl);
        http.BaseAddress = new Uri(window.BaseUrl + "/");
    }

    public async Task DisposeAsync()
    {
        await stop.CancelAsync();
        await serving;
        await owner.StopAsync(CancellationToken.None);
        http.Dispose();
        Directory.Delete(directory, recursive: true);
    }

    private async Task<string> SignInAsync()
    {
        var response = await http.GetAsync("/?nonce=" + window.Auth.IssueNonce());
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var setCookie = Assert.Single(response.Headers.GetValues("Set-Cookie"));
        return setCookie.Split(';')[0];
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? cookie, object? body = null,
        bool uiHeader = true)
    {
        var request = new HttpRequestMessage(method, path);
        if (cookie is not null)
            request.Headers.Add("Cookie", cookie);
        if (uiHeader && method == HttpMethod.Post)
            request.Headers.Add(ManagerWindow.UiHeader, "1");
        if (body is not null)
            request.Content = JsonContent.Create(body);
        return await http.SendAsync(request);
    }

    private static async Task<JsonNode?> JsonOf(HttpResponseMessage response) =>
        JsonNode.Parse(await response.Content.ReadAsStringAsync());

    [Theory]
    [InlineData("GET", "/")]
    [InlineData("GET", "/api/sessions")]
    [InlineData("GET", "/api/projects")]
    [InlineData("POST", "/api/sessions/x/enable")]
    [InlineData("POST", "/api/projects/Car/auto-enable")]
    public async Task Every_route_is_401_without_the_cookie(string method, string path)
    {
        var response = await SendAsync(new HttpMethod(method), path, null, new { });
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);

        var forged = await SendAsync(new HttpMethod(method), path, "nexus_ui=" + new string('a', 64), new { });
        Assert.Equal(HttpStatusCode.Unauthorized, forged.StatusCode);
    }

    [Fact]
    public async Task Nonce_gives_an_http_only_strict_cookie_and_works_once()
    {
        var nonce = window.Auth.IssueNonce();

        var first = await http.GetAsync("/?nonce=" + nonce);
        var second = await http.GetAsync("/?nonce=" + nonce);

        Assert.Equal(HttpStatusCode.Redirect, first.StatusCode);
        Assert.Equal("/", first.Headers.Location?.OriginalString);
        var setCookie = Assert.Single(first.Headers.GetValues("Set-Cookie"));
        Assert.StartsWith("nexus_ui=", setCookie);
        Assert.Contains("HttpOnly", setCookie);
        Assert.Contains("SameSite=Strict", setCookie);
        Assert.Equal(HttpStatusCode.Unauthorized, second.StatusCode);

        var page = await SendAsync(HttpMethod.Get, "/", setCookie.Split(';')[0]);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("Nexus Manager", await page.Content.ReadAsStringAsync());
        Assert.Contains("default-src 'none'", string.Join(" ", page.Headers.GetValues("Content-Security-Policy")));
    }

    [Fact]
    public async Task Nonce_expires_after_60_s()
    {
        var nonce = window.Auth.IssueNonce();
        clock.Offset = TimeSpan.FromSeconds(61);

        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/?nonce=" + nonce)).StatusCode);
    }

    [Fact]
    public async Task Post_needs_the_ui_header_and_a_same_origin_request()
    {
        var cookie = await SignInAsync();

        var noHeader = await SendAsync(HttpMethod.Post, "/api/projects/Car/auto-enable", cookie, new { autoEnable = true }, uiHeader: false);
        Assert.Equal(HttpStatusCode.Forbidden, noHeader.StatusCode);

        var crossSite = new HttpRequestMessage(HttpMethod.Post, "/api/projects/Car/auto-enable")
        {
            Content = JsonContent.Create(new { autoEnable = true }),
        };
        crossSite.Headers.Add("Cookie", cookie);
        crossSite.Headers.Add(ManagerWindow.UiHeader, "1");
        crossSite.Headers.Add("Origin", "http://localhost:1");
        Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(crossSite)).StatusCode);

        Assert.False(store.Load().Projects["Car"].AutoEnable);
    }

    [Fact]
    public async Task Sessions_json_lists_sessions_that_are_off_and_on()
    {
        await using var off = await FakePipeAddIn.ConnectAsync(names.Registry, "ui-off", enabled: false, project: "CARMCP");
        await using var on = await FakePipeAddIn.ConnectAsync(names.Registry, "ui-on", enabled: true, project: "DEMO", port: 5444);
        var cookie = await SignInAsync();

        var sessions = (await JsonOf(await SendAsync(HttpMethod.Get, "/api/sessions", cookie)))!.AsArray();

        var first = sessions.Single(s => (string?)s!["id"] == "ui-off")!;
        Assert.Equal(("CARMCP", "/CARMCP", "DESIGN", "SYSTEM"), ((string?)first["project"], (string?)first["mdb"], (string?)first["module"], (string?)first["user"]));
        Assert.Equal((false, false, true, Environment.ProcessId), ((bool)first["enabled"]!, (bool)first["writable"]!, (bool)first["graphical"]!, (int)first["pid"]!));
        Assert.Null(first["port"]);
        var second = sessions.Single(s => (string?)s!["id"] == "ui-on")!;
        Assert.Equal((true, 5444), ((bool)second["enabled"]!, (int)second["port"]!));
        Assert.Null(second["token"]);
    }

    [Fact]
    public async Task Enable_route_sends_the_command_and_returns_the_result()
    {
        await using var addIn = await FakePipeAddIn.ConnectAsync(names.Registry, "ui-enable", enabled: false);
        var cookie = await SignInAsync();

        var response = await SendAsync(HttpMethod.Post, "/api/sessions/ui-enable/enable", cookie, new { });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True((bool)(await JsonOf(response))!["ok"]!);
        Assert.Equal("enable", (string?)Assert.Single(addIn.Commands)["command"]);
    }

    [Fact]
    public async Task Writable_route_needs_nexus_on_and_passes_refusals_through()
    {
        await using var addIn = await FakePipeAddIn.ConnectAsync(names.Registry, "ui-w", enabled: false);
        addIn.Answer = m => (string?)m["command"] == "setWritable" ? (false, "A run is in progress.", null) : (true, null, null);
        var cookie = await SignInAsync();

        var whileOff = await SendAsync(HttpMethod.Post, "/api/sessions/ui-w/writable", cookie, new { writable = true });
        Assert.Equal(HttpStatusCode.Conflict, whileOff.StatusCode);
        Assert.Empty(addIn.Commands);

        await SendAsync(HttpMethod.Post, "/api/sessions/ui-w/enable", cookie, new { });
        for (var i = 0; i < 50 && !(bool)(await JsonOf(await SendAsync(HttpMethod.Get, "/api/sessions", cookie)))![0]!["enabled"]!; i++)
            await Task.Delay(50);

        var badBody = await SendAsync(HttpMethod.Post, "/api/sessions/ui-w/writable", cookie, new { writable = "yes" });
        Assert.Equal(HttpStatusCode.BadRequest, badBody.StatusCode);

        var refused = await SendAsync(HttpMethod.Post, "/api/sessions/ui-w/writable", cookie, new { writable = true });
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("A run is in progress.", (string?)(await JsonOf(refused))!["message"]);
        Assert.True((bool?)addIn.Commands.Last()["writable"]);

        Assert.Equal(HttpStatusCode.NotFound,
            (await SendAsync(HttpMethod.Post, "/api/sessions/nobody/enable", cookie, new { })).StatusCode);
    }

    [Fact]
    public async Task Panel_link_route_returns_the_add_in_url()
    {
        await using var addIn = await FakePipeAddIn.ConnectAsync(names.Registry, "ui-link", enabled: true);
        addIn.Answer = _ => (true, null, "http://localhost:5998/panel?nonce=n1");
        var cookie = await SignInAsync();

        var response = await SendAsync(HttpMethod.Post, "/api/sessions/ui-link/panel-link", cookie, new { });

        Assert.Equal("http://localhost:5998/panel?nonce=n1", (string?)(await JsonOf(response))!["url"]);

        addIn.Answer = _ => (true, null, "https://example.com/steal");
        var foreign = await SendAsync(HttpMethod.Post, "/api/sessions/ui-link/panel-link", cookie, new { });
        Assert.Equal(HttpStatusCode.Conflict, foreign.StatusCode);
    }

    [Fact]
    public async Task Projects_route_lists_and_sets_auto_enable()
    {
        var cookie = await SignInAsync();

        var listed = (await JsonOf(await SendAsync(HttpMethod.Get, "/api/projects", cookie)))!.AsArray();
        Assert.Equal(("Car", "CARMCP", false), ((string?)listed[0]!["name"], (string?)listed[0]!["project"], (bool)listed[0]!["autoEnable"]!));

        var set = await SendAsync(HttpMethod.Post, "/api/projects/car/auto-enable", cookie, new { autoEnable = true });

        Assert.Equal(HttpStatusCode.OK, set.StatusCode);
        Assert.True(store.Load().Projects["Car"].AutoEnable);
        Assert.Equal(HttpStatusCode.NotFound,
            (await SendAsync(HttpMethod.Post, "/api/projects/nope/auto-enable", cookie, new { autoEnable = true })).StatusCode);
    }

    [Fact]
    public async Task Nexus_ui_gets_a_working_link_from_the_owner_over_the_control_pipe()
    {
        string? opened = null;
        var output = new StringWriter();

        var code = await UiCommand.RunAsync(new ControlClient(names), output, new StringWriter(),
            startManager: () => throw new InvalidOperationException("must not start a second Manager"),
            openBrowser: url => { opened = url; return true; });

        Assert.Equal(0, code);
        Assert.StartsWith(window.BaseUrl + "/?nonce=", opened);
        Assert.Equal(HttpStatusCode.Redirect, (await http.GetAsync(new Uri(opened!).PathAndQuery)).StatusCode);
    }

    [Fact]
    public async Task Nexus_ui_starts_a_manager_when_none_runs()
    {
        var started = false;
        var lonely = new ControlClient(new PipeNames("nexus-test-none-" + Guid.NewGuid().ToString("N")[..8]));

        var code = await UiCommand.RunAsync(lonely, new StringWriter(), new StringWriter(),
            startManager: () => { started = true; return false; }, openBrowser: _ => true);

        Assert.True(started);
        Assert.Equal(1, code);
    }
}
