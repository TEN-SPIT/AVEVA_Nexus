using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Nexus.Manager.Registry;
using Nexus.Manager.Sessions;

namespace Nexus.Manager.Tests;

public sealed class FakeClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 8, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => Now;

    public void Advance(TimeSpan by) => Now += by;
}

public sealed class FakeProcesses : IProcessProbe
{
    public HashSet<int> Dead { get; } = [];

    public bool IsAlive(int pid) => !Dead.Contains(pid);
}

public sealed class FixedSessions(params Session[] sessions) : ISessionSource
{
    public List<Session> Sessions { get; } = [.. sessions];

    public Task<IReadOnlyList<Session>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<Session>>(Sessions);
}

public static class Sessions
{
    public static Session Make(string id, int port = 5001, string? project = "DEMO", string? module = "DESIGN",
        string? token = null, int pid = 100) =>
        new(id, null, pid, port, $"http://localhost:{port}", token, project, "/DEMO", module, "SYSTEM", "3.1", false,
            false, "1.0", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);
}

public sealed record RecordedRequest(string Method, string Path, string Query, string? Token, JsonNode? Body);

/// <summary>A stand-in for the add-in's HTTP API: answers each route with a canned envelope and records requests.</summary>
public sealed class FakeAddIn : IAsyncDisposable
{
    private readonly HttpListener listener = new();
    private readonly Task loop;

    public FakeAddIn()
    {
        Port = FreePort();
        listener.Prefixes.Add($"http://localhost:{Port}/");
        listener.Start();
        loop = Task.Run(ServeAsync);
    }

    public int Port { get; }

    public ConcurrentQueue<RecordedRequest> Requests { get; } = new();

    /// <summary>Route ("/api/Session/Info") to (status, envelope JSON). Unknown routes get Nexus's 404.</summary>
    public ConcurrentDictionary<string, (int Status, string Body)> Routes { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Answers before <see cref="Routes"/> when it returns a value: for fakes that compute their answer.</summary>
    public Func<RecordedRequest, (int Status, string Body)?>? Handler { get; set; }

    public void Ok(string path, string dataJson) => Routes[path] = (200, $$"""{"Success":true,"Data":{{dataJson}}}""");

    public static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private async Task ServeAsync()
    {
        while (listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await listener.GetContextAsync();
            }
            catch (Exception) when (!listener.IsListening)
            {
                return;
            }
            catch (HttpListenerException)
            {
                return;
            }
            using var reader = new StreamReader(context.Request.InputStream);
            var text = await reader.ReadToEndAsync();
            var path = context.Request.Url!.AbsolutePath;
            var recorded = new RecordedRequest(context.Request.HttpMethod, path, context.Request.Url.Query,
                context.Request.Headers["X-Nexus-Token"], text.Length > 0 ? JsonNode.Parse(text) : null);
            Requests.Enqueue(recorded);
            var (status, body) = Handler?.Invoke(recorded) is { } computed
                ? computed
                : Routes.TryGetValue(path, out var route)
                ? route
                : (404, $$"""{"Success":false,"Error":"Route Not Found. Module '{{path}}' not supported."}""");
            var bytes = Encoding.UTF8.GetBytes(body);
            context.Response.StatusCode = status;
            context.Response.ContentType = "application/json";
            await context.Response.OutputStream.WriteAsync(bytes);
            context.Response.Close();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (!listener.IsListening)
            return;
        listener.Stop();
        listener.Close();
        await loop;
    }
}
