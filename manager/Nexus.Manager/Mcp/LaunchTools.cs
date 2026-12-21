using System.ComponentModel;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Nexus.Manager.Config;
using Nexus.Manager.Launch;
using Nexus.Manager.Pipes;
using Nexus.Manager.Sessions;

namespace Nexus.Manager.Mcp;

/// <summary>Background E3D sessions: which projects can be started, and starting one (always read-only).</summary>
[McpServerToolType]
public sealed class LaunchTools(ISessionSource sessions, PipeNames names, TimeProvider time)
{
    [McpServerTool(Name = "list_projects", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("""
        List the E3D projects Nexus can start in the background: name (for start_session), project, mdb, module,
        user and login ("stored": the password is in the Windows Credential Manager, so it starts with no dialog;
        "missing": the user must save it first in the Nexus program; "windows": Windows authentication).
        Passwords are never shown.
        """)]
    public JsonArray ListProjects()
    {
        var runtime = Runtime();
        return new JsonArray(RuntimeFolder.Projects(runtime).Select(p => (JsonNode)new JsonObject
        {
            ["name"] = p.Name, ["project"] = p.Project, ["mdb"] = p.Mdb, ["module"] = p.Module, ["user"] = p.User,
            ["login"] = p.Login,
        }).ToArray());
    }

    [McpServerTool(Name = "start_session", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("""
        Open a background (headless) E3D with Nexus for a project from list_projects, and wait until it registers
        (about 30 s, up to 3 min). It logs in with the password stored in the Nexus program; it never asks for one,
        and you must never ask the user for a password in the chat. The session starts READ-ONLY: only the user can
        switch it to edit, in the Nexus program. Returns the new session (pass its id as `session` to other tools).

        - project: a name from list_projects.
        - mdb: another MDB of that project instead of the configured one (optional), e.g. "/DEMO-AREA2".
        """)]
    public async Task<JsonObject> StartSession(string project, string? mdb = null, CancellationToken ct = default)
    {
        try
        {
            var launcher = new SessionLauncher(Runtime(), names);
            var result = await launcher.StartAsync(project, mdb, async c => await sessions.ListAsync(c),
                SessionLauncher.DefaultTimeout, null, ct);
            var answer = new JsonObject { ["status"] = result.Status, ["message"] = result.Message };
            if (result.Session is { } session)
                answer["session"] = SessionView.ToJson(session, time.GetUtcNow(), null);
            return answer;
        }
        catch (InvalidOperationException e)
        {
            throw new McpException(e.Message);
        }
    }

    private static string Runtime()
    {
        try { return RuntimeFolder.Require(ConfigStore.FromEnvironment()); }
        catch (InvalidOperationException e) { throw new McpException(e.Message); }
    }
}
