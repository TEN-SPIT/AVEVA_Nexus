using System.Text.Json;
using Nexus.Manager.Registry;

namespace Nexus.Manager.Tests;

public class RegistryTests
{
    private readonly FakeClock clock = new();
    private readonly FakeProcesses processes = new();
    private readonly SessionRegistry registry;
    private readonly RegistrationHandler handler;

    public RegistryTests()
    {
        registry = new SessionRegistry(clock, processes);
        handler = new RegistrationHandler(registry);
    }

    private const string Register = """
        {"type":"register","sessionId":"s1","launchId":null,"pid":42,"port":5123,"baseUrl":"http://localhost:5123",
         "token":"t0k","project":"DEMO","mdb":"/DEMO","module":"DESIGN","user":"SYSTEM","e3dVersion":"3.1",
         "graphical":true,"writable":false,"addinVersion":"1.2.3","futureField":{"x":1}}
        """;

    [Fact]
    public void Register_acks_and_stores_every_field()
    {
        var reply = handler.Handle(Register.ReplaceLineEndings(""));

        Assert.Equal(PipeMessage.Ack("s1"), reply);
        var session = Assert.Single(registry.Live());
        Assert.Equal(("s1", 42, 5123, "http://localhost:5123", "t0k"), (session.SessionId, session.Pid, session.Port, session.BaseUrl, session.Token));
        Assert.Equal(("DEMO", "/DEMO", "DESIGN", "SYSTEM", "3.1", "1.2.3"), (session.Project, session.Mdb, session.Module, session.User, session.E3dVersion, session.AddinVersion));
        Assert.True(session.Graphical);
        Assert.False(session.Writable);
        Assert.Equal(clock.Now, session.RegisteredAt);
    }

    [Fact]
    public void Ack_is_camel_case_json_without_nulls()
    {
        Assert.Equal("""{"type":"ack","sessionId":"s1"}""", JsonSerializer.Serialize(PipeMessage.Ack("s1"), Json.Options));
    }

    [Fact]
    public void Missing_base_url_defaults_to_localhost_port()
    {
        handler.Handle("""{"type":"register","sessionId":"s1","pid":1,"port":6000}""");

        Assert.Equal("http://localhost:6000", Assert.Single(registry.Live()).BaseUrl);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[1,2]")]
    [InlineData("""{"type":"register","pid":1,"port":5000}""")]
    [InlineData("""{"type":"register","sessionId":"s","port":5000}""")]
    [InlineData("""{"type":"register","sessionId":"s","pid":1}""")]
    [InlineData("""{"type":"register","sessionId":"s","pid":1,"port":5000,"baseUrl":"http://10.0.0.5:5000"}""")]
    [InlineData("""{"type":"dance","sessionId":"s"}""")]
    [InlineData("""{"type":"heartbeat","sessionId":"nobody"}""")]
    public void Invalid_lines_get_an_error_and_register_nothing(string line)
    {
        var reply = handler.Handle(line);

        Assert.Equal("error", reply?.Type);
        Assert.False(string.IsNullOrEmpty(reply?.Message));
        Assert.Empty(registry.Live());
    }

    [Fact]
    public void Update_changes_module_mdb_and_writable()
    {
        handler.Handle(Register);

        Assert.Null(handler.Handle("""{"type":"update","sessionId":"s1","module":"DRAW","mdb":"/OTHER","writable":true}"""));

        var session = Assert.Single(registry.Live());
        Assert.Equal(("DRAW", "/OTHER", true), (session.Module, session.Mdb, session.Writable));
    }

    [Fact]
    public void A_session_with_nexus_off_registers_without_a_port_and_comes_on_with_an_update()
    {
        Assert.Equal("ack", handler.Handle("""{"type":"register","sessionId":"s1","pid":1,"port":0,"baseUrl":null,"enabled":false}""")?.Type);
        var off = Assert.Single(registry.Live());
        Assert.Equal((false, 0, ""), (off.Enabled, off.Port, off.BaseUrl));

        Assert.Equal("error", handler.Handle("""{"type":"update","sessionId":"s1","enabled":true,"port":5000,"baseUrl":"http://10.0.0.5:5000"}""")?.Type);
        Assert.False(Assert.Single(registry.Live()).Enabled);

        Assert.Null(handler.Handle("""{"type":"update","sessionId":"s1","enabled":true,"port":5000,"baseUrl":"http://localhost:5000/"}"""));
        var on = Assert.Single(registry.Live());
        Assert.Equal((true, 5000, "http://localhost:5000"), (on.Enabled, on.Port, on.BaseUrl));
    }

    [Fact]
    public async Task Switch_asks_the_add_in_and_waits_for_its_update()
    {
        var sent = new List<PipeMessage>();
        RegistrationHandler? linked = null;
        linked = new RegistrationHandler(registry, (m, _) =>
        {
            sent.Add(m);
            linked!.Handle("""{"type":"update","sessionId":"s1","enabled":false,"port":0,"baseUrl":null,"error":null}""");
            return Task.CompletedTask;
        });
        linked.Handle(Register.ReplaceLineEndings(""));

        var session = await registry.SwitchAsync("s1", false, TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.False(session.Enabled);
        Assert.Equal(PipeMessage.Switch("s1", false), Assert.Single(sent));
        await registry.SwitchAsync("s1", false, TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.Single(sent); // already off: nothing to ask
    }

    [Fact]
    public async Task A_background_session_is_never_switched_off()
    {
        var sent = new List<PipeMessage>();
        new RegistrationHandler(registry, (m, _) => { sent.Add(m); return Task.CompletedTask; })
            .Handle(Register.Replace("\"graphical\":true", "\"graphical\":false").ReplaceLineEndings(""));

        var e = await Assert.ThrowsAsync<InvalidOperationException>(
            () => registry.SwitchAsync("s1", false, TimeSpan.FromSeconds(1), CancellationToken.None));

        Assert.Contains("close it instead", e.Message);
        Assert.Empty(sent);
    }

    [Fact]
    public async Task Switch_reports_the_reason_silence_and_unknown_sessions()
    {
        RegistrationHandler? linked = null;
        linked = new RegistrationHandler(registry, (_, _) =>
        {
            linked!.Handle("""{"type":"update","sessionId":"s1","enabled":true,"port":5123,"error":"a run is active"}""");
            return Task.CompletedTask;
        });
        linked.Handle(Register.ReplaceLineEndings(""));
        async Task<string> Fail(string id, int ms) => (await Assert.ThrowsAsync<InvalidOperationException>(
            () => registry.SwitchAsync(id, false, TimeSpan.FromMilliseconds(ms), CancellationToken.None))).Message;

        Assert.Equal("a run is active", await Fail("s1", 5000));
        Assert.Contains("No session", await Fail("nobody", 100));
        new RegistrationHandler(registry, (_, _) => Task.CompletedTask).Handle(Register.ReplaceLineEndings(""));
        Assert.Contains("did not confirm", await Fail("s1", 100));
    }

    [Fact]
    public async Task Access_asks_the_add_in_for_edit_and_waits_until_it_is_writable()
    {
        var sent = new List<PipeMessage>();
        RegistrationHandler? linked = null;
        linked = new RegistrationHandler(registry, (m, _) =>
        {
            sent.Add(m);
            linked!.Handle($$"""{"type":"update","sessionId":"s1","enabled":true,"port":5123,"baseUrl":"http://localhost:5123","writable":{{(m.Writable == true ? "true" : "false")}}}""");
            return Task.CompletedTask;
        });
        linked.Handle(Register.ReplaceLineEndings(""));

        var session = await registry.SetAccessAsync("s1", true, TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.True(session.Writable);
        Assert.Equal(PipeMessage.Access("s1", true), Assert.Single(sent));
        session = await registry.SetAccessAsync("s1", false, TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.False(session.Writable);
    }

    [Fact]
    public async Task Edit_is_refused_while_Nexus_is_off()
    {
        handler.Handle(Register);
        handler.Handle("""{"type":"update","sessionId":"s1","enabled":false,"port":0}""");

        var e = await Assert.ThrowsAsync<InvalidOperationException>(
            () => registry.SetAccessAsync("s1", true, TimeSpan.FromSeconds(1), CancellationToken.None));
        Assert.Contains("switch it on first", e.Message);
    }

    [Fact]
    public void Bye_drops_the_session()
    {
        handler.Handle(Register);

        handler.Handle("""{"type":"bye","sessionId":"s1"}""");

        Assert.Empty(registry.Live());
    }

    [Fact]
    public void Closing_the_pipe_drops_its_sessions()
    {
        handler.Handle(Register);

        handler.Close();

        Assert.Empty(registry.Live());
    }

    [Fact]
    public void Another_connection_cannot_touch_a_session()
    {
        handler.Handle(Register);
        var other = new RegistrationHandler(registry);

        Assert.Equal("error", other.Handle("""{"type":"bye","sessionId":"s1"}""")?.Type);
        Assert.Single(registry.Live());
    }

    [Fact]
    public void Silent_session_is_hidden_after_15_s_and_back_on_heartbeat()
    {
        handler.Handle(Register);

        clock.Advance(TimeSpan.FromSeconds(14));
        Assert.Single(registry.Live());
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Empty(registry.Live());

        handler.Handle("""{"type":"heartbeat","sessionId":"s1"}""");
        Assert.Single(registry.Live());
    }

    [Fact]
    public void Heartbeat_keeps_the_session_alive()
    {
        handler.Handle(Register);
        for (var i = 0; i < 10; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(5));
            handler.Handle("""{"type":"heartbeat","sessionId":"s1"}""");
        }

        Assert.Single(registry.Live());
    }

    [Fact]
    public void Session_of_a_dead_process_is_removed()
    {
        handler.Handle(Register);

        processes.Dead.Add(42);

        Assert.Empty(registry.Live());
        processes.Dead.Clear();
        Assert.Empty(registry.Live());
    }
}
