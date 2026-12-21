using System.Text.Json.Nodes;
using Nexus.Manager.AddIn;
using Nexus.Manager.Mcp;
using Nexus.Manager.Sessions;

namespace Nexus.Manager.Tests;

public sealed class ForwardingTests : IAsyncLifetime
{
    private static readonly CancellationToken None = CancellationToken.None;
    private readonly FakeAddIn addIn = new();
    private readonly NexusClient client = new();
    private SessionSelector selector = null!;
    private SessionTools sessionTools = null!;
    private ElementTools tools = null!;

    public Task InitializeAsync()
    {
        Use(token: null);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        client.Dispose();
        await addIn.DisposeAsync();
    }

    private void Use(string? token)
    {
        var source = new FixedSessions(Sessions.Make("sess-1", addIn.Port, token: token));
        var operations = new NexusOperations(client, TimeProvider.System);
        selector = new SessionSelector(source);
        sessionTools = new SessionTools(source, selector, operations, TimeProvider.System);
        tools = new ElementTools(selector, operations);
    }

    private RecordedRequest Last() => addIn.Requests.Last();

    [Fact]
    public async Task Session_info_returns_data_and_the_session_id()
    {
        addIn.Ok("/api/Session/Info", """{"Project":"DEMO","Module":"DESIGN","ReadOnly":true}""");

        var info = await sessionTools.SessionInfo(ct: None);

        Assert.Equal("DEMO", (string?)info?["Project"]);
        Assert.Equal("sess-1", (string?)info?["session"]);
        Assert.Equal(("GET", "/api/Session/Info"), (Last().Method, Last().Path));
    }

    [Fact]
    public async Task Token_header_is_sent_only_when_the_session_has_one()
    {
        addIn.Ok("/api/Session/Info", "{}");

        await sessionTools.SessionInfo(ct: None);
        Assert.Null(Last().Token);

        Use(token: "s3cret");
        await sessionTools.SessionInfo(ct: None);
        Assert.Equal("s3cret", Last().Token);
    }

    private const string QueryPage = """
        {"Total":3,"Offset":0,"Limit":2,"Columns":["dbref","NAME"],
         "Rows":[{"dbref":"=1/1","NAME":"/A"},{"dbref":"=1/2","NAME":"/B"}]}
        """;

    [Fact]
    public async Task Query_elements_sends_the_python_body_and_returns_the_compact_table()
    {
        addIn.Ok("/api/Element/Query", QueryPage);

        var result = await tools.QueryElements("equi", scope: "=1/0", where: "BORE gt 300", attributes: ["NAME"],
            limit: 2, name_like: "PUMP*", ct: None);

        var body = Last().Body!;
        Assert.Equal("EQUIPMENT", (string?)body["type"]);
        Assert.Equal("=1/0", (string?)body["scope"]);
        Assert.Equal("(BORE gt 300) AND MATCHWILD(NAME,|/PUMP*|)", (string?)body["where"]);
        Assert.Equal(2, (int?)body["limit"]);
        Assert.False(body.AsObject().ContainsKey("offset"));
        Assert.Equal(
            """{"total":3,"offset":0,"columns":["dbref","NAME"],"rows":[["=1/1","/A"],["=1/2","/B"]],"next_offset":2}""",
            result!.ToJsonString());
    }

    [Fact]
    public async Task Query_elements_non_compact_keeps_the_nexus_shape_plus_next_offset()
    {
        addIn.Ok("/api/Element/Query", QueryPage);

        var result = await tools.QueryElements("PIPE", compact: false, ct: None);

        Assert.Equal(3, (int?)result?["Total"]);
        Assert.Equal(2, result?["Rows"]?.AsArray().Count);
        Assert.Equal(2, (int?)result?["next_offset"]);
    }

    [Fact]
    public async Task Count_elements_asks_for_one_row_and_returns_total()
    {
        addIn.Ok("/api/Element/Query", """{"Total":17,"Rows":[{"dbref":"=1/1"}]}""");

        var result = await tools.CountElements("ZONE", ct: None);

        Assert.Equal("""{"total":17}""", result.ToJsonString());
        Assert.Equal(1, (int?)Last().Body!["limit"]);
        Assert.Equal("ZONE", (string?)Last().Body!["type"]);
    }

    [Fact]
    public async Task Batch_uses_the_batch_route()
    {
        addIn.Ok("/api/Batch", """[{"Status":200,"Data":{"x":1},"Error":null}]""");

        var result = await tools.Batch([JsonNode.Parse("""{"path":"/api/Element/Children","query":{"dbref":"=1/2"}}""")], ct: None);

        Assert.Equal(1, (int?)result?[0]?["Data"]?["x"]);
        var sent = Last().Body!["requests"]![0]!;
        Assert.Equal(("GET", "/api/Element/Children", "=1/2"), ((string?)sent["method"], (string?)sent["path"], (string?)sent["query"]?["dbref"]));
    }

    [Fact]
    public async Task Batch_falls_back_to_single_calls_on_an_old_add_in()
    {
        addIn.Ok("/api/Element/Children", """{"Children":[]}""");

        var result = await tools.Batch(
        [
            JsonNode.Parse("""{"method":"GET","path":"/api/Element/Children","query":{"dbref":"=1/2","limit":5}}"""),
            JsonNode.Parse("""{"method":"POST","path":"/api/Element/Get","body":{"refs":["=9/9"]}}"""),
        ], ct: None);

        Assert.Equal(200, (int?)result?[0]?["Status"]);
        Assert.Equal(404, (int?)result?[1]?["Status"]);
        Assert.Contains(addIn.Requests, r => r.Path == "/api/Element/Children" && r.Query == "?dbref=%3D1%2F2&limit=5");
    }

    [Theory]
    [InlineData("""{"method":"POST","path":"/api/PML/Run"}""")]
    [InlineData("""{"method":"DELETE","path":"/api/Element/Get"}""")]
    [InlineData("42")]
    public async Task Batch_refuses_anything_but_read_routes(string request)
    {
        await Assert.ThrowsAsync<ModelContextProtocol.McpException>(() => tools.Batch([JsonNode.Parse(request)], ct: None));
        Assert.Empty(addIn.Requests);
    }

    [Fact]
    public async Task Batch_refuses_more_than_50()
    {
        var requests = Enumerable.Range(0, 51).Select(_ => JsonNode.Parse("""{"path":"/api/Health"}""")).ToArray();

        var error = await Assert.ThrowsAsync<ModelContextProtocol.McpException>(() => tools.Batch(requests, ct: None));
        Assert.Contains("At most 50", error.Message);
    }

    [Fact]
    public async Task Add_in_error_text_reaches_the_model()
    {
        addIn.Routes["/api/Element/AttributeList"] = (400, """{"Success":false,"Error":"Unknown element type 'FOO'"}""");

        var error = await Assert.ThrowsAsync<NexusException>(() => tools.AttributeList("FOO", ct: None));

        Assert.Equal("Nexus 400: Unknown element type 'FOO'", error.Message);
        Assert.Equal("?type=FOO", Last().Query);
    }

    [Fact]
    public async Task Describe_element_combines_batch_attribute_list_and_get()
    {
        addIn.Ok("/api/Batch", """
            [{"Status":200,"Data":{"Rows":[{"TYPE":"EQUI","NAME":"/P-1","OWNER":"=1/1"}]}},
             {"Status":200,"Data":{"Children":[{"type":"CYLI"},{"type":"CYLI"},{"type":"BOX"}],"Truncated":false}}]
            """);
        addIn.Ok("/api/Element/AttributeList", """["NAME","DESC","POS","FUNC"]""");
        addIn.Ok("/api/Element/Get", """{"Rows":[{"DESC":"Pump","POS":"E 0 N 0 U 0","FUNC":"unset"}]}""");

        var info = await tools.DescribeElement("=1/2", ct: None);

        Assert.Equal(
            """{"dbref":"=1/2","type":"EQUI","name":"/P-1","owner":"=1/1","attributes":{"DESC":"Pump","POS":"E 0 N 0 U 0"},"children":{"total":3,"by_type":{"CYLI":2,"BOX":1},"truncated":false}}""",
            info.ToJsonString());
    }

    [Fact]
    public async Task Element_tree_clamps_arguments()
    {
        addIn.Ok("/api/Element/Tree", """{"Root":"=1/1","Items":[],"Truncated":false}""");

        await tools.ElementTree("=1/1", depth: 99, type: "equi", limit: 0, ct: None);

        Assert.Equal("?dbref=%3D1%2F1&depth=10&limit=1&type=EQUIPMENT", Last().Query);
    }

    [Fact]
    public async Task Unreachable_add_in_names_the_session()
    {
        await addIn.DisposeAsync();

        var error = await Assert.ThrowsAsync<NexusException>(() => sessionTools.SessionInfo(ct: None));

        Assert.Contains("Cannot reach Nexus of session sess-1", error.Message);
    }
}
