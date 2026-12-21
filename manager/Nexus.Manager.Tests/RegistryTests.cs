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
}
