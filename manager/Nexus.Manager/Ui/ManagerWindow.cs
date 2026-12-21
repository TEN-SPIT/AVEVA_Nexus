using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Nexus.Manager.Commands;
using Nexus.Manager.Config;
using Nexus.Manager.Credentials;
using Nexus.Manager.Launch;
using Nexus.Manager.Registry;
using Nexus.Manager.Sessions;

namespace Nexus.Manager.Ui;

/// <summary>
/// The Manager window: a local web page (one embedded HTML file) and its JSON API, served by the owner Manager on
/// http://localhost:&lt;port&gt;/. The person turns Nexus on or off, switches read-only / edit, opens the
/// permissions panel of each E3D session, sets autoEnable per project, starts and closes sessions (always read-only
/// at start) and stores the E3D password of a project (sent once, written to the credential store, never sent back
/// or logged).
///
/// Auth (docs/manager/protocol.md): <c>GET /?nonce=</c> trades a one-time nonce for the HttpOnly, SameSite=Strict
/// cookie <c>nexus_ui</c>; every other request without that cookie is 401. POST routes also need the header
/// <c>X-Nexus-UI: 1</c> (a cross-site form cannot set it). The Host header must be this machine and port, and a
/// request with a foreign Origin or Sec-Fetch-Site is refused.
/// </summary>
public sealed class ManagerWindow(
    ManagerWindowOptions options, SessionRegistry registry, AddInConnections connections, ConfigStore store,
    TimeProvider time, ILogger<ManagerWindow>? logger = null, LaunchService? launches = null,
    ICredentialStore? credentials = null)
{
    public const string UiHeader = "X-Nexus-UI";
    private const int MaxBody = 4096;
    private static readonly Lock ConfigGate = new();

    private readonly ILogger log = logger ?? NullLogger<ManagerWindow>.Instance;
    private readonly ICredentialStore credentials = credentials ?? new UnavailableCredentialStore();
    private volatile string? baseUrl;
    private volatile string? failure;

    public UiAuth Auth { get; } = new(time);

    public int Port => options.Port;

    /// <summary>http://localhost:port while the window is listening, else null.</summary>
    public string? BaseUrl => baseUrl;

    /// <summary>A one-time link that opens the window (what <c>nexus ui</c> opens in the browser).</summary>
    public string IssueLink() => baseUrl is { } url
        ? $"{url}/?nonce={Auth.IssueNonce()}"
        : throw new InvalidOperationException(failure ?? "The Manager window is not running yet; try again in a few seconds.");

    /// <summary>Listens until <paramref name="ct"/> is cancelled. Returns at once (logged) when the port is taken.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        using var listener = new HttpListener();
        var url = $"http://localhost:{options.Port}";
        listener.Prefixes.Add(url + "/");
        try
        {
            listener.Start();
        }
        catch (HttpListenerException e)
        {
            failure = $"The Manager window cannot listen on port {options.Port} ({e.Message}). Free the port or set " +
                "NEXUS_MANAGER_UI_PORT to another one and restart the Manager.";
            log.LogWarning("{Failure}", failure);
            return;
        }
        baseUrl = url;
        log.LogInformation("Manager window on {Url}/ (open it with `nexus ui`)", url);
        using var stop = ct.Register(() => listener.Stop());
        var running = new List<Task>();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                HttpListenerContext context;
                try
                {
                    context = await listener.GetContextAsync();
                }
                catch (Exception) when (ct.IsCancellationRequested || !listener.IsListening)
                {
                    break;
                }
                catch (HttpListenerException e)
                {
                    log.LogDebug("Manager window: {Error}", e.Message);
                    continue;
                }
                running.RemoveAll(t => t.IsCompleted);
                running.Add(Task.Run(() => ServeAsync(context, ct), CancellationToken.None));
            }
        }
        finally
        {
            baseUrl = null;
            await Task.WhenAll(running);
        }
    }

    private async Task ServeAsync(HttpListenerContext context, CancellationToken ct)
    {
        var response = context.Response;
        try
        {
            var reply = await HandleAsync(context.Request, ct);
            // A request refused before its body was read (401/403/...) leaves the body on a kept-alive connection,
            // where the listener would read it as the next request (400). Drain it, or close the connection.
            if (context.Request.HasEntityBody && !await DrainAsync(context.Request, ct))
                response.KeepAlive = false;
            response.StatusCode = reply.Status;
            response.Headers["Cache-Control"] = "no-store";
            response.Headers["X-Content-Type-Options"] = "nosniff";
            response.Headers["Referrer-Policy"] = "no-referrer";
            response.Headers["X-Frame-Options"] = "DENY";
            foreach (var (name, value) in reply.Headers)
                response.Headers[name] = value;
            response.ContentType = reply.ContentType;
            var bytes = Encoding.UTF8.GetBytes(reply.Body);
            response.ContentLength64 = bytes.Length;
            await response.OutputStream.WriteAsync(bytes, ct);
        }
        catch (Exception e) when (e is HttpListenerException or IOException or ObjectDisposedException or OperationCanceledException)
        {
            log.LogDebug("Manager window request dropped: {Error}", e.Message);
        }
        catch (Exception e)
        {
            log.LogError(e, "Manager window request failed");
        }
        finally
        {
            try
            {
                response.Close();
            }
            catch (Exception)
            {
                // already gone
            }
        }
    }

    private sealed record Reply(int Status, string Body, string ContentType = "application/json; charset=utf-8")
    {
        public List<(string Name, string Value)> Headers { get; } = [];
    }

    private static Reply Json(int status, JsonNode node) => new(status, node.ToJsonString());

    private static Reply Error(int status, string message) => Json(status, new JsonObject { ["ok"] = false, ["message"] = message });

    private const string Csp =
        "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; connect-src 'self'; img-src 'self' data:; " +
        "base-uri 'none'; form-action 'none'; frame-ancestors 'none'";

    private async Task<Reply> HandleAsync(HttpListenerRequest request, CancellationToken ct)
    {
        if (!IsLocalHost(request.Headers["Host"]))
            return Error(403, "Wrong Host header.");
        var path = request.Url?.AbsolutePath ?? "/";
        var method = request.HttpMethod.ToUpperInvariant();

        if (path == "/" && method == "GET" && request.QueryString["nonce"] is { } nonce)
        {
            if (Auth.RedeemNonce(nonce) is not { } cookie)
                return new Reply(401, Page.Expired, "text/html; charset=utf-8");
            var redirect = new Reply(302, "", "text/plain");
            redirect.Headers.Add(("Set-Cookie", UiAuth.SetCookieHeader(cookie)));
            redirect.Headers.Add(("Location", "/"));
            return redirect;
        }

        if (!Auth.IsValidCookie(UiAuth.CookieFromHeader(request.Headers["Cookie"])))
            return path == "/" && method == "GET"
                ? new Reply(401, Page.Expired, "text/html; charset=utf-8")
                : Error(401, "Not signed in: open the window with `nexus ui`.");
        if (!SameOrigin(request.Headers["Origin"], request.Headers["Sec-Fetch-Site"]))
            return Error(403, "Cross-origin request refused.");
        if (method == "POST" && request.Headers[UiHeader] != "1")
            return Error(403, $"POST needs the header {UiHeader}: 1.");

        var segments = path.Trim('/').Split('/').Select(Uri.UnescapeDataString).ToArray();
        switch (method, segments)
        {
            case ("GET", [""]):
            {
                var page = new Reply(200, Page.Html, "text/html; charset=utf-8");
                page.Headers.Add(("Content-Security-Policy", Csp));
                return page;
            }
            case ("GET", ["api", "sessions"]):
                return Json(200, SessionsJson());
            case ("POST", ["api", "sessions", var id, var action]):
                return await SessionCommandAsync(id, action, request, ct);
            case ("GET", ["api", "projects"]):
                return Json(200, ProjectsJson());
            case ("POST", ["api", "projects", var name, "auto-enable"]):
                return await SetAutoEnableAsync(name, request, ct);
            case ("POST", ["api", "projects", var name, "credentials"]):
                return await SetCredentialsAsync(name, request, ct);
            case ("POST", ["api", "projects", var name, "credentials", "remove"]):
                return RemoveCredentials(name);
            case ("GET", ["api", "launches"]):
                return Json(200, LaunchesJson());
            case ("POST", ["api", "launches"]):
                return await BeginLaunchAsync(request, ct);
            case ("POST", ["api", "launches", var launchId, "cancel"]):
                return launches?.Cancel(launchId) == true
                    ? Json(200, new JsonObject { ["ok"] = true })
                    : Error(409, "That launch is not starting any more.");
            default:
                return IsKnownRoute(segments) ? Error(405, "Method not allowed.") : Error(404, "Not found.");
        }
    }

    private static bool IsKnownRoute(string[] s) => s is [""] or ["api", "sessions"] or ["api", "projects"]
        or ["api", "sessions", _, _] or ["api", "projects", _, "auto-enable"] or ["api", "projects", _, "credentials"]
        or ["api", "projects", _, "credentials", "remove"] or ["api", "launches"] or ["api", "launches", _, "cancel"];

    private bool IsLocalHost(string? host) =>
        host is not null && (host.Equals($"localhost:{options.Port}", StringComparison.OrdinalIgnoreCase)
            || host == $"127.0.0.1:{options.Port}" || host == $"[::1]:{options.Port}");

    private bool SameOrigin(string? origin, string? fetchSite)
    {
        if (!string.IsNullOrEmpty(origin)
            && !(Uri.TryCreate(origin, UriKind.Absolute, out var o) && o.Scheme == Uri.UriSchemeHttp && o.Port == options.Port
                 && IsLocalHost($"{o.Host}:{o.Port}")))
            return false;
        return string.IsNullOrEmpty(fetchSite)
            || fetchSite.Equals("same-origin", StringComparison.OrdinalIgnoreCase)
            || fetchSite.Equals("none", StringComparison.OrdinalIgnoreCase);
    }

    public JsonArray SessionsJson()
    {
        var now = time.GetUtcNow();
        return new JsonArray(registry.Live().Select(s => (JsonNode?)new JsonObject
        {
            ["id"] = s.SessionId,
            ["project"] = s.Project,
            ["mdb"] = s.Mdb,
            ["module"] = s.Module,
            ["user"] = s.User,
            ["graphical"] = s.Graphical,
            ["pid"] = s.Pid,
            ["enabled"] = s.Enabled,
            ["writable"] = s.Writable,
            ["port"] = s.Port,
            ["e3dVersion"] = s.E3dVersion,
            ["addinVersion"] = s.AddinVersion,
            ["age"] = SessionView.Age(now - s.RegisteredAt),
            ["launched"] = launches?.IsLaunched(s) == true,
        }).ToArray());
    }

    private async Task<Reply> SessionCommandAsync(string id, string action, HttpListenerRequest request, CancellationToken ct)
    {
        if (registry.Live().FirstOrDefault(s => s.SessionId == id) is not { } session)
            return Error(404, $"No E3D session '{id}'.");
        CommandResult result;
        switch (action)
        {
            case "stop":
                if (launches is null)
                    return Error(409, "This Manager does not launch sessions.");
                var stopped = await launches.StopAsync(id, ct);
                log.LogInformation("Manager window: stop {Session} -> {Ok} {Message}", id, stopped.Ok, stopped.Message);
                return Json(stopped.Ok ? 200 : 409, new JsonObject { ["ok"] = stopped.Ok, ["message"] = stopped.Message });
            case "enable":
                result = await connections.SendAsync(id, CommandNames.Enable, null, ct);
                break;
            case "disable":
                result = await connections.SendAsync(id, CommandNames.Disable, null, ct);
                break;
            case "writable":
                if (await ReadBodyAsync(request, ct) is not JsonObject body || body["writable"] is not JsonValue v
                    || !v.TryGetValue<bool>(out var writable))
                    return Error(400, "Body must be {\"writable\": true|false}.");
                if (!session.Enabled)
                    return Error(409, "Nexus is off in this session: turn it on first.");
                result = await connections.SendAsync(id, CommandNames.SetWritable, writable, ct);
                break;
            case "panel-link":
                if (!session.Enabled)
                    return Error(409, "Nexus is off in this session: turn it on first.");
                result = await connections.SendAsync(id, CommandNames.PanelLink, null, ct);
                if (result.Ok && !IsLoopbackHttp(result.Url))
                    result = CommandResult.Fail("The add-in returned no usable panel link.");
                break;
            default:
                return Error(404, "Not found.");
        }
        log.LogInformation("Manager window: {Action} on {Session} -> {Ok} {Message}", action, id, result.Ok, result.Message);
        var json = new JsonObject { ["ok"] = result.Ok, ["message"] = result.Message, ["url"] = result.Url };
        return Json(result.Ok ? 200 : 409, json);
    }

    private static bool IsLoopbackHttp(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttp && u.IsLoopback;

    public JsonArray ProjectsJson() =>
        new(store.Load().Projects.Select(p => (JsonNode?)new JsonObject
        {
            ["name"] = p.Key,
            ["project"] = p.Value.Project,
            ["mdb"] = p.Value.Mdb,
            ["module"] = p.Value.Module,
            ["user"] = p.Value.User,
            ["auth"] = p.Value.Auth ?? "password",
            ["login"] = ProjectLookup.LoginState(p.Value, credentials),
            ["autoEnable"] = p.Value.AutoEnable,
        }).ToArray());

    public JsonArray LaunchesJson() =>
        new((launches?.List() ?? []).Select(l => (JsonNode?)new JsonObject
        {
            ["launchId"] = l.LaunchId,
            ["name"] = l.Name,
            ["project"] = l.Project,
            ["mdb"] = l.Mdb,
            ["module"] = l.Module,
            ["graphical"] = l.Graphical,
            ["state"] = l.State,
            ["message"] = l.Message,
            ["sessionId"] = l.SessionId,
            ["elapsedSeconds"] = l.ElapsedSeconds,
            ["logTail"] = l.LogTail,
        }).ToArray());

    /// <summary>The window's "Nueva sesión": starts in the background and answers at once; the table shows the progress.</summary>
    private async Task<Reply> BeginLaunchAsync(HttpListenerRequest request, CancellationToken ct)
    {
        if (launches is null)
            return Error(409, "This Manager does not launch sessions.");
        if (await ReadBodyAsync(request, ct) is not JsonObject body || body["project"] is not JsonValue p
            || !p.TryGetValue<string>(out var project) || string.IsNullOrWhiteSpace(project))
            return Error(400, "Body must be {\"project\": name, \"mdb\"?: string, \"module\"?: string, \"graphical\"?: bool}.");
        var mdb = body["mdb"] is JsonValue m && m.TryGetValue<string>(out var mv) ? mv : null;
        var module = body["module"] is JsonValue mo && mo.TryGetValue<string>(out var mov) ? mov : null;
        var graphical = body["graphical"] is JsonValue g && g.TryGetValue<bool>(out var gv) && gv;
        try
        {
            var info = launches.Begin(new LaunchRequest(project, mdb, module, graphical));
            log.LogInformation("Manager window: launch {LaunchId} of {Project}", info.LaunchId, info.Name);
            return Json(200, new JsonObject { ["ok"] = true, ["launchId"] = info.LaunchId });
        }
        catch (LaunchException e)
        {
            return Error(409, e.Message);
        }
    }

    /// <summary>
    /// Stores the E3D password of a project. The body is read once; the password goes to the credential store and is
    /// never logged, kept, or sent back (the answer is only ok / an error that does not contain it).
    /// </summary>
    private async Task<Reply> SetCredentialsAsync(string name, HttpListenerRequest request, CancellationToken ct)
    {
        if (await ReadBodyAsync(request, ct) is not JsonObject body || body["password"] is not JsonValue v
            || !v.TryGetValue<string>(out var password) || string.IsNullOrEmpty(password))
            return Error(400, "Body must be {\"password\": string}.");
        if (ProjectLookup.Find(store.Load(), name) is not { } found)
            return Error(404, $"No project '{name}'.");
        var project = found.Value;
        if (ProjectLookup.UsesWindowsAuth(project))
            return Error(409, "This project uses Windows authentication: no password is needed.");
        if (string.IsNullOrWhiteSpace(project.User))
            return Error(409, $"Project '{found.Key}' has no user: set it with `nexus project add {found.Key} ... --user U`.");
        if (LaunchLogin.Problem(project.User, password) is { } problem)
            return Error(400, problem);
        if (!credentials.IsAvailable)
            return Error(409, "The Windows Credential Manager is only available on Windows.");
        try
        {
            credentials.Write(project.Project, project.User, password);
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            return Error(500, $"The Windows Credential Manager refused it ({e.NativeErrorCode}).");
        }
        log.LogInformation("Manager window: E3D password stored for project {Project} ({Target})", found.Key,
            CredentialTarget.For(project.Project, project.User));
        return Json(200, new JsonObject { ["ok"] = true, ["login"] = "stored" });
    }

    private Reply RemoveCredentials(string name)
    {
        if (ProjectLookup.Find(store.Load(), name) is not { } found)
            return Error(404, $"No project '{name}'.");
        if (string.IsNullOrWhiteSpace(found.Value.User) || ProjectLookup.UsesWindowsAuth(found.Value))
            return Json(200, new JsonObject { ["ok"] = true, ["removed"] = false });
        bool removed;
        try
        {
            removed = credentials.Delete(found.Value.Project, found.Value.User);
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            return Error(500, $"The Windows Credential Manager refused it ({e.NativeErrorCode}).");
        }
        log.LogInformation("Manager window: E3D password of project {Project} removed: {Removed}", found.Key, removed);
        return Json(200, new JsonObject { ["ok"] = true, ["removed"] = removed });
    }

    private async Task<Reply> SetAutoEnableAsync(string name, HttpListenerRequest request, CancellationToken ct)
    {
        if (await ReadBodyAsync(request, ct) is not JsonObject body || body["autoEnable"] is not JsonValue v
            || !v.TryGetValue<bool>(out var autoEnable))
            return Error(400, "Body must be {\"autoEnable\": true|false}.");
        lock (ConfigGate)
        {
            var config = store.Load();
            if (!config.Projects.TryGetValue(name, out var project))
                return Error(404, $"No project '{name}' in {store.Path}.");
            config.Projects[name] = project with { AutoEnable = autoEnable };
            store.Save(config);
        }
        log.LogInformation("Manager window: autoEnable of project {Project} = {Value}", name, autoEnable);
        return Json(200, new JsonObject { ["ok"] = true });
    }

    /// <summary>Reads what is left of the request body (at most MaxBody bytes); false when there was more.</summary>
    private static async Task<bool> DrainAsync(HttpListenerRequest request, CancellationToken ct)
    {
        var buffer = new byte[4096];
        var total = 0;
        int read;
        while ((read = await request.InputStream.ReadAsync(buffer, ct)) > 0)
        {
            total += read;
            if (total > MaxBody)
                return false;
        }
        return true;
    }

    private static async Task<JsonNode?> ReadBodyAsync(HttpListenerRequest request, CancellationToken ct)
    {
        if (request.ContentLength64 > MaxBody)
            return null;
        var buffer = new byte[MaxBody + 1];
        var total = 0;
        int read;
        while ((read = await request.InputStream.ReadAsync(buffer.AsMemory(total), ct)) > 0)
        {
            total += read;
            if (total > MaxBody)
                return null;
        }
        try
        {
            return JsonNode.Parse(buffer.AsSpan(0, total));
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
