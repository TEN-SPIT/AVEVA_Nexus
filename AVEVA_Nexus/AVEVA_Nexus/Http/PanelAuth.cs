using AVEVA_Nexus.Validation;
using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace AVEVA_Nexus.Http
{
    // Authentication of the local panel: a one-time nonce (opened from E3D, valid 60 s) is traded for a session
    // cookie. Pure logic: must not reference Aveva.* (it is compiled by the unit-test runner).
    // A new instance (new Nexus process) or Revoke invalidates every cookie issued before.
    public sealed class PanelAuth
    {
        public const string CookieName = "nexus_panel";
        public static readonly TimeSpan NonceLifetime = TimeSpan.FromSeconds(60);

        readonly object _lock = new object();
        readonly Dictionary<string, DateTime> _nonces = new Dictionary<string, DateTime>();
        readonly HashSet<string> _cookies = new HashSet<string>();

        public string IssueNonce(DateTime utcNow)
        {
            string nonce = RandomHex();
            lock (_lock)
            {
                var expired = new List<string>();
                foreach (var kv in _nonces) if (utcNow - kv.Value > NonceLifetime) expired.Add(kv.Key);
                foreach (string k in expired) _nonces.Remove(k);
                _nonces[nonce] = utcNow;
            }
            return nonce;
        }

        // The cookie value for a valid, unused, unexpired nonce (which is consumed), else null.
        public string RedeemNonce(string nonce, DateTime utcNow)
        {
            if (string.IsNullOrEmpty(nonce)) return null;
            lock (_lock)
            {
                DateTime issued;
                if (!_nonces.TryGetValue(nonce, out issued)) return null;
                _nonces.Remove(nonce);
                if (utcNow - issued > NonceLifetime) return null;
                string cookie = RandomHex();
                _cookies.Add(cookie);
                return cookie;
            }
        }

        // Compares against every issued cookie without stopping at the first difference or match.
        public bool IsValidCookie(string cookie)
        {
            if (string.IsNullOrEmpty(cookie)) return false;
            bool found = false;
            lock (_lock)
            {
                foreach (string c in _cookies)
                    if (RequestGuards.TokenMatches(c, cookie)) found = true;
            }
            return found;
        }

        public void Revoke()
        {
            lock (_lock)
            {
                _nonces.Clear();
                _cookies.Clear();
            }
        }

        static string RandomHex()
        {
            var bytes = new byte[32];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            var sb = new StringBuilder(64);
            foreach (byte b in bytes) sb.Append(b.ToString("x2"));
            return sb.ToString();
        }

        public static string CookieFromHeader(string cookieHeader)
        {
            if (string.IsNullOrEmpty(cookieHeader)) return null;
            foreach (string part in cookieHeader.Split(';'))
            {
                string p = part.Trim();
                if (p.StartsWith(CookieName + "=", StringComparison.Ordinal))
                    return p.Substring(CookieName.Length + 1);
            }
            return null;
        }

        public static string SetCookieHeader(string cookie)
        {
            return CookieName + "=" + cookie + "; HttpOnly; SameSite=Strict; Path=/";
        }
    }

    public enum PanelDecision
    {
        NotPanel,       // an ordinary request: the usual token rules apply
        RedeemNonce,    // GET /panel?nonce=...: try to redeem, then 302 or 401
        Allowed,        // panel session (valid cookie) on a panel route
        Unauthorized,   // panel route without a valid cookie: 401
        Forbidden,      // wrong Host, or a cookie request that is not same-origin: 403
        NotFound        // a Guard/Monitor/Work route not under /api, or with empty segments: 404
    }

    // Which requests belong to the panel and what to do with them, decided from plain values so that
    // SimpleHttpServer only has to act on the result. Paths are segmented exactly like Router does
    // (Trim('/').Split('/')), so no spelling that reaches a handler can dodge the classification.
    public static class PanelPolicy
    {
        static string[] Segments(string path)
        {
            return (path ?? "").Trim('/').Split('/');
        }

        static bool Is(string[] seg, int i, string name)
        {
            return seg.Length > i && seg[i].Equals(name, StringComparison.OrdinalIgnoreCase);
        }

        // /panel (the page itself).
        public static bool IsPanelPage(string path)
        {
            var seg = Segments(path);
            return seg.Length == 1 && Is(seg, 0, "panel");
        }

        // Router's module segment (segments[1]) is Guard or Monitor, whatever segments[0] is.
        public static bool IsGuardOrMonitor(string path)
        {
            var seg = Segments(path);
            return Is(seg, 1, "Guard") || Is(seg, 1, "Monitor");
        }

        public static bool IsWorkSave(string path)
        {
            var seg = Segments(path);
            return Is(seg, 1, "Work") && Is(seg, 2, "Save");
        }

        // A panel-owned route under the proper root: /panel, /api/Guard/*, /api/Monitor/*.
        public static bool IsPanelRoute(string path)
        {
            return IsPanelPage(path) || (IsGuardOrMonitor(path) && Is(Segments(path), 0, "api"));
        }

        // Routes a panel session may call without X-Nexus-Token (the panel has no token).
        public static bool SkipsToken(string path)
        {
            return Is(Segments(path), 0, "api") && (IsGuardOrMonitor(path) || IsWorkSave(path));
        }

        public static PanelDecision Decide(string method, string path, string host, int port, bool hasNonce, bool validCookie)
        {
            return Decide(method, path, host, port, hasNonce, validCookie, null, null);
        }

        public static PanelDecision Decide(string method, string path, string host, int port, bool hasNonce, bool validCookie,
            string origin, string secFetchSite)
        {
            var seg = Segments(path);
            bool module = IsGuardOrMonitor(path) || (Is(seg, 1, "Work"));
            if (module && !Is(seg, 0, "api")) return PanelDecision.NotFound;
            // Empty segments ("/api//Guard/Set") are never a valid route: refuse them outright.
            if (seg.Length > 1 && System.Array.IndexOf(seg, "") >= 0) return PanelDecision.NotFound;

            bool page = IsPanelPage(path);
            bool strict = page || IsGuardOrMonitor(path);
            if (!strict && !(IsWorkSave(path) && validCookie)) return PanelDecision.NotPanel;
            if (!RequestGuards.IsLocalHostHeader(host, port)) return PanelDecision.Forbidden;
            if (page && hasNonce && string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase))
                return PanelDecision.RedeemNonce;
            if (!validCookie) return PanelDecision.Unauthorized;

            // Cookies are not isolated by port: a page on another localhost port can make the browser send them.
            if (!string.IsNullOrEmpty(origin) && !CorsPolicy.IsSameOrigin(origin, port)) return PanelDecision.Forbidden;
            if (!string.IsNullOrEmpty(secFetchSite)
                && !secFetchSite.Equals("same-origin", StringComparison.OrdinalIgnoreCase)
                && !secFetchSite.Equals("none", StringComparison.OrdinalIgnoreCase))
                return PanelDecision.Forbidden;
            return PanelDecision.Allowed;
        }
    }
}
