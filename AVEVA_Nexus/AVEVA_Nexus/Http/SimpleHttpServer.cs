using AVEVA_Nexus.Exceptions;
using AVEVA_Nexus.Logging;
using AVEVA_Nexus.Models;
using AVEVA_Nexus.Validation;
using Newtonsoft.Json;
using System;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AVEVA_Nexus.Http
{
    public class SimpleHttpServer
    {
        private HttpListener _listener;
        private CancellationTokenSource _cts;
        private string _boundPrefix;

        public const string DefaultPrefix = "http://localhost:5000/";

        static string _prefix = DefaultPrefix;
        static bool _prefixIsExplicit;

        // Address the gateway listens on (or will listen on at the next Start). Setting it (SetPrefix from PML, the
        // NEXUS_PORT autostart) makes it explicit: Start binds exactly that. Left unset, Start picks a free loopback
        // port when NEXUS_PORT is not set either (see PortSelection) and Prefix then reports the address chosen.
        public static string Prefix
        {
            get { return Volatile.Read(ref _prefix); }
            set
            {
                Volatile.Write(ref _prefix, value);
                _prefixIsExplicit = true;
            }
        }

        public static bool PrefixIsExplicit { get { return _prefixIsExplicit; } }

        // Shared secret expected in the X-Nexus-Token header (env NEXUS_TOKEN).
        private static string Token =>
            Environment.GetEnvironmentVariable("NEXUS_TOKEN");

        // Authentication of the local panel (nonce -> cookie). A new process starts a new instance, which
        // invalidates every cookie issued before.
        public static readonly PanelAuth Panel = new PanelAuth();

        // Requests processed at once (they queue on AvevaGate anyway); above it the answer is 429.
        public const int MaxInFlight = 16;
        private static readonly RequestGuards.InFlightLimiter InFlight = new RequestGuards.InFlightLimiter(MaxInFlight);

        public bool IsRunning
        {
            get
            {
                try { return _listener != null && _listener.IsListening; }
                catch (ObjectDisposedException) { return false; }
            }
        }

        public void Start()
        {
            // Starting twice used to replace the listener and the cancellation token under the loop that
            // was already serving, which broke it. Starting a running gateway is now a no-op.
            // Except when somebody chose another address since (a start macro with SetPrefix after the automatic
            // start on a free port): the gateway moves there.
            if (IsRunning && _prefixIsExplicit && !string.Equals(_boundPrefix, Prefix, StringComparison.OrdinalIgnoreCase))
            {
                Stop();
            }
            if (IsRunning)
            {
                Console.WriteLine("HTTP Server already running, Start ignored");
                return;
            }

            HttpListener listener;
            if (PortSelection.ShouldPickFreePort(_prefixIsExplicit, Environment.GetEnvironmentVariable("NEXUS_PORT")))
            {
                // Nobody chose an address: a free loopback port (several E3D sessions no longer fight over 5000).
                string chosen;
                listener = PortSelection.StartOnFreePort(
                    PortSelection.PickFreeLoopbackPort, StartListener, PortSelection.MaxAttempts, out chosen);
                Volatile.Write(ref _prefix, chosen);   // reported by Prefix, still not explicit
            }
            else
            {
                // Exact loopback host: "+", "*" or a lookalike such as localhost.example.com is not local.
                bool localOnly = RequestGuards.IsLocalPrefix(Prefix);

                if (!localOnly && string.IsNullOrEmpty(Token))
                    throw new InvalidOperationException(
                        "NEXUS_TOKEN must be set when listening on non-local prefixes.");

                listener = StartListener(Prefix);   // throws if the port is taken; the fields below are only set on success
            }

            var cts = new CancellationTokenSource();

            _cts = cts;
            _listener = listener;
            _boundPrefix = Prefix;

            // The loop gets its own listener and token, so a Stop followed by a Start cannot
            // leave an old loop running against the new listener.
            Task.Run(() => ListenLoop(listener, cts));

            Console.WriteLine( "HTTP Server Started : " + Prefix);
        }

        static HttpListener StartListener(string prefix)
        {
            var listener = new HttpListener();
            try
            {
                listener.Prefixes.Add(prefix);
                listener.Start();
                return listener;
            }
            catch
            {
                try { listener.Close(); } catch { }
                throw;
            }
        }

        public void Stop()
        {
            _cts?.Cancel();

            if (_listener != null)
            {
                _listener.Stop();
                _listener.Close();
            }

            Console.WriteLine("HTTP Server Stopped");
        }

        private async Task ListenLoop(HttpListener listener, CancellationTokenSource cts)
        {
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    var context =
                        await listener.GetContextAsync();

                    _ = Task.Run(
                        () => ProcessRequest(context));
                }
                catch (Exception ex)
                {
                    Trace.Line(ex.Message);
                    bool stillListening;
                    try { stillListening = listener.IsListening; }
                    catch (ObjectDisposedException) { stillListening = false; }
                    if (!stillListening) break;   // closed under us: do not spin on the error
                }
            }
        }

        private async Task ProcessRequest(
            HttpListenerContext context)
        {
            try
            {
                Trace.Line("========================================");
                Trace.Line("HTTP REQUEST RECEIVED");
                Trace.Line("========================================");

                string tracedUrl = PanelPage.RedactForTrace(context.Request.RawUrl);
                Trace.Line($"RawUrl       : {tracedUrl}");
                Trace.Line($"AbsolutePath : {context.Request.Url.AbsolutePath}");
                Trace.Line($"HttpMethod   : {context.Request.HttpMethod}");
                string tracedFullUrl = tracedUrl == context.Request.RawUrl
                    ? context.Request.Url.ToString()
                    : context.Request.Url.GetLeftPart(UriPartial.Path) + "?<redacted>";
                Trace.Line($"Url          : {tracedFullUrl}");

                string path =
                    context.Request.Url.AbsolutePath;

                // CORS: lets browser-based clients (which send a preflight OPTIONS because of the custom
                // X-Nexus-Token header) talk to the gateway, but only when a token protects it. Without a
                // token, a request that declares a browser Origin is refused (see CorsPolicy).
                string token = Token;
                string origin = context.Request.Headers["Origin"];
                string host = context.Request.Headers["Host"];
                int port = RequestGuards.PortOfPrefix(Prefix);
                string cookie = PanelAuth.CookieFromHeader(context.Request.Headers["Cookie"]);
                bool validCookie = Panel.IsValidCookie(cookie);
                if (!CorsPolicy.IsOriginAllowed(token, origin)
                    && !CorsPolicy.IsSameOriginPanelRequest(origin, host, path, port, validCookie))
                {
                    await WriteResponse(context, 403, new ApiResponse
                    {
                        Success = false,
                        Error = "Cross-origin requests are refused when NEXUS_TOKEN is not set"
                    });
                    return;
                }

                if (CorsPolicy.SendCorsHeaders(token))
                {
                    context.Response.Headers["Access-Control-Allow-Origin"] = "*";
                    context.Response.Headers["Access-Control-Allow-Headers"] = "X-Nexus-Token, Content-Type";
                    context.Response.Headers["Access-Control-Allow-Methods"] = "GET, POST, OPTIONS";
                }

                if (context.Request.HttpMethod == "OPTIONS")
                {
                    context.Response.StatusCode = 204;
                    context.Response.Close();
                    return;
                }

                // Panel routes (/panel, /api/Guard/*, /api/Monitor/*, and /api/Work/Save with a cookie): Host check,
                // nonce redemption and cookie check, all decided by PanelPolicy.
                string nonce = RequestGuards.ParseQuery(context.Request.RawUrl)["nonce"];
                var decision = PanelPolicy.Decide(context.Request.HttpMethod, path, host, port,
                    !string.IsNullOrEmpty(nonce), validCookie, origin, context.Request.Headers["Sec-Fetch-Site"]);
                if (decision == PanelDecision.NotFound)
                {
                    await WriteResponse(context, 404, new ApiResponse { Success = false, Error = "Not found" });
                    return;
                }
                if (decision == PanelDecision.Forbidden)
                {
                    await WriteResponse(context, 403, new ApiResponse { Success = false, Error = "Forbidden" });
                    return;
                }
                if (decision == PanelDecision.Unauthorized)
                {
                    await WriteResponse(context, 401, new ApiResponse { Success = false, Error = "Unauthorized" });
                    return;
                }
                if (decision == PanelDecision.RedeemNonce)
                {
                    string session = Panel.RedeemNonce(nonce, DateTime.UtcNow);
                    if (session == null)
                    {
                        await WriteResponse(context, 401, new ApiResponse { Success = false, Error = "Unauthorized" });
                        return;
                    }
                    context.Response.StatusCode = 302;
                    context.Response.RedirectLocation = "/panel";
                    context.Response.Headers.Add("Set-Cookie", PanelAuth.SetCookieHeader(session));
                    context.Response.Close();
                    return;
                }
                bool panelSession = decision == PanelDecision.Allowed;
                if (panelSession && PanelPolicy.IsPanelPage(path))
                {
                    await WritePanelPage(context);
                    return;
                }

                bool isHealth = path.TrimEnd('/').Equals("/api/Health", StringComparison.OrdinalIgnoreCase);

                bool skipToken = panelSession && PanelPolicy.SkipsToken(path);
                if (!isHealth && !skipToken && !string.IsNullOrEmpty(token)
                    && !RequestGuards.TokenMatches(token, context.Request.Headers["X-Nexus-Token"]))
                {
                    await WriteResponse(context, 401, new ApiResponse
                    {
                        Success = false,
                        Error = "Unauthorized"
                    });
                    return;
                }

                // Health needs no E3D access: answer it without building a Router (whose controllers create providers).
                if (isHealth)
                {
                    await WriteResponse(context, 200, new ApiResponse { Success = true, Data = HealthInfo.Current() });
                    return;
                }

                if (!InFlight.TryEnter())
                {
                    await WriteResponse(context, 429, new ApiResponse
                    {
                        Success = false,
                        Error = "Too many requests in progress (max " + MaxInFlight + "); try again later"
                    });
                    return;
                }
                try
                {
                    await Dispatch(context, path, panelSession);
                }
                finally
                {
                    InFlight.Exit();
                }
            }
            catch (NexusException ex)
            {
                NexusLogger.Error(ex);

                await WriteResponse(
                    context,
                    ex.StatusCode,
                    new ApiResponse
                    {
                        Success = false,
                        Error = ex.Message
                    });
            }
            catch (Exception ex)
            {
                NexusLogger.Error(ex);

                await WriteResponse(
                    context,
                    500,
                    new ApiResponse
                    {
                        Success = false,
                        Error = "Internal Server Error"
                    });
            }
        }

        private async Task Dispatch(HttpListenerContext context, string path, bool panelSession)
        {
            NexusLogger.Info(
                $"{context.Request.HttpMethod} {path}");

            var router = new Router();

            string body = await ReadBody( context.Request);

            var routeContext = new RouteContext
            {
                Method = context.Request.HttpMethod,
                Path = context.Request.Url.AbsolutePath,
                Query = RequestGuards.ParseQuery(context.Request.RawUrl),
                Body = body,
                PanelSession = panelSession,
            };

            var result = router.Route(routeContext);

            await WriteResponse(
                context,
                200,
                result);
        }

        private async Task WriteResponse(
            HttpListenerContext context,
            int statusCode,
            object payload)
        {
            string json =
                JsonConvert.SerializeObject(
                    payload,
                    Formatting.Indented);

            byte[] buffer =
                Encoding.UTF8.GetBytes(json);

            context.Response.StatusCode =
                statusCode;

            context.Response.ContentType =
                "application/json; charset=utf-8";

            context.Response.ContentLength64 =
                buffer.Length;

            await context.Response.OutputStream
                .WriteAsync(
                    buffer,
                    0,
                    buffer.Length);

            context.Response.Close();
        }

        private async Task WritePanelPage(HttpListenerContext context)
        {
            byte[] buffer = PanelPage.Bytes();
            context.Response.StatusCode = 200;
            context.Response.ContentType = "text/html; charset=utf-8";
            foreach (string[] h in PanelPage.Headers) context.Response.Headers[h[0]] = h[1];
            context.Response.ContentLength64 = buffer.Length;
            await context.Response.OutputStream.WriteAsync(buffer, 0, buffer.Length);
            context.Response.Close();
        }

        private async Task<string> ReadBody(
            HttpListenerRequest request)
        {
            // Bounded (NEXUS_MAX_BODY, default 2 MB -> 413) and UTF-8 unless the Content-Type names a charset.
            return await RequestGuards.ReadBodyAsync(
                request.InputStream,
                request.ContentLength64,
                RequestGuards.MaxBodyBytes(Environment.GetEnvironmentVariable("NEXUS_MAX_BODY")),
                RequestGuards.BodyEncoding(request.ContentType));
        }
    }
}