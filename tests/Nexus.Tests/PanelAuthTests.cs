using System;
using AVEVA_Nexus.Http;
using AVEVA_Nexus.Validation;

namespace Nexus.Tests
{
    public static class PanelAuthTests
    {
        static readonly DateTime T0 = new DateTime(2026, 11, 23, 10, 0, 0, DateTimeKind.Utc);

        public static void RunAll()
        {
            Program.Run("PanelAuth_nonce_is_64_hex_chars_and_unique", () =>
            {
                var a = new PanelAuth();
                string n1 = a.IssueNonce(T0), n2 = a.IssueNonce(T0);
                Check.Equal(64, n1.Length, "length");
                Check.True(System.Text.RegularExpressions.Regex.IsMatch(n1, "^[0-9a-f]{64}$"), "hex");
                Check.True(n1 != n2, "unique");
            });

            Program.Run("PanelAuth_nonce_redeems_once", () =>
            {
                var a = new PanelAuth();
                string n = a.IssueNonce(T0);
                Check.True(a.RedeemNonce(n, T0.AddSeconds(1)) != null, "first");
                Check.True(a.RedeemNonce(n, T0.AddSeconds(2)) == null, "second");
            });

            Program.Run("PanelAuth_nonce_expires_after_60_seconds", () =>
            {
                var a = new PanelAuth();
                string n = a.IssueNonce(T0);
                Check.True(a.RedeemNonce(n, T0.AddSeconds(61)) == null, "+61s");
                string m = a.IssueNonce(T0);
                Check.True(a.RedeemNonce(m, T0.AddSeconds(60)) != null, "+60s");
            });

            Program.Run("PanelAuth_unknown_or_empty_nonce_is_refused", () =>
            {
                var a = new PanelAuth();
                a.IssueNonce(T0);
                Check.True(a.RedeemNonce("deadbeef", T0) == null, "unknown");
                Check.True(a.RedeemNonce(null, T0) == null, "null");
                Check.True(a.RedeemNonce("", T0) == null, "empty");
            });

            Program.Run("PanelAuth_cookie_from_redeem_is_valid_and_random_is_not", () =>
            {
                var a = new PanelAuth();
                string c = a.RedeemNonce(a.IssueNonce(T0), T0);
                Check.Equal(64, c.Length, "cookie length");
                Check.True(a.IsValidCookie(c), "valid");
                Check.True(!a.IsValidCookie("not-a-cookie"), "random");
                Check.True(!a.IsValidCookie(null), "null");
                Check.True(!a.IsValidCookie(""), "empty");
                var other = new PanelAuth();
                Check.True(!a.IsValidCookie(other.RedeemNonce(other.IssueNonce(T0), T0)), "cookie of another instance");
            });

            Program.Run("PanelAuth_new_instance_invalidates_old_cookies", () =>
            {
                var old = new PanelAuth();
                string c = old.RedeemNonce(old.IssueNonce(T0), T0);
                var fresh = new PanelAuth();
                Check.True(old.IsValidCookie(c), "old still valid in old");
                Check.True(!fresh.IsValidCookie(c), "invalid in new instance");
            });

            Program.Run("PanelAuth_revoke_invalidates_cookies_and_nonces", () =>
            {
                var a = new PanelAuth();
                string c = a.RedeemNonce(a.IssueNonce(T0), T0);
                string pending = a.IssueNonce(T0);
                a.Revoke();
                Check.True(!a.IsValidCookie(c), "cookie");
                Check.True(a.RedeemNonce(pending, T0) == null, "nonce");
            });

            Program.Run("PanelAuth_cookie_is_found_in_a_cookie_header", () =>
            {
                Check.Equal("abc", PanelAuth.CookieFromHeader("a=1; nexus_panel=abc; b=2"), "middle");
                Check.Equal("abc", PanelAuth.CookieFromHeader("nexus_panel=abc"), "only");
                Check.True(PanelAuth.CookieFromHeader("a=1") == null, "absent");
                Check.True(PanelAuth.CookieFromHeader(null) == null, "null");
                Check.True(PanelAuth.CookieFromHeader("xnexus_panel=abc") == null, "prefix lookalike");
            });

            Program.Run("PanelAuth_set_cookie_header_is_httponly_samesite_strict", () =>
            {
                Check.Equal("nexus_panel=abc; HttpOnly; SameSite=Strict; Path=/", PanelAuth.SetCookieHeader("abc"), "header");
            });

            Program.Run("PanelPolicy_decides_each_request", () =>
            {
                const int P = 5001;
                string H = "localhost:" + P;
                Check.True(PanelPolicy.Decide("GET", "/api/Element/Get", H, P, true, true) == PanelDecision.NotPanel, "other");
                Check.True(PanelPolicy.Decide("GET", "/api/Health", "evil.com", P, false, false) == PanelDecision.NotPanel, "health");
                Check.True(PanelPolicy.Decide("GET", "/panel", H, P, true, false) == PanelDecision.RedeemNonce, "nonce");
                Check.True(PanelPolicy.Decide("GET", "/panel", "localhost.evil.com:5001", P, true, false) == PanelDecision.Forbidden, "nonce bad host");
                Check.True(PanelPolicy.Decide("GET", "/panel", H, P, false, true) == PanelDecision.Allowed, "panel cookie");
                Check.True(PanelPolicy.Decide("GET", "/panel", H, P, false, false) == PanelDecision.Unauthorized, "panel no cookie");
                Check.True(PanelPolicy.Decide("POST", "/api/Guard/Set", H, P, false, false) == PanelDecision.Unauthorized, "guard no cookie");
                Check.True(PanelPolicy.Decide("POST", "/api/Guard/Set", "127.0.0.1:5001", P, false, true) == PanelDecision.Allowed, "guard cookie");
                Check.True(PanelPolicy.Decide("GET", "/api/Monitor/State", H, P, false, false) == PanelDecision.Unauthorized, "monitor no cookie");
                Check.True(PanelPolicy.Decide("GET", "/api/Monitor/State", H, P, false, true) == PanelDecision.Allowed, "monitor cookie");
                Check.True(PanelPolicy.Decide("GET", "/api/Monitor/State", "evil.com", P, false, true) == PanelDecision.Forbidden, "monitor bad host");
                Check.True(PanelPolicy.Decide("GET", "/api/Guard/X", "evil.com", P, false, false) == PanelDecision.Forbidden, "guard bad host");
                Check.True(PanelPolicy.Decide("POST", "/api/Work/Save", H, P, false, true) == PanelDecision.Allowed, "save cookie");
                Check.True(PanelPolicy.Decide("POST", "/api/Work/Save", H, P, false, false) == PanelDecision.NotPanel, "save no cookie");
                Check.True(PanelPolicy.Decide("GET", "/PANEL/", H, P, false, true) == PanelDecision.Allowed, "case and slash");
            });

            Program.Run("PanelPolicy_token_skip_only_on_panel_routes", () =>
            {
                Check.True(PanelPolicy.SkipsToken("/api/Work/Save"), "save");
                Check.True(PanelPolicy.SkipsToken("/api/Guard/Get"), "guard");
                Check.True(PanelPolicy.SkipsToken("/api/Monitor/State"), "monitor");
                Check.True(!PanelPolicy.SkipsToken("/api/Element/Get"), "element");
                Check.True(!PanelPolicy.SkipsToken("/api/PML/Execute"), "pml");
                Check.True(!PanelPolicy.SkipsToken("/panel"), "panel itself is not an api route");
            });

            Program.Run("RequestGuards_IsLocalHostHeader_accepts_only_exact_loopback_with_port", () =>
            {
                Check.True(RequestGuards.IsLocalHostHeader("localhost:5001", 5001), "localhost");
                Check.True(RequestGuards.IsLocalHostHeader("LOCALHOST:5001", 5001), "case");
                Check.True(RequestGuards.IsLocalHostHeader("127.0.0.1:5001", 5001), "ip");
                Check.True(!RequestGuards.IsLocalHostHeader("localhost.evil.com:5001", 5001), "lookalike");
                Check.True(!RequestGuards.IsLocalHostHeader("localhost:5002", 5001), "port");
                Check.True(!RequestGuards.IsLocalHostHeader("localhost", 5001), "no port");
                Check.True(!RequestGuards.IsLocalHostHeader("evil.com", 5001), "other");
                Check.True(!RequestGuards.IsLocalHostHeader(null, 5001), "null");
                Check.True(!RequestGuards.IsLocalHostHeader("", 5001), "empty");
            });

            Program.Run("RequestGuards_PortOfPrefix_reads_the_port_of_a_prefix", () =>
            {
                Check.Equal(5001, RequestGuards.PortOfPrefix("http://localhost:5001/"), "explicit");
                Check.Equal(80, RequestGuards.PortOfPrefix("http://localhost/"), "default");
            });
        }
    }
}
