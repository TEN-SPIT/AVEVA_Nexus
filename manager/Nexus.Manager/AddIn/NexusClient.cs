using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nexus.Manager.Registry;

namespace Nexus.Manager.AddIn;

/// <summary>
/// HTTP client for the add-ins. Every Nexus response is an envelope {Success, Data, Error, Message, RequestId};
/// this returns only Data and turns any failure into a <see cref="NexusException"/> the model can act on.
/// <see cref="CallAsync"/> is for read routes: a dropped connection is retried once. <see cref="SendAsync"/> is
/// for routes that change something (PML, Work/Save, Sandbox): never repeated, since it may already have run.
/// </summary>
public sealed class NexusClient(NexusClientOptions? options = null) : IDisposable
{
    public const string TokenHeader = "X-Nexus-Token";
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);

    public NexusClientOptions Options { get; } = options ?? new NexusClientOptions();

    private static readonly Dictionary<int, string> StatusHints = new()
    {
        [400] = "Nexus rejected the request (bad input or the PML failed).",
        [401] = "Nexus rejected the token of this session.",
        [403] = "Nexus is in read-only mode, or the database is not open for writing (or the request came from a browser origin).",
        [404] = "Not found: the route, variable or element does not exist.",
        [405] = "Method not allowed for this Nexus route.",
        [500] = "Nexus had an internal error.",
    };

    private readonly ConcurrentDictionary<string, HttpClient> clients = new();

    /// <summary>A read route: a dropped connection is repeated once.</summary>
    public Task<JsonNode?> CallAsync(
        Session session, HttpMethod method, string path, IEnumerable<KeyValuePair<string, string?>>? query = null,
        JsonNode? body = null, CancellationToken ct = default) =>
        SendCoreAsync(session, method, path, query, body, write: false, ct);

    /// <summary>A route that changes something (PML, Work/Save, Sandbox): sent once, never repeated.</summary>
    public Task<JsonNode?> SendAsync(Session session, HttpMethod method, string path, JsonNode? body = null,
        CancellationToken ct = default) =>
        SendCoreAsync(session, method, path, null, body, write: true, ct);

    private async Task<JsonNode?> SendCoreAsync(
        Session session, HttpMethod method, string path, IEnumerable<KeyValuePair<string, string?>>? query,
        JsonNode? body, bool write, CancellationToken ct)
    {
        if (!session.Enabled || session.BaseUrl is null)
            throw new NexusException(Sessions.SessionSelector.OffMessage(session));
        var http = clients.GetOrAdd(session.BaseUrl, Create);
        var pml = path.StartsWith("/api/PML", StringComparison.OrdinalIgnoreCase);
        var timeout = pml ? Options.PmlTimeout : Options.Timeout;
        HttpResponseMessage response;
        for (var attempt = 1; ; attempt++)
        {
            using var request = new HttpRequestMessage(method, path + QueryString(query));
            if (session.Token is not null)
                request.Headers.Add(TokenHeader, session.Token);
            if (body is not null)
                request.Content = JsonContent.Create(body);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(timeout);
            try
            {
                response = await http.SendAsync(request, deadline.Token);
                break;
            }
            catch (HttpRequestException e) when (e.HttpRequestError == HttpRequestError.ConnectionError)
            {
                throw new NexusException(
                    $"Cannot reach Nexus of session {session.SessionId} at {session.BaseUrl}. Is that E3D still running?");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new NexusException("Nexus did not answer in time (E3D may be busy with another request)." +
                    (write ? " It may still have run; check the state before repeating it." : ""));
            }
            catch (HttpRequestException) when (attempt == 1 && !write)
            {
                // Dropped connection on a read: repeat once.
            }
            catch (HttpRequestException e)
            {
                throw new NexusException(
                    $"Connection to Nexus lost ({e.HttpRequestError}); E3D may have restarted or crashed." +
                    (write ? " The request was NOT retried because it may have run; check the state first." : ""));
            }
        }
        using (response)
            return await ReadEnvelopeAsync(response, ct);
    }

    // Each request has its own deadline (Options); the HttpClient one is off.
    private static HttpClient Create(string baseUrl) =>
        new(new SocketsHttpHandler { ConnectTimeout = ConnectTimeout })
        {
            BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/"),
            Timeout = Timeout.InfiniteTimeSpan,
        };

    private static string QueryString(IEnumerable<KeyValuePair<string, string?>>? query)
    {
        var pairs = query?.Where(p => p.Value is not null).ToList();
        if (pairs is not { Count: > 0 })
            return "";
        var text = new StringBuilder("?");
        foreach (var (key, value) in pairs)
            text.Append(text.Length > 1 ? "&" : "").Append(Uri.EscapeDataString(key)).Append('=')
                .Append(Uri.EscapeDataString(value!));
        return text.ToString();
    }

    private static async Task<JsonNode?> ReadEnvelopeAsync(HttpResponseMessage response, CancellationToken ct)
    {
        JsonObject? envelope;
        try
        {
            envelope = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct)) as JsonObject;
        }
        catch (JsonException)
        {
            envelope = null;
        }

        if (response.IsSuccessStatusCode && envelope is not null && Nodes.Flag(envelope["Success"]) != false)
        {
            var data = envelope["Data"];
            envelope.Remove("Data");
            return data;
        }

        var status = (int)response.StatusCode;
        var detail = Nodes.Text(envelope?["Message"]) ?? Nodes.Text(envelope?["Error"]);
        var routeMissing = response.StatusCode == HttpStatusCode.NotFound
            && (detail is null || detail.StartsWith("Route Not Found") || detail.StartsWith("Unsupported"));
        // Nexus usually explains itself ("Unknown element type 'X'"); the generic hint is only a fallback.
        var message = detail is not null
            ? $"Nexus {status}: {detail}"
            : StatusHints.GetValueOrDefault(status, $"Unexpected HTTP status {status}.");
        throw new NexusException(message, status, routeMissing);
    }

    public void Dispose()
    {
        foreach (var client in clients.Values)
            client.Dispose();
    }
}

/// <summary>How long the Manager waits for an add-in. Both default to 180 s, as the Python MCP: longer than the
/// add-in's worst gate wait, so its own 503 "gate busy" explanation arrives first.</summary>
public sealed class NexusClientOptions
{
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(180);

    /// <summary>For /api/PML routes (run_pml, pml_eval, call_pml_function).</summary>
    public TimeSpan PmlTimeout { get; init; } = TimeSpan.FromSeconds(180);
}
