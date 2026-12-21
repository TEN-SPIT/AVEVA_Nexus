using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Nexus.Manager.Commands;
using Nexus.Manager.Config;
using Nexus.Manager.Registry;
using Nexus.Manager.Sessions;

namespace Nexus.Manager.Ui;

/// <summary>
/// The Manager window: a local web page (one embedded HTML file) and its JSON API, served by the owner Manager on
/// http://localhost:&lt;port&gt;/. The person turns Nexus on or off, switches read-only / edit, opens the
/// permissions panel of each E3D session, and sets autoEnable per project.
///
/// Auth (docs/manager/protocol.md): <c>GET /?nonce=</c> trades a one-time nonce for the HttpOnly, SameSite=Strict
/// cookie <c>nexus_ui</c>; every other request without that cookie is 401. POST routes also need the header
/// <c>X-Nexus-UI: 1</c> (a cross-site form cannot set it). The Host header must be this machine and port, and a
/// request with a foreign Origin or Sec-Fetch-Site is refused.
/// </summary>
public sealed class ManagerWindow(
    ManagerWindowOptions options, SessionRegistry registry, AddInConnections connections, ConfigStore store,
    TimeProvider time, ILogger<ManagerWindow>? logger = null)
{
    public const string UiHeader = "X-Nexus-UI";
    private const int MaxBody = 4096;
    private static readonly Lock ConfigGate = new();

    private readonly ILogger log = logger ?? NullLogger<ManagerWindow>.Instance;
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
            default:
                return IsKnownRoute(segments) ? Error(405, "Method not allowed.") : Error(404, "Not found.");
        }
    }

    private static bool IsKnownRoute(string[] s) => s is [""] or ["api", "sessions"] or ["api", "projects"]
        or ["api", "sessions", _, _] or ["api", "projects", _, "auto-enable"];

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
        }).ToArray());
    }

    private async Task<Reply> SessionCommandAsync(string id, string action, HttpListenerRequest request, CancellationToken ct)
    {
        if (registry.Live().FirstOrDefault(s => s.SessionId == id) is not { } session)
            return Error(404, $"No E3D session '{id}'.");
        CommandResult result;
        switch (action)
        {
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
            ["autoEnable"] = p.Value.AutoEnable,
        }).ToArray());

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
