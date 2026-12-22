using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using Nexus.Contracts;
using Nexus.Manager.Registry;

namespace Nexus.Manager.Tests;

// Messages built with the add-in's contract classes and serialized as the add-in does (Newtonsoft, camelCase,
// nulls included) must be understood by the Manager's registry.
public class ContractCompatibilityTests
{
    private static readonly JsonSerializerSettings AddInSettings = new()
    {
        ContractResolver = new CamelCasePropertyNamesContractResolver(),
        Formatting = Formatting.None,
    };

    private readonly SessionRegistry registry = new(new FakeClock(), new FakeProcesses());

    private static string Wire(ManagerMessage message) => JsonConvert.SerializeObject(message, AddInSettings);

    [Fact]
    public void Register_update_and_bye_from_the_add_in_are_accepted()
    {
        var handler = new RegistrationHandler(registry);
        var register = new RegisterMessage
        {
            SessionId = "abc", Pid = 77, Port = 50123, BaseUrl = "http://localhost:50123/",
            Project = "DEMO", Mdb = "/DEMO", Module = "PARAGON", User = "SYSTEM", Graphical = true,
        };

        Assert.Equal(PipeMessage.Ack("abc"), handler.Handle(Wire(register)));
        var session = Assert.Single(registry.Live());
        Assert.Equal(("DEMO", "PARAGON", 50123), (session.Project, session.Module, session.Port));
        Assert.Null(session.Token);

        Assert.Null(handler.Handle(Wire(new HeartbeatMessage { SessionId = "abc" })));
        handler.Handle(Wire(new UpdateMessage { SessionId = "abc", Module = "DESIGN", Mdb = "/DEMO", Writable = false, Port = 50123 }));
        Assert.Equal("DESIGN", Assert.Single(registry.Live()).Module);

        handler.Handle(Wire(new UpdateMessage { SessionId = "abc", Enabled = false, Error = "why" }));
        var off = Assert.Single(registry.Live());
        Assert.Equal((false, "why", "DESIGN"), (off.Enabled, off.LastError, off.Module));
        Assert.Equal(PipeMessage.Switch("abc", true).Type, new EnableMessage().Type);
        Assert.Equal(PipeMessage.Switch("abc", false).Type, new DisableMessage().Type);

        handler.Handle(Wire(new ByeMessage { SessionId = "abc" }));
        Assert.Empty(registry.Live());
    }
}
