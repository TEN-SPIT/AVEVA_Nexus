using System.ComponentModel;
using System.Text.Json.Nodes;
using ModelContextProtocol.Server;
using Nexus.Manager.AddIn;
using Nexus.Manager.Sessions;
using static Nexus.Manager.Mcp.SessionTools;

namespace Nexus.Manager.Mcp;

/// <summary>
/// The write tools of mcp/server.py (run_pml, save_work), forwarded to the add-in of the chosen session. They work
/// only while the person has set that session to edit in the Nexus program; the add-in refuses them otherwise. No
/// tool here can change that permission.
/// </summary>
[McpServerToolType]
public sealed class EditTools(SessionSelector selector, NexusOperations nexus)
{
    public const string NotCaptured = "(not captured: this Nexus returned no log)";

    [McpServerTool(Name = "run_pml", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description("""
        Run a PML script in the E3D session and read back global variables, with the real E3D messages. In a
        graphical session it runs inside the person's own E3D: what it creates or changes appears there at once.

        Needs the session in EDIT: the person switches it in the Nexus program (or `nexus edit`). In read-only (the
        default) the call fails saying so: then tell the user to switch the session to edit; you cannot do it.

        Plain lines run one by one; complete if/do/handle blocks run as a whole. A line that fails does not stop the
        rest, so always check `Ok` and `Errors`; each error names the failing line and ends with E3D's own message.
        `Log` holds what E3D printed meanwhile (output of `$P` and `q`). Nexus refuses saving inside scripts
        (SAVEWORK), file I/O and other dangerous commands; changes stay unsaved until save_work.

        - script: PML text, one statement per line.
        - variables: names of global variables to return, WITHOUT the "!!" prefix (null when not defined).
        """)]
    public async Task<JsonObject> RunPml(
        string script,
        string[]? variables = null,
        [Description(SessionDescription)] string? session = null,
        CancellationToken ct = default)
    {
        var target = await selector.ResolveAsync(session, ct);
        var body = new JsonObject { ["script"] = script, ["log"] = true };
        if (variables is not null)
            body["return"] = Nodes.Array(variables);
        var data = await nexus.CallAsync(target, HttpMethod.Post, "/api/PML/Run", body: body, ct: ct) as JsonObject
                   ?? new JsonObject();
        var errors = data["Errors"] as JsonArray ?? [];
        var result = new JsonObject
        {
            ["Ok"] = data["Ok"]?.DeepClone() ?? errors.Count == 0,
            ["Errors"] = errors.DeepClone(),
            ["Values"] = data["Values"]?.DeepClone() ?? new JsonObject(),
            ["Log"] = data["Log"]?.DeepClone() ?? NotCaptured,
            ["session"] = target.SessionId,
        };
        foreach (var key in new[] { "Warnings", "Violations" })
            if (data[key] is JsonArray { Count: > 0 } extra)
                result[key] = extra.DeepClone();
        return result;
    }

    [McpServerTool(Name = "save_work", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [Description("""
        Commit (SAVEWORK) the pending changes of ONE database of the session, which also releases the claims.
        Returns {"saved", "claimsReleased"}. This is the only way to save: SAVEWORK inside run_pml is refused.

        Needs the session in edit (see run_pml). Tell the user which database you are saving and why, and save only
        when they ask for it.

        - db: full database name as E3D shows it, e.g. "PIPING/DESI/AREA-01".
        """)]
    public async Task<JsonNode?> SaveWork(
        string db,
        [Description(SessionDescription)] string? session = null,
        CancellationToken ct = default)
    {
        var target = await selector.ResolveAsync(session, ct);
        return await nexus.CallAsync(target, HttpMethod.Post, "/api/Work/Save", body: new JsonObject { ["db"] = db }, ct: ct);
    }
}
