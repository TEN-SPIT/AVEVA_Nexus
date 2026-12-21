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

    // ---- protocol v2: presence, enabled, endpoint updates ----

    private const string RegisterOff = """
        {"type":"register","sessionId":"s2","pid":43,"enabled":false,"port":null,"baseUrl":null,"token":null,
         "project":"DEMO","mdb":"/DEMO","module":"DESIGN","graphical":true,"writable":false}
        """;

    [Fact]
    public void V1_register_without_enabled_is_on()
    {
        handler.Handle(Register);

        Assert.True(Assert.Single(registry.Live()).Enabled);
    }

    [Fact]
    public void Register_with_enabled_false_needs_no_port_and_drops_any_endpoint()
    {
        Assert.Equal(PipeMessage.Ack("s2"), handler.Handle(RegisterOff.ReplaceLineEndings("")));
        Assert.Equal(PipeMessage.Ack("s3"), handler.Handle(
            """{"type":"register","sessionId":"s3","pid":44,"enabled":false,"port":5555,"token":"x"}"""));

        foreach (var session in registry.Live())
        {
            Assert.False(session.Enabled);
            Assert.Null(session.Port);
            Assert.Null(session.BaseUrl);
            Assert.Null(session.Token);
        }
        Assert.Equal(2, registry.Live().Count);
    }

    [Fact]
    public void Register_with_enabled_true_still_needs_a_port()
    {
        Assert.Equal("error", handler.Handle("""{"type":"register","sessionId":"s","pid":1,"enabled":true}""")?.Type);
        Assert.Empty(registry.Live());
    }

    [Fact]
    public void Update_turns_nexus_on_then_off()
    {
        handler.Handle(RegisterOff);

        Assert.Null(handler.Handle(
            """{"type":"update","sessionId":"s2","enabled":true,"port":5300,"baseUrl":"http://localhost:5300/","token":"tk"}"""));
        var on = Assert.Single(registry.Live());
        Assert.Equal((true, 5300, "http://localhost:5300", "tk"), (on.Enabled, on.Port, on.BaseUrl, on.Token));

        // Null fields are "unchanged", as the add-in (Newtonsoft, nulls included) sends them.
        Assert.Null(handler.Handle(
            """{"type":"update","sessionId":"s2","enabled":null,"port":null,"baseUrl":null,"token":null,"writable":true}"""));
        var same = Assert.Single(registry.Live());
        Assert.Equal((true, 5300, "http://localhost:5300", "tk", true), (same.Enabled, same.Port, same.BaseUrl, same.Token, same.Writable));

        Assert.Null(handler.Handle("""{"type":"update","sessionId":"s2","enabled":false}"""));
        var off = Assert.Single(registry.Live());
        Assert.Equal((false, (int?)null, (string?)null, (string?)null), (off.Enabled, off.Port, off.BaseUrl, off.Token));
    }

    [Fact]
    public void Update_enabled_without_any_port_or_with_a_remote_url_is_an_error_and_changes_nothing()
    {
        handler.Handle(RegisterOff);

        Assert.Equal("error", handler.Handle("""{"type":"update","sessionId":"s2","enabled":true}""")?.Type);
        Assert.Equal("error", handler.Handle(
            """{"type":"update","sessionId":"s2","enabled":true,"port":5300,"baseUrl":"http://10.0.0.5:5300"}""")?.Type);
        Assert.False(Assert.Single(registry.Live()).Enabled);
    }

    [Fact]
    public void Update_with_a_new_port_moves_the_endpoint()
    {
        handler.Handle(Register);

        handler.Handle("""{"type":"update","sessionId":"s1","port":5400}""");

        var session = Assert.Single(registry.Live());
        Assert.Equal((5400, "http://localhost:5400"), (session.Port, session.BaseUrl));
    }

    [Fact]
    public void Callbacks_report_register_result_and_removal()
    {
        var registered = new List<Session>();
        var removed = new List<string>();
        var results = new List<PipeMessage>();
        var h = new RegistrationHandler(registry, registered.Add, removed.Add, results.Add);

        h.Handle(RegisterOff);
        h.Handle("""{"type":"result","id":"c1","ok":false,"message":"refused","url":null}""");
        h.Close();

        Assert.False(Assert.Single(registered).Enabled);
        Assert.Equal(("c1", false, "refused"), (results[0].Id, results[0].Ok, results[0].Message));
        Assert.Equal(["s2"], removed);
        Assert.Equal("error", h.Handle("""{"type":"result","ok":true}""")?.Type);
    }
}
