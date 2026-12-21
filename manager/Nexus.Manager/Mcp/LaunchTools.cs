using System.ComponentModel;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Nexus.Manager.Config;
using Nexus.Manager.Credentials;
using Nexus.Manager.Launch;
using Nexus.Manager.Sessions;

namespace Nexus.Manager.Mcp;

/// <summary>
/// e3d_projects, start_session and stop_session. Allowed for Claude (confirmed by the person): a started session is
/// always read-only with Nexus on, and only the person switches it to edit in the Manager window. No tool takes or
/// returns a login: the password is read by the owner Manager from the Windows Credential Manager.
/// </summary>
[McpServerToolType]
public sealed class LaunchTools(
    SessionLaunches launches, ConfigStore config, ICredentialStore credentials, SessionSelector selector, TimeProvider time)
{
    [McpServerTool(Name = "e3d_projects", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("""
        List the E3D projects the Nexus Manager can start (start_session): name (pass it to start_session), project
        code, mdb, module, module3d, product, user, auth and login: "stored" (a password is stored, start_session can log
        in), "windows" (Windows authentication, no password) or "missing" (the person must store it first with
        `nexus login set <name>` or in the Manager window, Proyectos > Credenciales). Never ask for a password in the chat.
        """)]
    public JsonArray E3dProjects()
    {
        ManagerConfig loaded;
        try
        {
            loaded = config.Load();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            throw new McpException($"Cannot read the Manager config {config.Path}: {e.Message}");
        }
        return new JsonArray(loaded.Projects.Select(p => (JsonNode?)new JsonObject
        {
            ["name"] = p.Key,
            ["project"] = p.Value.Project,
            ["mdb"] = p.Value.Mdb,
            ["module"] = p.Value.Module,
            ["module3d"] = p.Value.Module3d,
            ["product"] = p.Value.Product,
            ["user"] = p.Value.User,
            ["auth"] = p.Value.Auth ?? "password",
            ["login"] = ProjectLookup.LoginState(p.Value, credentials),
        }).ToArray());
    }

    [McpServerTool(Name = "start_session", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("""
        Start a new E3D session of a configured project (see e3d_projects) with Nexus on, READ-ONLY, and wait until it
        is ready in the requested module (up to 10 minutes; progress is reported). Returns the session (id, project,
        mdb, module, port...) and makes it the active session for later calls.

        It always starts read-only: only the person can switch it to edit (Edición) in the Manager window. The login
        is the one the person stored; if none is stored the call fails and says how the person stores it: never ask
        for a password in the chat. On failure (E3D left in MONITOR, refused login, timeout) the launch is stopped and
        the error has the end of E3D's log. graphical=true opens E3D with its window on the person's desktop; the
        default is in the background (TTY). Check list_sessions first: do not start a second E3D the person did not ask for.
        """)]
    public async Task<JsonObject> StartSession(
        [Description("Project name from e3d_projects (or its unique E3D project code).")] string project,
        [Description("MDB to open instead of the project's (e.g. /DEMO-PIPING). Omit for the project's.")] string? mdb = null,
        [Description("Module instead of the project's: DESIGN, PARAGON, ... Omit for the project's.")] string? module = null,
        [Description("true: E3D with its window on the person's desktop. false (default): in the background.")] bool graphical = false,
        IProgress<ProgressNotificationValue>? progress = null,
        CancellationToken ct = default)
    {
        var report = progress is null ? null : new ProgressRelay(progress);
        var outcome = await launches.StartAsync(new LaunchRequest(project, mdb, module, graphical), report, ct);
        if (!outcome.Ok || outcome.Session is not { } session)
            throw new McpException(outcome.Message);
        try
        {
            await selector.UseAsync(session.SessionId, ct);
        }
        catch (McpException)
        {
            // listed a moment later; the id below still works
        }
        var result = SessionView.ToJson(session, time.GetUtcNow(), selector.ActiveId);
        return new JsonObject
        {
            ["session"] = result,
            ["launchId"] = outcome.Launch?.LaunchId,
            ["readOnly"] = true,
            ["message"] = outcome.Message,
            ["note"] = "Nexus is on and read-only. Only the person can switch this session to edit (Edición) in the Manager window.",
        };
    }

    [McpServerTool(Name = "stop_session", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description("""
        Close an E3D session that the Nexus Manager started (start_session or the Manager window): Nexus is turned off
        and that E3D's processes are terminated (unsaved work in it is lost). A session the person opened themselves is
        refused: they close it in E3D. Pass the session id (or unique prefix, or PROJECT/MODULE).
        """)]
    public async Task<JsonObject> StopSession(
        [Description("The session's id, a unique prefix of the id, or PROJECT/MODULE (see list_sessions).")] string session,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(session))
            throw new McpException("session is empty.");
        var outcome = await launches.StopAsync(session, ct);
        if (!outcome.Ok)
            throw new McpException(outcome.Message);
        return new JsonObject { ["ok"] = true, ["message"] = outcome.Message };
    }

    private sealed class ProgressRelay(IProgress<ProgressNotificationValue> to) : IProgress<LaunchProgress>
    {
        public void Report(LaunchProgress value) => to.Report(new ProgressNotificationValue
        {
            Progress = value.ElapsedSeconds, Total = value.TotalSeconds, Message = value.Message,
        });
    }
}
