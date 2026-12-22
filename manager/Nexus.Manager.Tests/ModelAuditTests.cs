using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using System.Web;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Nexus.Manager.AddIn;
using Nexus.Manager.Audit;
using Nexus.Manager.Mcp;
using Nexus.Manager.Pipes;
using Nexus.Manager.Sessions;

namespace Nexus.Manager.Tests;

/// <summary>
/// A stand-in for Nexus holding a small synthetic model with known defects (the FakeNexus of
/// mcp/tests/test_model_audit.py): Query, AttributeList, Children and Batch computed from the elements.
/// </summary>
public sealed class FakeModel
{
    // Attributes each fake type has (what AttributeList returns). Anything else reads as null.
    public static readonly Dictionary<string, string[]> Attributes = new()
    {
        ["SITE"] = ["NAME", "OWNER"], ["ZONE"] = ["NAME", "OWNER"],
        ["PIPE"] = ["NAME", "OWNER", "PSPEC", "BORE", "ISPEC"],
        ["BRAN"] = ["NAME", "OWNER", "PSPEC", "HREF", "TREF", "HCON", "TCON", "HBOR"],
        ["ELBO"] = ["NAME", "OWNER", "SPREF"], ["VALV"] = ["NAME", "OWNER", "SPREF"],
        ["EQUIPMENT"] = ["NAME", "OWNER"], ["BOX"] = ["NAME", "OWNER"],
        ["NOZZ"] = ["NAME", "OWNER", "CATREF"],
    };

    /// <summary>Insertion-ordered elements: dbref to TYPE, OWNER and attribute values.</summary>
    public List<(string Ref, Dictionary<string, string?> Fields)> Elements { get; } = [];
    public bool OwnerAsName { get; set; }
    public bool NoBatch { get; set; }
    public bool AttributeListCalled { get; private set; }

    public FakeModel()
    {
        Add("=1/1", "SITE", null, "/SITE");
        Add("=1/2", "ZONE", "=1/1", "/ZONE-PI");
        Add("=1/3", "ZONE", "=1/1", "/ZONE-EMPTY");
        Add("=1/4", "ZONE", "=1/1", "/ZONE-EQ");
        // pipes
        Add("=2/1", "PIPE", "=1/2", "/P-100", ("PSPEC", "/A150"), ("BORE", "150mm"), ("ISPEC", "unset"));
        Add("=2/2", "PIPE", "=1/2", "/p 101", ("PSPEC", "unset"), ("BORE", "5000mm"), ("ISPEC", "/HC")); // bad name, spec, bore
        Add("=2/3", "PIPE", "=1/2", "/P-102", ("PSPEC", "/A150"), ("BORE", "80mm"), ("ISPEC", "unset")); // no branches
        Add("=3/1", "BRAN", "=2/1", "/P-100/B1", ("PSPEC", "/A150"), ("HREF", "=4/1"), ("TREF", "=0/0"),
            ("HCON", "FBB"), ("TCON", "OPEN"), ("HBOR", "150mm"));                                       // open tail: fine
        Add("=3/2", "BRAN", "=2/2", "/p 101/B1", ("PSPEC", "unset"), ("HREF", "Nulref"), ("TREF", "=4/2"),
            ("HCON", "FBB"), ("TCON", "FBB"), ("HBOR", "abc"));                                          // unconnected head
        Add("=3/3", "BRAN", "=2/2", "/p 101/B2", ("PSPEC", "/A150"), ("HREF", "=4/1"), ("TREF", "=0/0"),
            ("HCON", "FBB"), ("TCON", "FBB"), ("HBOR", "100mm"));                                        // tail + shared head
        Add("=5/1", "ELBO", "=3/1", "", ("SPREF", "/A150/EL90"));
        Add("=5/2", "VALV", "=3/1", "", ("SPREF", "=0/0"));                                               // no SPREF
        // equipment
        Add("=4/9", "EQUIPMENT", "=1/4", "/E-1");
        Add("=4/8", "EQUIPMENT", "=1/4", "/E-2");                                                         // empty
        Add("=6/1", "BOX", "=4/9", "");
        Add("=4/1", "NOZZ", "=4/9", "/E-1/N1", ("CATREF", "/CAT/N150"));
        Add("=4/2", "NOZZ", "=4/9", "/E-1/N2", ("CATREF", "unset"));                                     // no CATREF
    }

    public void Add(string dbref, string type, string? owner, string name, params (string Key, string Value)[] attributes)
    {
        var fields = new Dictionary<string, string?> { ["TYPE"] = type, ["OWNER"] = owner, ["NAME"] = name };
        foreach (var (key, value) in attributes)
            fields[key] = value;
        Elements.Add((dbref, fields));
    }

    public Dictionary<string, string?> this[string dbref] => Elements.Single(e => e.Ref == dbref).Fields;

    private string? Resolve(string reference) => reference.StartsWith('=')
        ? Elements.Any(e => e.Ref == reference) ? reference : null
        : Elements.FirstOrDefault(e => e.Fields["NAME"] == reference).Ref;

    private bool Inside(string? reference, string scope)
    {
        while (reference is not null)
        {
            if (reference == scope)
                return true;
            reference = this[reference]["OWNER"];
        }
        return false;
    }

    private JsonNode? Value(string dbref, string attribute)
    {
        var element = this[dbref];
        if (!Attributes[element["TYPE"]!].Contains(attribute))
            return null;
        if (attribute == "OWNER" && OwnerAsName && element["OWNER"] is { } owner)
            return this[owner]["NAME"];
        return element.TryGetValue(attribute, out var value) ? value : "unset";
    }

    private sealed class Refusal(int status, string message) : Exception(message)
    {
        public int Status { get; } = status;
    }

    private JsonNode Query(JsonNode body)
    {
        var type = (string)body["type"]!;
        if (!Attributes.ContainsKey(type))
            throw new Refusal(400, $"Unknown element type '{type}'");
        var scopeText = (string?)body["scope"];
        var scope = scopeText is null ? null : Resolve(scopeText) ?? throw new Refusal(404, "Scope not found");
        var refs = Elements.Where(e => e.Fields["TYPE"] == type && (scope is null || Inside(e.Ref, scope)))
            .Select(e => e.Ref).ToList();
        var offset = (int?)body["offset"] ?? 0;
        var limit = Math.Min((int?)body["limit"] ?? 100, 1000);
        var columns = (body["attributes"] as JsonArray ?? []).Select(a => (string)a!).ToList();
        var rows = new JsonArray();
        foreach (var dbref in refs.Skip(offset).Take(limit))
        {
            var row = new JsonObject { ["dbref"] = dbref };
            foreach (var column in columns)
                row[column] = Value(dbref, column);
            rows.Add(row);
        }
        return new JsonObject
        {
            ["Total"] = refs.Count, ["Offset"] = offset, ["Limit"] = limit,
            ["Columns"] = Nodes.Array(["dbref", .. columns]), ["Rows"] = rows,
        };
    }

    private JsonNode? Handle(string path, Func<string, string?> query, JsonNode? body)
    {
        switch (path)
        {
            case "/api/Element/Query":
                return Query(body!);
            case "/api/Element/AttributeList":
                AttributeListCalled = true;
                return Attributes.TryGetValue(query("type")!, out var names)
                    ? Nodes.Array(names)
                    : throw new Refusal(400, "Unknown element type");
            case "/api/Element/Children":
                var parent = query("dbref");
                var limit = int.TryParse(query("limit"), out var l) ? l : 500;
                return new JsonObject
                {
                    ["Owner"] = parent,
                    ["Children"] = new JsonArray(Elements.Where(e => e.Fields["OWNER"] == parent).Take(limit)
                        .Select(e => (JsonNode?)new JsonObject
                        {
                            ["dbref"] = e.Ref, ["type"] = e.Fields["TYPE"], ["name"] = e.Fields["NAME"],
                        }).ToArray()),
                };
            case "/api/Batch":
                if (NoBatch)
                    throw new Refusal(404, "Route Not Found");
                var results = new JsonArray();
                foreach (var item in body!["requests"]!.AsArray())
                {
                    var itemQuery = item!["query"] as JsonObject;
                    try
                    {
                        var data = Handle((string)item["path"]!, k => Nodes.QueryValue(itemQuery?[k]), item["body"]);
                        results.Add(new JsonObject { ["Status"] = 200, ["Data"] = data, ["Error"] = null });
                    }
                    catch (Refusal e)
                    {
                        results.Add(new JsonObject { ["Status"] = e.Status, ["Data"] = null, ["Error"] = $"Nexus {e.Status}: {e.Message}" });
                    }
                }
                return results;
            default:
                throw new Refusal(500, $"unexpected call {path}");
        }
    }

    public (int Status, string Body)? Serve(RecordedRequest request)
    {
        try
        {
            var query = HttpUtility.ParseQueryString(request.Query);
            var data = Handle(request.Path, k => query[k], request.Body);
            return (200, new JsonObject { ["Success"] = true, ["Data"] = data }.ToJsonString());
        }
        catch (Refusal e)
        {
            return (e.Status, new JsonObject { ["Success"] = false, ["Error"] = e.Message }.ToJsonString());
        }
        catch (Exception e)
        {
            return (500, new JsonObject { ["Success"] = false, ["Error"] = e.ToString() }.ToJsonString());
        }
    }
}

public sealed class ModelAuditTests : IAsyncLifetime
{
    private static readonly CancellationToken None = CancellationToken.None;
    private static readonly string[] All =
    [
        "PIPE-SPEC", "PIPE-BORE-RANGE", "BRAN-BORE-RANGE", "PIPE-INSULATION-SPEC", "BRAN-HEAD-UNCONNECTED",
        "BRAN-TAIL-UNCONNECTED", "BRAN-HEAD-SHARED", "COMP-SPREF", "NOZZ-CATREF", "EQUI-EMPTY", "PIPE-NO-BRANCH",
        "ZONE-EMPTY", "NAME-CONVENTION",
    ];

    private readonly FakeAddIn addIn = new();
    private readonly NexusClient client = new();
    private readonly FakeModel model = new();
    private readonly FakeClock clock = new();
    private readonly string folder = Path.Combine(Path.GetTempPath(), "nexus-audit-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly Registry.Session session;
    private ModelAudit audit = null!;
    private AuditTools tools = null!;

    public ModelAuditTests()
    {
        addIn.Handler = model.Serve;
        session = Sessions.Make("sess-1", addIn.Port);
        Use(extraRules: "");
    }

    private void Use(string extraRules)
    {
        audit = new ModelAudit(new NexusOperations(client, clock), clock)
        {
            ExtraRules = extraRules, ExportDirectory = Path.Combine(folder, "local", "NexusMCP", "audits"),
        };
        tools = new AuditTools(new SessionSelector(new FixedSessions(session)), audit);
    }

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(folder);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        client.Dispose();
        await addIn.DisposeAsync();
        Directory.Delete(folder, recursive: true);
    }

    private Task<ModelAudit.Result> Run(string? scope, params string[] rules) =>
        audit.RunAsync(session, scope, rules, ModelAudit.MaxElements, None);

    private static Dictionary<string, HashSet<string>> ByRule(IEnumerable<JsonNode?> findings)
    {
        var found = new Dictionary<string, HashSet<string>>();
        foreach (var f in findings)
        {
            var rule = (string)f!["rule"]!;
            if (!found.TryGetValue(rule, out var refs))
                found[rule] = refs = [];
            refs.Add((string)f["dbref"]!);
        }
        return found;
    }

    private static Dictionary<string, HashSet<string>> ByRule(ModelAudit.Result result) => ByRule(result.Findings);

    private static List<string> Warnings(ModelAudit.Result result) =>
        result.Summary["warnings"]!.AsArray().Select(w => (string)w!).ToList();

    private string[] Paths() => addIn.Requests.Select(r => r.Path).ToArray();

    [Fact]
    public void The_rule_pack_loads_and_is_generic()
    {
        var rules = AuditRules.Load("");
        var ids = rules.Select(r => r.Id).ToList();
        Assert.Subset(ids.ToHashSet(), All.ToHashSet());
        Assert.All(rules, r =>
        {
            Assert.False(string.IsNullOrEmpty((string?)r.Json["title"]?["en"]));
            Assert.False(string.IsNullOrEmpty((string?)r.Json["title"]?["es"]));
        });
        Assert.Equal(AuditRules.Kinds.Order(), rules.Select(r => r.Kind).Distinct().Order());
        Assert.False(rules.Single(r => r.Id == "PIPE-INSULATION-SPEC").IsDefault);
        Assert.False(rules.Single(r => r.Id == "PIPE-BORE-RANGE").IsDefault); // opt-in
        Assert.Equal("piping_equipment.json", rules[0].Source);
        var listed = tools.AuditRules();
        Assert.Equal(ids, listed.Select(r => (string)r!["id"]!));
        var spec = listed.Single(r => (string?)r!["id"] == "PIPE-SPEC")!;
        Assert.Equal("""{"id":"PIPE-SPEC","title":{"en":"Pipe or branch without piping spec","es":"Tubería o ramal sin especificación"},"severity":"error","kind":"required","types":["PIPE","BRAN"],"params":{"attributes":["PSPEC"]},"where":null,"default":true,"source":"piping_equipment.json"}""",
            spec.ToJsonString(new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
    }

    [Fact]
    public async Task Every_rule_kind_finds_the_known_defects()
    {
        var result = await Run("/SITE", All);

        var found = ByRule(result);
        Assert.Equal(["=2/2", "=3/2"], found["PIPE-SPEC"].Order());               // required, 'unset'
        Assert.Equal(["=2/2"], found["PIPE-BORE-RANGE"]);                          // range, units stripped
        Assert.Equal(["=3/2"], found["BRAN-BORE-RANGE"]);                          // 'abc' is not a number
        Assert.Equal(["=2/1", "=2/3"], found["PIPE-INSULATION-SPEC"].Order());
        Assert.Equal(["=3/2"], found["BRAN-HEAD-UNCONNECTED"]);                    // Nulref
        Assert.Equal(["=3/3"], found["BRAN-TAIL-UNCONNECTED"]);                    // =0/0, the OPEN tail is skipped
        Assert.Equal(["=3/1", "=3/3"], found["BRAN-HEAD-SHARED"].Order());         // unique, nulls ignored
        Assert.Equal(["=5/2"], found["COMP-SPREF"]);
        Assert.Equal(["=4/2"], found["NOZZ-CATREF"]);
        Assert.Equal(["=4/8"], found["EQUI-EMPTY"]);                               // children of any type
        Assert.Equal(["=2/3"], found["PIPE-NO-BRANCH"]);                           // children via OWNER query
        Assert.Equal(["=1/3"], found["ZONE-EMPTY"]);
        Assert.Equal(["=2/2"], found["NAME-CONVENTION"]);                          // pattern
        var spref = result.Findings.Single(f => (string?)f["rule"] == "COMP-SPREF");
        Assert.Equal("""{"rule":"COMP-SPREF","severity":"error","dbref":"=5/2","name":null,"type":"VALV","message":"SPREF references nothing","value":"=0/0"}""",
            spref.ToJsonString());
        Assert.Equal("error", (string?)result.Findings[0]["severity"]);              // sorted by severity
        Assert.Equal(6, (int?)result.Summary["rules"]!["PIPE-SPEC"]!["checked"]);
        Assert.False((bool?)result.Summary["truncated"]);
        Assert.Equal(4, (int?)result.Summary["by_severity"]!["error"]);
        Assert.Equal(16, result.Findings.Count);
        Assert.All(addIn.Requests, r => Assert.Contains(r.Path, NexusOperations.ReadPaths.Append("/api/Batch")));
    }

    [Fact]
    public async Task Messages_are_those_of_the_python_audit()
    {
        var messages = (await Run("/SITE", All)).Findings
            .ToDictionary(f => ((string)f["rule"]!, (string)f["dbref"]!), f => (string?)f["message"]);

        Assert.Equal("BORE 5000mm outside [1, 3000]", messages[("PIPE-BORE-RANGE", "=2/2")]);
        Assert.Equal("HBOR 'abc' is not a number", messages[("BRAN-BORE-RANGE", "=3/2")]);
        Assert.Equal("HREF references nothing", messages[("BRAN-HEAD-UNCONNECTED", "=3/2")]);
        Assert.Equal("PSPEC is not set", messages[("PIPE-SPEC", "=2/2")]);
        Assert.Equal("HREF '=4/1' shared by 2 elements", messages[("BRAN-HEAD-SHARED", "=3/1")]);
        Assert.Equal("has no child (BRAN)", messages[("PIPE-NO-BRANCH", "=2/3")]);
        Assert.Equal("has no child (any type)", messages[("ZONE-EMPTY", "=1/3")]);
        Assert.Equal(@"NAME '/p 101' does not match /[^\sa-z]+", messages[("NAME-CONVENTION", "=2/2")]);
    }

    [Fact]
    public async Task The_scope_limits_the_audit()
    {
        var result = await Run("=1/4", "EQUI-EMPTY", "PIPE-SPEC", "NOZZ-CATREF");

        var found = ByRule(result);
        Assert.Equal(["EQUI-EMPTY", "NOZZ-CATREF"], found.Keys.Order());
        Assert.Equal(["=4/8"], found["EQUI-EMPTY"]);
        Assert.Equal(["=4/2"], found["NOZZ-CATREF"]);
    }

    [Fact]
    public async Task An_owner_given_as_a_name_still_matches_parents()
    {
        model.OwnerAsName = true;
        Assert.Equal(["=2/3"], ByRule(await Run("/SITE", "PIPE-NO-BRANCH"))["PIPE-NO-BRANCH"]);
    }

    [Fact]
    public async Task The_first_pages_go_through_one_batch()
    {
        await Run("/SITE", "PIPE-SPEC", "COMP-SPREF", "NOZZ-CATREF");
        Assert.Equal(["/api/Batch"], Paths()); // every first page in one batch (no AttributeList pre-check)
    }

    [Fact]
    public async Task An_unknown_attribute_is_skipped_with_a_warning()
    {
        model.Add("=9/1", "BOX", "=1/4", "");
        var pack = Path.Combine(folder, "x.json");
        File.WriteAllText(pack, """
            {"rules": [{"id": "X", "title": {"en": "x"}, "severity": "error", "kind": "required",
                        "types": ["PIPE", "BOX"], "params": {"attributes": ["PSPEC"]}}]}
            """);
        Use(extraRules: pack);

        var result = await Run("/SITE", "X");

        Assert.Equal(["=2/2"], ByRule(result)["X"]); // BOX is not reported for a PSPEC it cannot have
        Assert.Contains(Warnings(result), w => w.Contains("BOX has no attribute PSPEC"));
    }

    [Fact]
    public async Task Attribute_list_is_not_trusted_and_null_cells_still_count()
    {
        var result = await Run("/SITE", "PIPE-SPEC");

        Assert.Equal(["=2/2", "=3/2"], ByRule(result)["PIPE-SPEC"].Order());
        Assert.False(model.AttributeListCalled);
    }

    [Fact]
    public async Task An_unknown_type_becomes_a_warning_not_a_failure()
    {
        var result = await Run("/SITE", "COMP-SPREF"); // the pack lists types this fake lacks

        Assert.Equal(["=5/2"], ByRule(result)["COMP-SPREF"]);
        Assert.Contains(Warnings(result), w => w.Contains("TEE"));
    }

    [Fact]
    public async Task Paging_and_truncation()
    {
        for (var i = 0; i < 2500; i++)
            model.Add($"=7/{i}", "VALV", "=3/1", "", ("SPREF", i % 2 == 1 ? "=0/0" : "/S"));

        var result = await Run("/SITE", "COMP-SPREF");

        Assert.Equal(1250 + 1, ByRule(result)["COMP-SPREF"].Count);
        var queries = addIn.Requests.Where(r => r.Path == "/api/Element/Query").ToList();
        Assert.Equal([1000, 2000], queries.Select(q => (int)q.Body!["offset"]!)); // the first page went in the batch
        Assert.False((bool?)result.Summary["truncated"]);

        var capped = await audit.RunAsync(session, "/SITE", ["COMP-SPREF"], 1500, None);
        Assert.True((bool?)capped.Summary["truncated"]);
        Assert.True((bool?)capped.Summary["rules"]!["COMP-SPREF"]!["truncated"]);
        Assert.Equal(1500 + 1, (int?)capped.Summary["rules"]!["COMP-SPREF"]!["checked"]); // 1500 VALV + the ELBO
        Assert.Contains(Warnings(capped), w => w.Contains("only the first 1500"));
    }

    [Fact]
    public async Task An_old_nexus_without_batch_still_works()
    {
        model.NoBatch = true;
        Assert.Equal(["=4/8"], ByRule(await Run("/SITE", "EQUI-EMPTY"))["EQUI-EMPTY"]);
    }

    [Fact]
    public async Task Audit_model_pages_findings_from_the_cache()
    {
        var first = await tools.AuditModel("/SITE", All, max_findings: 5, ct: None);
        var calls = addIn.Requests.Count;
        Assert.Equal(5, first["findings"]!.AsArray().Count);
        Assert.True((bool?)first["more"]);
        Assert.Equal(16, (int?)first["findings_total"]);

        var second = await tools.AuditModel("/SITE", All, max_findings: 5, offset: 15, ct: None);
        Assert.Equal(calls, addIn.Requests.Count);
        Assert.Single(second["findings"]!.AsArray());
        Assert.False((bool?)second["more"]);
        Assert.Equal(15, (int?)second["offset"]);
        Assert.Equal(["scope", "rules", "by_severity", "warnings", "truncated", "findings_total", "offset", "findings", "more"],
            second.Select(p => p.Key));

        await tools.AuditModel("/SITE", All, refresh: true, ct: None);
        Assert.True(addIn.Requests.Count > calls);
    }

    [Fact]
    public async Task The_cache_expires_after_five_minutes_and_is_per_session()
    {
        await tools.AuditModel("/SITE", ["ZONE-EMPTY"], ct: None);
        var calls = addIn.Requests.Count;
        clock.Advance(TimeSpan.FromMinutes(4));
        await tools.AuditModel("/SITE", ["ZONE-EMPTY"], ct: None);
        Assert.Equal(calls, addIn.Requests.Count);

        clock.Advance(TimeSpan.FromMinutes(2));
        await tools.AuditModel("/SITE", ["ZONE-EMPTY"], ct: None);
        Assert.True(addIn.Requests.Count > calls);

        calls = addIn.Requests.Count;
        var other = session with { SessionId = "sess-2" };
        await audit.CachedAsync(other, "/SITE", ["ZONE-EMPTY"], ModelAudit.MaxElements, false, None);
        Assert.True(addIn.Requests.Count > calls);
    }

    [Fact]
    public async Task Max_findings_is_clamped_to_1000_and_offset_to_zero()
    {
        var result = await tools.AuditModel("/SITE", All, max_findings: 0, offset: -3, ct: None);
        Assert.Single(result["findings"]!.AsArray());
        Assert.Equal(0, (int?)result["offset"]);
    }

    [Fact]
    public async Task The_default_rules_skip_the_opt_in_ones()
    {
        var result = await tools.AuditModel("/SITE", ct: None);

        var rules = result["rules"]!.AsObject();
        Assert.False(rules.ContainsKey("PIPE-INSULATION-SPEC"));
        Assert.False(rules.ContainsKey("PIPE-BORE-RANGE"));
        Assert.True(rules.ContainsKey("PIPE-SPEC"));
        var error = await Assert.ThrowsAsync<McpException>(() => tools.AuditModel("/SITE", ["NOPE"], ct: None));
        Assert.Equal("Unknown rule id(s): ['NOPE']. Call audit_rules for the list.", error.Message);
    }

    [Fact]
    public async Task Export_writes_every_finding_to_a_csv_that_excel_reads()
    {
        var file = Path.Combine(folder, "r.csv");

        var output = await tools.AuditExport("/SITE", file, ["COMP-SPREF", "NOZZ-CATREF"], ct: None);

        Assert.Equal(file, (string?)output["path"]);
        Assert.Equal(2, (int?)output["findings_total"]);
        var bytes = File.ReadAllBytes(file);
        Assert.Equal([0xEF, 0xBB, 0xBF], bytes[..3]); // BOM: Excel opens it as UTF-8
        var lines = Encoding.UTF8.GetString(bytes[3..]).Split("\r\n");
        Assert.Equal("rule,severity,type,name,dbref,message,value,title_en,title_es", lines[0]);
        Assert.Equal("COMP-SPREF,error,VALV,,=5/2,SPREF references nothing,=0/0," +
                     "Piping component without catalogue reference (SPREF),Componente de tubería sin referencia de catálogo (SPREF)",
            lines[1]);
        Assert.StartsWith("NOZZ-CATREF,error,NOZZ,/E-1/N2,=4/2,", lines[2]);
        Assert.Equal("", lines[3]);
        Assert.Equal(["by_severity", "findings_total", "path", "rules", "truncated", "warnings"], output.Select(p => p.Key).Order());
    }

    [Fact]
    public async Task Export_quotes_fields_as_python_csv_does()
    {
        var file = Path.Combine(folder, "q.csv");
        await tools.AuditExport("/SITE", file, ["NAME-CONVENTION", "BRAN-BORE-RANGE"], ct: None);

        var text = File.ReadAllText(file);
        Assert.Contains(",HBOR 'abc' is not a number,abc,", text); // nothing to quote
        model["=4/8"]["NAME"] = "/e,\"2\"";
        await tools.AuditExport("/SITE", file, ["NAME-CONVENTION"], refresh: true, ct: None);
        Assert.Contains(",\"/e,\"\"2\"\"\",", File.ReadAllText(file));
    }

    [Fact]
    public async Task Export_without_a_path_goes_to_the_audits_folder_with_a_time_stamp()
    {
        var output = await tools.AuditExport("/SITE", rules: ["NOZZ-CATREF"], ct: None);

        var path = (string)output["path"]!;
        Assert.Contains("NexusMCP", path);
        Assert.Equal(Path.Combine(folder, "local", "NexusMCP", "audits"), Path.GetDirectoryName(path));
        Assert.Matches(@"model-audit-\d{8}-\d{6}\.csv$", path);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public async Task Export_to_a_folder_names_the_file_and_anything_but_csv_is_refused()
    {
        var output = await tools.AuditExport("/SITE", Path.Combine(folder, "out"), ["NOZZ-CATREF"], ct: None);
        Assert.StartsWith(Path.Combine(folder, "out", "model-audit-"), (string?)output["path"]);

        var error = await Assert.ThrowsAsync<McpException>(() =>
            tools.AuditExport("/SITE", Path.Combine(folder, "r.xlsx"), ct: None));
        Assert.Contains("CSV", error.Message);
        Assert.False(File.Exists(Path.Combine(folder, "r.xlsx")));
    }

    [Fact]
    public void Export_paths_follow_the_python_rules()
    {
        var now = new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var root = Path.GetFullPath(folder);

        Assert.Equal(Path.Combine(root, "model-audit-20260304-050607.csv"), ModelAudit.ExportPath(null, root, now));
        Assert.Equal(Path.Combine(root, "model-audit-20260304-050607.csv"), ModelAudit.ExportPath("", root, now));
        Assert.Equal(Path.Combine(root, "A.CSV"), ModelAudit.ExportPath(Path.Combine(root, "A.CSV"), "unused", now));
        Assert.Equal(Path.GetFullPath(Path.Combine(home, "x.csv")), ModelAudit.ExportPath("~/x.csv", "unused", now));
        var variable = "NEXUS_TEST_AUDIT_" + Guid.NewGuid().ToString("N")[..6];
        Environment.SetEnvironmentVariable(variable, root);
        try
        {
            Assert.Equal(Path.Combine(root, "v.csv"), ModelAudit.ExportPath($"%{variable}%/v.csv", "unused", now));
            Assert.Equal(Path.Combine(root, "v.csv"), ModelAudit.ExportPath($"${{{variable}}}/v.csv", "unused", now));
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
        // A dot file has no suffix in Python: it is a folder.
        Assert.Equal(Path.Combine(root, ".cfg", "model-audit-20260304-050607.csv"),
            ModelAudit.ExportPath(Path.Combine(root, ".cfg"), "unused", now));
        Assert.Throws<McpException>(() => ModelAudit.ExportPath(Path.Combine(root, "a.txt"), "unused", now));
    }

    [Fact]
    public void The_default_export_folder_is_that_of_the_python_server()
    {
        var expected = Environment.GetEnvironmentVariable("LOCALAPPDATA") is { Length: > 0 } local
            ? Path.Combine(local, "NexusMCP", "audits")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share", "NexusMCP", "audits");
        Assert.Equal(expected, ModelAudit.DefaultExportDirectory());
    }

    [Fact]
    public async Task An_extra_rule_pack_adds_and_overrides_rules()
    {
        var pack = Path.Combine(folder, "pack");
        Directory.CreateDirectory(pack);
        File.WriteAllText(Path.Combine(pack, "project.json"), """
            {"rules": [{"id": "EQ-NAME", "title": {"en": "Equipment tag", "es": "Tag"}, "severity": "warning",
                        "kind": "pattern", "types": ["EQUI"], "params": {"attribute": "NAME", "regex": "/E-\\d"}},
                       {"id": "ZONE-EMPTY", "title": {"en": "Empty zone (project)", "es": "Zona"}, "severity": "error",
                        "kind": "children", "types": ["ZONE"], "params": {}}]}
            """);
        Use(extraRules: pack);

        Assert.Empty(ByRule(await Run("/SITE", "EQ-NAME")));
        model["=4/8"]["NAME"] = "/PUMP";
        Assert.Equal(["=4/8"], ByRule(await Run("/SITE", "EQ-NAME"))["EQ-NAME"]);

        var rules = audit.LoadRules();
        var zone = rules.Single(r => r.Id == "ZONE-EMPTY");
        Assert.Equal(("error", "project.json"), (zone.Severity, zone.Source));
        Assert.Equal(rules.Count - 1, rules.FindIndex(r => r.Id == "EQ-NAME")); // the override keeps its place
    }

    [Fact]
    public void A_broken_rule_file_is_reported_by_name()
    {
        var pack = Path.Combine(folder, "broken.json");
        File.WriteAllText(pack, "{ not json");
        var error = Assert.Throws<McpException>(() => AuditRules.Load(pack));
        Assert.Contains("broken.json", error.Message);
    }

    [Theory]
    [InlineData("""{"id": "A", "title": {"en": "a"}, "severity": "fatal", "kind": "required", "types": ["PIPE"], "params": {"attributes": ["X"]}}""")]
    [InlineData("""{"id": "A", "title": {"en": "a"}, "severity": "error", "kind": "magic", "types": ["PIPE"], "params": {}}""")]
    [InlineData("""{"id": "A", "title": {"en": "a"}, "severity": "error", "kind": "pattern", "types": ["PIPE"], "params": {"attribute": "NAME", "regex": "("}}""")]
    [InlineData("""{"id": "A", "title": {"en": "a"}, "severity": "error", "kind": "range", "types": ["PIPE"], "params": {"attribute": "BORE"}}""")]
    [InlineData("""{"id": "A", "title": {"en": "a"}, "severity": "error", "kind": "required", "types": [], "params": {"attributes": ["X"]}}""")]
    [InlineData("""{"title": {"en": "a"}, "severity": "error", "kind": "required", "types": ["PIPE"], "params": {"attributes": ["X"]}}""")]
    [InlineData("""{"id": "A", "title": {"es": "a"}, "severity": "error", "kind": "required", "types": ["PIPE"], "params": {"attributes": ["X"]}}""")]
    [InlineData("""{"id": "A", "title": {"en": "a"}, "severity": "error", "kind": "unique", "types": ["PIPE"]}""")]
    public void Invalid_rules_are_rejected(string rule) =>
        Assert.Throws<McpException>(() => AuditRules.Validate(JsonNode.Parse(rule), "test.json"));

    [Fact]
    public void A_rule_without_params_gets_an_empty_object()
    {
        var rule = AuditRules.Validate(JsonNode.Parse("""{"id":"Z","title":{"en":"z"},"severity":"info","kind":"children","types":["ZONE"]}"""));
        Assert.Equal("{}", rule.Params.ToJsonString());
        Assert.True(rule.IsDefault);
    }

    [Fact]
    public void Value_helpers()
    {
        Assert.True(ModelAudit.IsUnset(null));
        Assert.True(ModelAudit.IsUnset(" unset "));
        Assert.True(ModelAudit.IsUnset("=0/0"));
        Assert.True(ModelAudit.IsUnset("NULREF"));
        Assert.False(ModelAudit.IsUnset("/A150"));
        Assert.Equal(350, ModelAudit.NumberOf("350mm"));
        Assert.Equal(-5.5, ModelAudit.NumberOf("-5.5degC"));
        Assert.Equal(12.5, ModelAudit.NumberOf(JsonValue.Create(12.5)));
        Assert.Null(ModelAudit.NumberOf("abc"));
        Assert.Null(ModelAudit.NumberOf(JsonValue.Create(true)));
    }

    [Fact]
    public void The_three_tools_have_the_python_names_and_hints()
    {
        var tools = typeof(AuditTools).GetMethods()
            .Select(m => (Method: m, Tool: m.GetCustomAttribute<McpServerToolAttribute>()))
            .Where(t => t.Tool is not null)
            .ToDictionary(t => t.Tool!.Name!, t => t);
        Assert.Equal(["audit_export", "audit_model", "audit_rules"], tools.Keys.Order());
        Assert.True(tools["audit_rules"].Tool!.ReadOnly);
        Assert.True(tools["audit_model"].Tool!.ReadOnly);
        Assert.False(tools["audit_model"].Tool!.Destructive);
        Assert.False(tools["audit_export"].Tool!.ReadOnly); // writes a local file
        Assert.False(tools["audit_export"].Tool!.Destructive);
        Assert.True(tools["audit_export"].Tool!.Idempotent);
        foreach (var name in new[] { "audit_model", "audit_export" })
            Assert.True(tools[name].Method.GetParameters().Single(p => p.Name == "session").HasDefaultValue);
        Assert.Equal(["scope", "rules", "max_findings", "offset", "max_elements", "refresh", "session", "ct"],
            tools["audit_model"].Method.GetParameters().Select(p => p.Name));
        Assert.Equal(["scope", "path", "rules", "max_elements", "refresh", "session", "ct"],
            tools["audit_export"].Method.GetParameters().Select(p => p.Name));
    }

    [Fact]
    public async Task Unnamed_elements_are_not_naming_findings()
    {
        model.Add("=8/1", "EQUIPMENT", "=1/2", "=8/1"); // Query returns an unnamed element's dbref as NAME
        var result = await Run("/SITE", "NAME-CONVENTION");
        Assert.DoesNotContain("=8/1", ByRule(result).GetValueOrDefault("NAME-CONVENTION") ?? []);
    }

    [Fact]
    public void The_service_container_builds_the_edit_and_audit_tools()
    {
        var builder = ManagerServices.CreateBuilder(new PipeNames("nexus-test-di-" + Guid.NewGuid().ToString("N")[..8]));
        builder.Services.AddSingleton<EditTools>();
        builder.Services.AddSingleton<AuditTools>();
        using var provider = builder.Services.BuildServiceProvider();

        Assert.NotNull(provider.GetRequiredService<EditTools>());
        Assert.NotEmpty(provider.GetRequiredService<AuditTools>().AuditRules());
    }

    [Fact]
    public async Task A_failing_scope_is_a_warning_per_rule()
    {
        var result = await Run("/NOWHERE", "PIPE-SPEC");
        Assert.Empty(result.Findings);
        Assert.Contains(Warnings(result), w => w.StartsWith("PIPE-SPEC: query of PIPE failed (Nexus 404: Scope not found)"));
        Assert.False((bool?)result.Summary["rules"]!["PIPE-SPEC"]!["ran"]);
    }
}
