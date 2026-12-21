using System;
using System.Net;
using System.Net.Sockets;

namespace AVEVA_Nexus.Http
{
    // Which address the HTTP listener binds when nobody chose one (docs/manager/protocol.md, "Ports and autostart"):
    //  - SetPrefix (PML panel, launcher macros) or the NEXUS_PORT autostart chose the prefix: it is used as is;
    //  - NEXUS_PORT is set: the prefix is left alone, as before (the autostart sets it from NEXUS_PORT);
    //  - otherwise the OS gives a free loopback port and the listener binds http://localhost:<port>/; if that bind
    //    fails (another process took the port in between) another free port is tried, up to MaxAttempts.
    // Pure logic: no Aveva.* references (it is compiled by the unit-test runner).
    public static class PortSelection
    {
        public const int MaxAttempts = 5;

        public static bool ShouldPickFreePort(bool prefixIsExplicit, string nexusPortVariable)
        {
            return !prefixIsExplicit && string.IsNullOrWhiteSpace(nexusPortVariable);
        }

        public static string LoopbackPrefix(int port)
        {
            return "http://localhost:" + port + "/";
        }

        // A loopback port free right now (it may be taken again before the caller binds it: see StartOnFreePort).
        public static int PickFreeLoopbackPort()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            try { return ((IPEndPoint)probe.LocalEndpoint).Port; }
            finally { probe.Stop(); }
        }

        // Calls start(prefix) with a new free port until it succeeds, at most `attempts` times. Returns what start
        // returned and the prefix it used; rethrows the last failure when every attempt failed.
        public static T StartOnFreePort<T>(Func<int> pickPort, Func<string, T> start, int attempts, out string prefix)
        {
            if (attempts < 1) attempts = 1;
            Exception last = null;
            for (int i = 0; i < attempts; i++)
            {
                string candidate = null;
                try
                {
                    candidate = LoopbackPrefix(pickPort());
                    T started = start(candidate);
                    prefix = candidate;
                    return started;
                }
                catch (Exception ex)
                {
                    last = ex;
                    Logging.NexusLogger.Info("HTTP bind on " + (candidate ?? "a free port") + " failed (attempt "
                        + (i + 1) + "/" + attempts + "): " + ex.Message);
                }
            }
            throw last;
        }

        // Address another local process can call for a listener prefix: "+", "*" and "0.0.0.0" become localhost.
        public static string BaseUrlOf(string prefix)
        {
            if (string.IsNullOrWhiteSpace(prefix)) return null;
            try
            {
                var uri = new Uri(prefix.Replace("+", "localhost").Replace("*", "localhost"));
                string host = uri.Host == "0.0.0.0" ? "localhost" : uri.Host;
                if (uri.HostNameType == UriHostNameType.IPv6) host = "[" + host.Trim('[', ']') + "]";
                return uri.Scheme + "://" + host + ":" + uri.Port + "/";
            }
            catch (UriFormatException) { return null; }
        }
    }
}
