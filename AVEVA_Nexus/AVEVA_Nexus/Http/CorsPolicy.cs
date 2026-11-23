using AVEVA_Nexus.Validation;

namespace AVEVA_Nexus.Http
{
    // Cross-origin rules. Pure logic: must not reference Aveva.* (it is compiled by the unit-test runner).
    //
    // With a token configured, browser clients may talk to the API from any origin: the token is the protection.
    // Without a token (the local, token-less setup) nothing stops other web pages from calling the API through the
    // user's browser, so any request that declares an Origin is refused and no CORS headers are sent.
    public static class CorsPolicy
    {
        public static bool SendCorsHeaders(string token)
        {
            return !string.IsNullOrEmpty(token);
        }

        // The panel's own page calling the panel routes: Origin and Host are both exactly the local server's
        // address (localhost or 127.0.0.1 on its port) and the path is /panel, /api/Guard/* or /api/Monitor/*.
        public static bool IsSameOriginPanelRequest(string origin, string host, string path, int port)
        {
            if (string.IsNullOrEmpty(origin) || string.IsNullOrEmpty(host) || string.IsNullOrEmpty(path)) return false;
            string suffix = ":" + port;
            bool originOk = origin == "http://localhost" + suffix || origin == "http://127.0.0.1" + suffix;
            if (!originOk || !RequestGuards.IsLocalHostHeader(host, port)) return false;
            return path.TrimEnd('/').Equals("/panel", System.StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("/api/Guard/", System.StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("/api/Monitor/", System.StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsOriginAllowed(string token, string origin)
        {
            return string.IsNullOrEmpty(origin) || SendCorsHeaders(token);
        }
    }
}
