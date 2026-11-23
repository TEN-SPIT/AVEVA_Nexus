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
        Forbidden       // panel route with a Host header that is not the exact loopback: 403
    }

    // Which requests belong to the panel and what to do with them, decided from plain values so that
    // SimpleHttpServer only has to act on the result.
    public static class PanelPolicy
    {
        static string Norm(string path)
        {
            return (path ?? "").TrimEnd('/');
        }

        static bool IsPanelPage(string path)
        {
            return Norm(path).Equals("/panel", StringComparison.OrdinalIgnoreCase);
        }

        static bool IsGuardOrMonitor(string path)
        {
            return path != null
                && (path.StartsWith("/api/Guard/", StringComparison.OrdinalIgnoreCase)
                    || path.StartsWith("/api/Monitor/", StringComparison.OrdinalIgnoreCase));
        }

        static bool IsWorkSave(string path)
        {
            return Norm(path).Equals("/api/Work/Save", StringComparison.OrdinalIgnoreCase);
        }

        // Routes a panel session may call without X-Nexus-Token (the panel has no token).
        public static bool SkipsToken(string path)
        {
            return IsGuardOrMonitor(path) || IsWorkSave(path);
        }

        public static PanelDecision Decide(string method, string path, string host, int port, bool hasNonce, bool validCookie)
        {
            bool page = IsPanelPage(path);
            bool strict = page || IsGuardOrMonitor(path);
            if (!strict)
            {
                // /api/Work/Save is shared with MCP clients: only a valid cookie makes it a panel request.
                return IsWorkSave(path) && validCookie && RequestGuards.IsLocalHostHeader(host, port)
                    ? PanelDecision.Allowed
                    : PanelDecision.NotPanel;
            }
            if (!RequestGuards.IsLocalHostHeader(host, port)) return PanelDecision.Forbidden;
            if (page && hasNonce && string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase))
                return PanelDecision.RedeemNonce;
            return validCookie ? PanelDecision.Allowed : PanelDecision.Unauthorized;
        }
    }
}
