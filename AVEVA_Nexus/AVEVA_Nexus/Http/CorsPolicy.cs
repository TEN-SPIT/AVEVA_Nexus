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
            return IsSameOriginPanelRequest(origin, host, path, port, false);
        }

        // Same, and /api/Work/Save too (the panel's Save button) but only with a valid panel cookie.
        public static bool IsSameOriginPanelRequest(string origin, string host, string path, int port, bool validCookie)
        {
            if (string.IsNullOrEmpty(host) || string.IsNullOrEmpty(path)) return false;
            if (!IsSameOrigin(origin, port) || !RequestGuards.IsLocalHostHeader(host, port)) return false;
            return PanelPolicy.IsPanelRoute(path)
                || (validCookie && PanelPolicy.SkipsToken(path) && PanelPolicy.IsWorkSave(path));
        }

        // Origin exactly http://localhost:<port> or http://127.0.0.1:<port>.
        public static bool IsSameOrigin(string origin, int port)
        {
            if (string.IsNullOrEmpty(origin)) return false;
            string suffix = ":" + port;
            return origin == "http://localhost" + suffix || origin == "http://127.0.0.1" + suffix;
        }

        public static bool IsOriginAllowed(string token, string origin)
        {
            return string.IsNullOrEmpty(origin) || SendCorsHeaders(token);
        }
    }
}
