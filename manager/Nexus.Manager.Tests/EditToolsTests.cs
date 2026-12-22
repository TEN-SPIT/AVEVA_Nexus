using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Nexus.Manager.AddIn;
using Nexus.Manager.Mcp;
using Nexus.Manager.Sessions;

namespace Nexus.Manager.Tests;

public sealed class EditToolsTests : IAsyncLifetime
{
    private static readonly CancellationToken None = CancellationToken.None;
    private const string BlockedMessage =
        "Nexus is in read-only mode in this session: only the user can allow editing, in the Nexus program " +
        "(Permitir edición) or with `nexus edit`";

    private readonly FakeAddIn addIn = new();
    private readonly NexusClient client = new();
    private EditTools tools = null!;

    public Task InitializeAsync()
    {
        tools = Tools(Sessions.Make("sess-1", addIn.Port, token: "tok"));
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        client.Dispose();
        await addIn.DisposeAsync();
    }

    private EditTools Tools(params Registry.Session[] sessions) =>
        new(new SessionSelector(new FixedSessions(sessions)), new PmlOperations(client));

    private const string RunOk = """{"Ok":true,"Errors":[],"Values":{"x":"5"},"Log":"hello"}""";

    private RecordedRequest[] Sent(string path) => addIn.Requests.Where(r => r.Path == path).ToArray();

    [Fact]
    public async Task Run_pml_posts_the_script_with_log_and_the_variables()
    {
        addIn.Ok("/api/PML/Run", RunOk);

        var result = await tools.RunPml("!!x = 5", ["x"], ct: None);

        var request = Assert.Single(addIn.Requests);
        Assert.Equal(("POST", "/api/PML/Run", "tok"), (request.Method, request.Path, request.Token));
        Assert.Equal("""{"script":"!!x = 5","log":true,"return":["x"]}""", request.Body!.ToJsonString());
        Assert.Equal("""{"Ok":true,"Errors":[],"Values":{"x":"5"},"Log":"hello","session":"sess-1"}""",
            result.ToJsonString());
    }

    [Fact]
    public async Task Run_pml_without_variables_sends_no_return_and_fills_the_python_shape()
    {
        addIn.Ok("/api/PML/Run", """{"Errors":["PML command failed: X  [E3D: bad]"],"Warnings":["w1"],"Violations":[]}""");

        var result = await tools.RunPml("X", ct: None);

        Assert.False(addIn.Requests.Single().Body!.AsObject().ContainsKey("return"));
        Assert.False((bool?)result["Ok"]);
        Assert.Equal(EditTools.NotCaptured, (string?)result["Log"]);
        Assert.Equal("{}", result["Values"]!.ToJsonString());
        Assert.Equal("w1", (string?)result["Warnings"]?[0]);
        Assert.False(result.ContainsKey("Violations")); // empty: left out, as Python does
    }

    [Fact]
    public async Task Pml_eval_assigns_temporary_globals_and_deletes_them()
    {
        addIn.Ok("/api/PML/Run", """{"Ok":true,"Errors":[],"Values":{},"Log":""}""");

        var result = await tools.PmlEval(["1 + 2", " NAME OF /SITE-A "], ct: None);

        var runs = Sent("/api/PML/Run");
        Assert.Equal(2, runs.Length);
        var names = runs[0].Body!["return"]!.AsArray().Select(n => (string)n!).ToArray();
        Assert.Equal(2, names.Length);
        Assert.All(names, n => Assert.Matches("^mcpEval[0-9a-f]{6}x[12]$", n));
        Assert.Equal($"!!{names[0]} = 1 + 2\n!!{names[1]} = NAME OF /SITE-A", (string?)runs[0].Body!["script"]);
        Assert.Equal($"!!{names[0]}.delete()\n!!{names[1]}.delete()", (string?)runs[1].Body!["script"]);
        Assert.Equal("""{"values":[null,null],"ok":true}""", result.ToJsonString());
    }

    [Fact]
    public async Task Pml_eval_adds_the_errors_and_the_log_when_it_failed()
    {
        addIn.Ok("/api/PML/Run", """{"Ok":false,"Errors":["bad"],"Values":{},"Log":"log","Violations":["v"]}""");

        var result = await tools.PmlEval(["1", "2"], ct: None);

        Assert.Equal("""{"values":[null,null],"ok":false,"errors":["bad"],"log":"log","Violations":["v"]}""",
            result.ToJsonString());
    }

    [Theory]
    [InlineData("a; b")]
    [InlineData("a\nb")]
    [InlineData(" ")]
    public async Task Pml_eval_refuses_bad_expressions_before_calling(string expression)
    {
        await Assert.ThrowsAsync<McpException>(() => tools.PmlEval([expression], ct: None));
        Assert.Empty(addIn.Requests);
    }

    [Fact]
    public async Task Pml_eval_refuses_more_than_20_expressions()
    {
        var error = await Assert.ThrowsAsync<McpException>(() =>
            tools.PmlEval(Enumerable.Repeat("1", 21).ToArray(), ct: None));
        Assert.Equal("At most 20 expressions per call.", error.Message);
        Assert.Empty(addIn.Requests);
    }

    [Fact]
    public async Task Call_pml_function_quotes_the_arguments_and_returns_the_value()
    {
        addIn.Ok("/api/PML/Run", """{"Ok":true,"Errors":[],"Values":{},"Log":"done"}""");
        var args = JsonNode.Parse("""["abc", 3, 2.5, 2.0, true, false, -4, 0.00001]""")!.AsArray().ToArray();

        var result = await tools.CallPmlFunction("!!mcpecho", args, ct: None);

        var runs = Sent("/api/PML/Run");
        var variable = (string)runs[0].Body!["return"]![0]!;
        Assert.Matches("^mcpCall[0-9a-f]{6}$", variable);
        Assert.Equal($"!!{variable} = !!mcpecho(|abc|, 3, 2.5, 2.0, true, false, -4, 0.00001)",
            (string?)runs[0].Body!["script"]);
        Assert.Equal($"!!{variable}.delete()", (string?)runs[1].Body!["script"]);
        Assert.Equal("done", (string?)result["log"]);
        Assert.True(result.ContainsKey("value"));
    }

    [Fact]
    public async Task Call_pml_function_without_return_value_runs_the_bare_call_once()
    {
        addIn.Ok("/api/PML/Run", RunOk);

        var result = await tools.CallPmlFunction("mcpdo", returns: false, ct: None);

        var run = Assert.Single(Sent("/api/PML/Run"));
        Assert.Equal("!!mcpdo()", (string?)run.Body!["script"]);
        Assert.False(run.Body!.AsObject().ContainsKey("return"));
        Assert.False(result.ContainsKey("value"));
    }

    [Theory]
    [InlineData("mcp.echo", "[]")]
    [InlineData("mcpecho(1)", "[]")]
    [InlineData("mcpecho", """["a|b"]""")]
    [InlineData("mcpecho", """["$x"]""")]
    [InlineData("mcpecho", """[[1]]""")]
    [InlineData("mcpecho", """[{"a":1}]""")]
    [InlineData("mcpecho", """[null]""")]
    public async Task Call_pml_function_refuses_bad_names_and_arguments_before_calling(string name, string args)
    {
        await Assert.ThrowsAsync<McpException>(() =>
            tools.CallPmlFunction(name, JsonNode.Parse(args)!.AsArray().ToArray(), ct: None));
        Assert.Empty(addIn.Requests);
    }

    [Fact]
    public async Task Save_work_posts_the_database()
    {
        addIn.Ok("/api/Work/Save", """{"saved":"EQ/DESI","claimsReleased":true}""");

        var result = await tools.SaveWork("EQ/DESI", ct: None);

        var request = Assert.Single(addIn.Requests);
        Assert.Equal(("POST", "/api/Work/Save"), (request.Method, request.Path));
        Assert.Equal("""{"db":"EQ/DESI"}""", request.Body!.ToJsonString());
        Assert.True((bool?)result?["claimsReleased"]);
    }

    [Fact]
    public async Task Sandbox_tools_use_the_sandbox_routes()
    {
        addIn.Ok("/api/Sandbox/Save", """{"path":"fnc/mcpecho.pmlfnc"}""");
        addIn.Ok("/api/Sandbox/Delete", """{"deleted":true}""");
        addIn.Ok("/api/Sandbox/List", """{"files":[]}""");

        await tools.SavePml("function", "mcpecho", "define function !!mcpecho()\nendfunction", ct: None);
        await tools.DeletePml("function", "mcpecho", ct: None);
        var listing = await tools.ListPml(ct: None);

        var requests = addIn.Requests.ToArray();
        Assert.Equal(("POST", "/api/Sandbox/Save"), (requests[0].Method, requests[0].Path));
        Assert.Equal("""{"kind":"function","name":"mcpecho","content":"define function !!mcpecho()\nendfunction"}""",
            requests[0].Body!.ToJsonString());
        Assert.Equal(("POST", "/api/Sandbox/Delete"), (requests[1].Method, requests[1].Path));
        Assert.Equal("""{"kind":"function","name":"mcpecho"}""", requests[1].Body!.ToJsonString());
        Assert.Equal(("GET", "/api/Sandbox/List"), (requests[2].Method, requests[2].Path));
        Assert.Equal("""{"files":[]}""", listing!.ToJsonString());
    }

    public static TheoryData<string, string> PmlTools => new()
    {
        { "run_pml", "/api/PML/Run" },
        { "pml_eval", "/api/PML/Run" },
        { "call_pml_function", "/api/PML/Run" },
        { "save_work", "/api/Work/Save" },
    };

    private Task Call(string tool) => tool switch
    {
        "run_pml" => tools.RunPml("NEW ZONE /Z", ct: None),
        "pml_eval" => tools.PmlEval(["1"], ct: None),
        "call_pml_function" => tools.CallPmlFunction("mcpecho", ct: None),
        "save_work" => tools.SaveWork("EQ/DESI", ct: None),
        "save_pml" => tools.SavePml("function", "mcpx", "x", ct: None),
        "delete_pml" => tools.DeletePml("function", "mcpx", ct: None),
        _ => throw new ArgumentException(tool),
    };

    [Theory]
    [MemberData(nameof(PmlTools))]
    public async Task A_read_only_session_is_refused_by_the_add_in_with_how_to_allow_editing(string tool, string path)
    {
        addIn.Routes[path] = (403, $$"""{"Success":false,"Error":"Forbidden","Message":"{{BlockedMessage}}"}""");

        var error = await Assert.ThrowsAsync<NexusException>(() => Call(tool));

        Assert.Equal($"Nexus 403: {BlockedMessage}", error.Message);
        Assert.Equal(403, error.Status);
    }

    [Fact]
    public async Task Pml_eval_refused_by_the_add_in_still_tries_the_cleanup_and_reports_the_refusal()
    {
        addIn.Routes["/api/PML/Run"] = (403, $$"""{"Success":false,"Message":"{{BlockedMessage}}"}""");

        var error = await Assert.ThrowsAsync<NexusException>(() => tools.PmlEval(["1"], ct: None));

        Assert.Equal($"Nexus 403: {BlockedMessage}", error.Message);
        Assert.Equal(2, Sent("/api/PML/Run").Length); // the run, then the best-effort cleanup
    }

    [Theory]
    [InlineData("run_pml", "/api/PML/Run", 403, "Database EQ/DESI is not open for writing")]
    [InlineData("save_work", "/api/Work/Save", 403, "Database EQ/DESI is not open for writing")]
    [InlineData("save_pml", "/api/Sandbox/Save", 400, "Name must start with mcp")]
    [InlineData("delete_pml", "/api/Sandbox/Delete", 404, "No such file")]
    [InlineData("run_pml", "/api/PML/Run", 409, "Violation: Nexus switched to read-only")]
    public async Task Add_in_refusals_reach_the_model_unchanged_and_are_sent_once(string tool, string path, int status,
        string reason)
    {
        addIn.Routes[path] = (status, $$"""{"Success":false,"Error":"Forbidden","Message":"{{reason}}"}""");

        var error = await Assert.ThrowsAsync<NexusException>(() => Call(tool));

        Assert.Equal($"Nexus {status}: {reason}", error.Message);
        Assert.Single(addIn.Requests);
    }

    [Fact]
    public async Task Each_tool_goes_to_the_session_it_names()
    {
        await using var other = new FakeAddIn();
        other.Ok("/api/Sandbox/List", """{"files":["b"]}""");
        addIn.Ok("/api/Sandbox/List", """{"files":["a"]}""");
        tools = Tools(Sessions.Make("sess-a", addIn.Port), Sessions.Make("sess-b", other.Port, project: "OTHER"));

        Assert.Equal("b", (string?)(await tools.ListPml("sess-b", None))?["files"]?[0]);
        Assert.Equal("a", (string?)(await tools.ListPml("sess-a", None))?["files"]?[0]);
        await Assert.ThrowsAsync<McpException>(() => tools.ListPml(ct: None)); // two sessions, none named
    }

    [Fact]
    public async Task A_session_with_nexus_off_is_refused_without_any_call()
    {
        tools = Tools(Sessions.Make("sess-off", addIn.Port) with { Enabled = false, Port = 0, BaseUrl = "" });

        var error = await Assert.ThrowsAsync<McpException>(() => tools.RunPml("X", ct: None));

        Assert.Contains("Nexus is off", error.Message);
        Assert.Empty(addIn.Requests);
    }

    [Fact]
    public async Task A_dropped_connection_is_not_repeated_for_a_write()
    {
        using var dropping = new DroppingServer();
        tools = Tools(Sessions.Make("sess-drop", dropping.Port));

        var error = await Assert.ThrowsAsync<NexusException>(() => tools.RunPml("X", ct: None));

        Assert.Contains("NOT retried", error.Message);
        Assert.Equal(1, dropping.Accepted);
    }

    [Fact]
    public async Task A_dropped_connection_is_repeated_once_for_a_read()
    {
        using var dropping = new DroppingServer();
        var session = Sessions.Make("sess-drop", dropping.Port);

        await Assert.ThrowsAsync<NexusException>(() => client.CallAsync(session, HttpMethod.Get, "/api/Session/Info"));

        Assert.True(dropping.Accepted > 1);
    }

    [Theory]
    [InlineData(nameof(EditTools.RunPml), false)]
    [InlineData(nameof(EditTools.PmlEval), false)]
    [InlineData(nameof(EditTools.CallPmlFunction), false)]
    [InlineData(nameof(EditTools.SaveWork), true)]
    [InlineData(nameof(EditTools.SavePml), true)]
    [InlineData(nameof(EditTools.DeletePml), true)]
    public void Write_tools_are_annotated_destructive(string method, bool idempotent)
    {
        var tool = typeof(EditTools).GetMethod(method)!.GetCustomAttribute<McpServerToolAttribute>()!;
        Assert.False(tool.ReadOnly);
        Assert.True(tool.Destructive);
        Assert.Equal(idempotent, tool.Idempotent);
        Assert.False(tool.OpenWorld);
    }

    [Fact]
    public void List_pml_is_annotated_read_only()
    {
        var tool = typeof(EditTools).GetMethod(nameof(EditTools.ListPml))!.GetCustomAttribute<McpServerToolAttribute>()!;
        Assert.True(tool.ReadOnly);
        Assert.False(tool.Destructive);
    }

    [Fact]
    public void Tool_names_are_those_of_the_python_server_and_each_takes_an_optional_session()
    {
        var methods = typeof(EditTools).GetMethods()
            .Where(m => m.GetCustomAttribute<McpServerToolAttribute>() is not null).ToList();
        Assert.Equal(
            ["call_pml_function", "delete_pml", "list_pml", "pml_eval", "run_pml", "save_pml", "save_work"],
            methods.Select(m => m.GetCustomAttribute<McpServerToolAttribute>()!.Name).Order());
        foreach (var method in methods)
            Assert.True(method.GetParameters().Single(p => p.Name == "session").HasDefaultValue, method.Name);
    }

    [Theory]
    [InlineData("12", "12")]
    [InlineData("-4", "-4")]
    [InlineData("0.5", "0.5")]
    [InlineData("1e-05", "0.00001")]
    [InlineData("3.0", "3.0")]
    [InlineData("true", "true")]
    [InlineData("\"x y\"", "|x y|")]
    public void Pml_literals_match_the_python_server(string json, string literal) =>
        Assert.Equal(literal, PmlOperations.PmlLiteral(JsonNode.Parse(json)));
}

/// <summary>Accepts connections and closes each one at once, before any answer.</summary>
internal sealed class DroppingServer : IDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private int accepted;

    public DroppingServer()
    {
        listener.Start();
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _ = Task.Run(async () =>
        {
            while (true)
            {
                Socket socket;
                try
                {
                    socket = await listener.AcceptSocketAsync();
                }
                catch (Exception)
                {
                    return;
                }
                Interlocked.Increment(ref accepted);
                var buffer = new byte[4096];
                try
                {
                    await socket.ReceiveAsync(buffer, SocketFlags.None); // read the request, then drop
                }
                catch (SocketException)
                {
                }
                socket.LingerState = new LingerOption(true, 0);
                socket.Close();
            }
        });
    }

    public int Port { get; }

    public int Accepted => Volatile.Read(ref accepted);

    public void Dispose() => listener.Stop();
}
