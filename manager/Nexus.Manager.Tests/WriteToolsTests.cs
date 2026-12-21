using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Manager.Pipes;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Nexus.Manager.AddIn;
using Nexus.Manager.Mcp;
using Nexus.Manager.Sessions;

namespace Nexus.Manager.Tests;

public sealed class WriteToolsTests : IAsyncLifetime
{
    private static readonly CancellationToken None = CancellationToken.None;
    private readonly FakeAddIn addIn = new();
    private NexusClient client = new();
    private WriteTools tools = null!;

    public Task InitializeAsync()
    {
        Use(writable: true);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        client.Dispose();
        await addIn.DisposeAsync();
    }

    private void Use(bool writable, NexusClientOptions? options = null)
    {
        if (options is not null)
        {
            client.Dispose();
            client = new NexusClient(options);
        }
        var source = new FixedSessions(Sessions.Make("sess-1", addIn.Port, token: "tok", writable: writable));
        tools = new WriteTools(new SessionSelector(source), new PmlOperations(client));
    }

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
        Assert.Equal("""{"Ok":true,"Errors":[],"Values":{"x":"5"},"Log":"hello"}""", result.ToJsonString());
    }

    [Fact]
    public async Task Run_pml_without_variables_sends_no_return_and_fills_the_python_shape()
    {
        addIn.Ok("/api/PML/Run", """{"Errors":["PML command failed: X  [E3D: bad]"],"Warnings":["w1"],"Violations":[]}""");

        var result = await tools.RunPml("X", ct: None);

        Assert.False(addIn.Requests.Single().Body!.AsObject().ContainsKey("return"));
        Assert.False((bool?)result["Ok"]);
        Assert.Equal(PmlOperations.NotCaptured, (string?)result["Log"]);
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
    public async Task Call_pml_function_quotes_the_arguments_and_returns_the_value()
    {
        addIn.Ok("/api/PML/Run", """{"Ok":true,"Errors":[],"Values":{},"Log":"done"}""");
        var args = JsonNode.Parse("""["abc", 3, 2.5, 2.0, true, false, -4]""")!.AsArray().ToArray();

        var result = await tools.CallPmlFunction("!!mcpecho", args, ct: None);

        var runs = Sent("/api/PML/Run");
        var variable = (string)runs[0].Body!["return"]![0]!;
        Assert.Matches("^mcpCall[0-9a-f]{6}$", variable);
        Assert.Equal($"!!{variable} = !!mcpecho(|abc|, 3, 2.5, 2.0, true, false, -4)", (string?)runs[0].Body!["script"]);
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

    public static TheoryData<string> WriteToolNames => ["run_pml", "pml_eval", "call_pml_function", "save_work", "save_pml", "delete_pml"];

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
    [MemberData(nameof(WriteToolNames))]
    public async Task A_read_only_session_is_refused_without_any_http_call(string tool)
    {
        Use(writable: false);

        var error = await Assert.ThrowsAsync<McpException>(() => Call(tool));

        Assert.Equal(
            "Session sess-1 (DEMO/DESIGN, mdb /DEMO) is read-only. Ask the person to switch it to Edición in the " +
            "Manager window (nexus ui); it cannot be done from here.", error.Message);
        Assert.Empty(addIn.Requests);
    }

    [Fact]
    public async Task List_pml_works_on_a_read_only_session()
    {
        Use(writable: false);
        addIn.Ok("/api/Sandbox/List", """{"files":[]}""");

        await tools.ListPml(ct: None);

        Assert.Single(addIn.Requests);
    }

    [Fact]
    public async Task A_session_with_nexus_off_is_refused_as_before()
    {
        var off = Sessions.Make("sess-off", addIn.Port, writable: true) with { Enabled = false, Port = null, BaseUrl = null };
        tools = new WriteTools(new SessionSelector(new FixedSessions(off)), new PmlOperations(client));

        var error = await Assert.ThrowsAsync<McpException>(() => tools.RunPml("X", ct: None));

        Assert.Contains("Nexus is off", error.Message);
        Assert.Empty(addIn.Requests);
    }

    [Theory]
    [InlineData("run_pml", "/api/PML/Run", 403, "Database EQ/DESI is BLOCKED: grant Write in the panel")]
    [InlineData("save_work", "/api/Work/Save", 403, "Database EQ/DESI is not open for writing")]
    [InlineData("save_pml", "/api/Sandbox/Save", 400, "Name must start with mcp")]
    [InlineData("run_pml", "/api/PML/Run", 409, "Violation: Nexus switched to read-only")]
    public async Task Guard_refusals_reach_the_model_unchanged(string tool, string path, int status, string reason)
    {
        addIn.Routes[path] = (status, $$"""{"Success":false,"Error":"Forbidden","Message":"{{reason}}"}""");

        var error = await Assert.ThrowsAsync<NexusException>(() => Call(tool));

        Assert.Equal($"Nexus {status}: {reason}", error.Message);
        Assert.Equal(status, error.Status);
        Assert.Single(addIn.Requests); // never repeated
    }

    [Fact]
    public async Task Pml_eval_refused_by_the_guard_still_tries_the_cleanup_and_reports_the_refusal()
    {
        addIn.Routes["/api/PML/Run"] = (403, """{"Success":false,"Message":"Nexus is read-only"}""");

        var error = await Assert.ThrowsAsync<NexusException>(() => tools.PmlEval(["1"], ct: None));

        Assert.Equal("Nexus 403: Nexus is read-only", error.Message);
        Assert.Equal(2, Sent("/api/PML/Run").Length); // the run, then the best-effort cleanup
    }

    [Fact]
    public async Task A_pml_run_that_takes_too_long_times_out_with_the_pml_timeout_and_is_not_repeated()
    {
        Use(writable: true, new NexusClientOptions { PmlTimeout = TimeSpan.FromMilliseconds(200) });
        addIn.Ok("/api/PML/Run", RunOk);
        addIn.Delays["/api/PML/Run"] = TimeSpan.FromSeconds(1);

        var error = await Assert.ThrowsAsync<NexusException>(() => tools.RunPml("X", ct: None));

        Assert.Contains("did not answer in time", error.Message);
        Assert.Contains("It may still have run", error.Message);
        Assert.Single(addIn.Requests);
    }

    [Fact]
    public async Task The_pml_timeout_applies_only_to_pml_routes()
    {
        Use(writable: true, new NexusClientOptions { PmlTimeout = TimeSpan.FromMilliseconds(100) });
        addIn.Ok("/api/Work/Save", "{}");
        addIn.Delays["/api/Work/Save"] = TimeSpan.FromMilliseconds(400);

        await tools.SaveWork("EQ/DESI", ct: None); // general Timeout (180 s) applies
    }

    [Fact]
    public void The_service_container_builds_the_write_tools_with_default_timeouts()
    {
        var builder = ManagerServices.CreateBuilder(new PipeNames("nexus-test-di-" + Guid.NewGuid().ToString("N")[..8]));
        builder.Services.AddSingleton<WriteTools>();
        using var provider = builder.Services.BuildServiceProvider();

        Assert.NotNull(provider.GetRequiredService<WriteTools>());
        Assert.Equal(TimeSpan.FromSeconds(180), provider.GetRequiredService<NexusClient>().Options.PmlTimeout);
    }

    [Fact]
    public void Both_timeouts_default_to_180_seconds()
    {
        var options = new NexusClient().Options;
        Assert.Equal(TimeSpan.FromSeconds(180), options.Timeout);
        Assert.Equal(TimeSpan.FromSeconds(180), options.PmlTimeout);
    }

    [Fact]
    public async Task A_dropped_connection_is_not_repeated_for_a_write()
    {
        using var dropping = new DroppingServer();
        var session = Sessions.Make("sess-drop", dropping.Port, writable: true);
        tools = new WriteTools(new SessionSelector(new FixedSessions(session)), new PmlOperations(client));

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

        Assert.True(dropping.Accepted > 1); // the Manager repeats once (and the handler may retry a GET itself)
    }

    [Theory]
    [InlineData(nameof(WriteTools.RunPml), false)]
    [InlineData(nameof(WriteTools.PmlEval), false)]
    [InlineData(nameof(WriteTools.CallPmlFunction), false)]
    [InlineData(nameof(WriteTools.SaveWork), true)]
    [InlineData(nameof(WriteTools.SavePml), true)]
    [InlineData(nameof(WriteTools.DeletePml), true)]
    public void Write_tools_are_annotated_destructive(string method, bool idempotent)
    {
        var tool = typeof(WriteTools).GetMethod(method)!.GetCustomAttribute<McpServerToolAttribute>()!;
        Assert.False(tool.ReadOnly);
        Assert.True(tool.Destructive);
        Assert.Equal(idempotent, tool.Idempotent);
        Assert.False(tool.OpenWorld);
    }

    [Fact]
    public void List_pml_is_annotated_read_only()
    {
        var tool = typeof(WriteTools).GetMethod(nameof(WriteTools.ListPml))!.GetCustomAttribute<McpServerToolAttribute>()!;
        Assert.True(tool.ReadOnly);
        Assert.False(tool.Destructive);
    }

    [Fact]
    public void Every_tool_takes_an_optional_session()
    {
        foreach (var method in typeof(WriteTools).GetMethods().Where(m => m.GetCustomAttribute<McpServerToolAttribute>() is not null))
        {
            var session = method.GetParameters().Single(p => p.Name == "session");
            Assert.True(session.HasDefaultValue, method.Name);
        }
    }

    [Fact]
    public void The_guides_point_to_the_manager_window_not_to_the_python_setup()
    {
        Assert.Contains("Edición", NexusResources.GuideSafety());
        Assert.Contains("Permisos", NexusResources.GuideSafety());
        foreach (var text in new[] { NexusResources.GuideSafety(), NexusResources.GuidePml() })
        {
            Assert.DoesNotContain("start_e3d", text);
            Assert.DoesNotContain("NEXUS_WRITABLE", text);
            Assert.DoesNotContain("Python", text);
        }
    }
}
