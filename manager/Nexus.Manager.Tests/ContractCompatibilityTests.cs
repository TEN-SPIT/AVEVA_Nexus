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
            SessionId = "abc", Pid = 77, Enabled = true, Port = 50123, BaseUrl = "http://localhost:50123/",
            Project = "DEMO", Mdb = "/DEMO", Module = "PARAGON", User = "SYSTEM", Graphical = true,
        };

        Assert.Equal(PipeMessage.Ack("abc"), handler.Handle(Wire(register)));
        var session = Assert.Single(registry.Live());
        Assert.Equal(("DEMO", "PARAGON", 50123), (session.Project, session.Module, session.Port));
        Assert.Null(session.Token);

        Assert.Null(handler.Handle(Wire(new HeartbeatMessage { SessionId = "abc" })));
        handler.Handle(Wire(new UpdateMessage { SessionId = "abc", Module = "DESIGN", Mdb = "/DEMO", Writable = false }));
        Assert.Equal("DESIGN", Assert.Single(registry.Live()).Module);

        handler.Handle(Wire(new ByeMessage { SessionId = "abc" }));
        Assert.Empty(registry.Live());
    }
    [Fact]
    public void V2_presence_then_enable_update_from_the_add_in_is_understood()
    {
        var handler = new RegistrationHandler(registry);
        var register = new RegisterMessage { SessionId = "p1", Pid = 9, Enabled = false, Project = "DEMO", Module = "DESIGN" };

        Assert.Equal(PipeMessage.Ack("p1"), handler.Handle(Wire(register)));
        var off = Assert.Single(registry.Live());
        Assert.False(off.Enabled);
        Assert.Null(off.Port);

        handler.Handle(Wire(new UpdateMessage
        {
            SessionId = "p1", Enabled = true, Port = 50200, BaseUrl = "http://localhost:50200/", Module = "DESIGN", Mdb = "/DEMO",
        }));
        var on = Assert.Single(registry.Live());
        Assert.True(on.Enabled);
        Assert.Equal((int?)50200, on.Port);
        Assert.Equal("http://localhost:50200", on.BaseUrl.TrimEnd('/'));
    }

    [Fact]
    public void Manager_commands_read_as_the_add_in_reads_them_and_results_come_back()
    {
        var sent = System.Text.Json.JsonSerializer.Serialize(
            new PipeMessage { Type = "command", Id = "c1", Command = "setWritable", Writable = true }, Json.Options);
        var command = JsonConvert.DeserializeObject<CommandMessage>(sent, AddInSettings)!;
        Assert.Equal(("command", "c1", ManagerCommands.SetWritable, (bool?)true), (command.Type, command.Id, command.Command, command.Writable));

        var result = Wire(new ResultMessage { Id = "c1", Ok = false, Message = "refused" });
        var read = System.Text.Json.JsonSerializer.Deserialize<PipeMessage>(result, Json.Options)!;
        Assert.Equal(("result", "c1", (bool?)false, "refused"), (read.Type, read.Id, read.Ok, read.Message));
    }
}
