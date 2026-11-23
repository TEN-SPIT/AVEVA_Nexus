using System.Text.RegularExpressions;
using AVEVA_Nexus.Http;

namespace Nexus.Tests
{
    public static class PanelPageTests
    {
        public static void RunAll()
        {
            Program.Run("Panel_has_the_four_tabs_and_polls_the_state_route", () =>
            {
                string html = PanelPage.Html();
                foreach (string id in new[] { "tab-permisos", "tab-cambios", "tab-sesiones", "tab-actividad" })
                    Check.True(html.Contains("id=\"" + id + "\""), "has " + id);
                Check.True(html.Contains("/api/Monitor/State"), "polls state");
                Check.True(html.Contains("/api/Work/Save") && html.Contains("/api/Guard/Panic"), "calls routes");
            });

            Program.Run("Panel_bytes_have_no_BOM_and_the_security_headers_are_set", () =>
            {
                byte[] b = PanelPage.Bytes();
                Check.True(b.Length > 3 && !(b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF), "no BOM");
                Check.True(System.Text.Encoding.UTF8.GetString(b).TrimStart().StartsWith("<!"), "starts with the doctype");
                var h = new System.Collections.Generic.Dictionary<string, string>();
                foreach (string[] kv in PanelPage.Headers) h[kv[0]] = kv[1];
                Check.Equal("no-store", h["Cache-Control"], "no-store");
                Check.Equal("nosniff", h["X-Content-Type-Options"], "nosniff");
                Check.Equal("DENY", h["X-Frame-Options"], "frame deny");
                Check.Equal("no-referrer", h["Referrer-Policy"], "referrer");
                string csp = h["Content-Security-Policy"];
                Check.True(csp.Contains("default-src 'none'") && csp.Contains("connect-src 'self'") && csp.Contains("frame-ancestors 'none'"), "csp");
                Check.True(!csp.Contains("http"), "csp names no external origin");
            });

            Program.Run("Panel_trace_redacts_the_nonce_of_the_panel_url_only", () =>
            {
                Check.Equal("/panel?<redacted>", PanelPage.RedactForTrace("/panel?nonce=abc"), "panel");
                Check.Equal("/PANEL/?<redacted>", PanelPage.RedactForTrace("/PANEL/?nonce=abc"), "case and slash");
                Check.Equal("/panel", PanelPage.RedactForTrace("/panel"), "no query");
                Check.Equal("/api/Element/Get?dbref=%3D1", PanelPage.RedactForTrace("/api/Element/Get?dbref=%3D1"), "other routes unchanged");
            });

            Program.Run("Panel_makes_no_external_requests", () =>
            {
                string html = PanelPage.Html();
                Check.True(!Regex.IsMatch(html, @"(src|href)\s*=\s*[""']?\s*(https?:)?//", RegexOptions.IgnoreCase), "no external src/href");
                Check.True(!Regex.IsMatch(html, @"url\(\s*[""']?\s*(https?:)?//", RegexOptions.IgnoreCase), "no external css url");
                Check.True(!html.Contains("@import"), "no @import");
            });

            Program.Run("Panel_uses_inline_confirmation_not_browser_dialogs", () =>
            {
                string html = PanelPage.Html();
                Check.True(!html.Contains("window.confirm(") && !Regex.IsMatch(html, @"(^|[^.\w])(confirm|alert)\("), "no confirm/alert");
            });

            Program.Run("Panel_has_no_HTML_or_code_injection_sinks_and_uses_textContent", () =>
            {
                string html = PanelPage.Html();
                Check.True(html.Contains("textContent"), "uses textContent");
                Check.True(!Regex.IsMatch(html, @"innerHTML"), "no innerHTML at all");
                foreach (string sink in new[] { "outerHTML", "insertAdjacentHTML", "document.write", "eval(", "new Function" })
                    Check.True(!html.Contains(sink), "no " + sink);
            });

            Program.Run("Panel_bounds_requests_with_an_abort_timeout_and_caps_rendered_rows", () =>
            {
                string html = PanelPage.Html();
                Check.True(Regex.IsMatch(html, @"const FETCH_TIMEOUT_MS = [0-9]+"), "timeout constant");
                Check.True(html.Contains("new AbortController()") && html.Contains("signal: ctl.signal"), "abort controller used");
                Check.True(Regex.IsMatch(html, @"const MAX_ROWS = [0-9]+"), "row cap constant");
                Check.True(html.Contains("renderFailed:"), "distinct render-error text");
            });

            Program.Run("Panel_keeps_UI_text_in_one_string_table", () =>
            {
                Check.True(PanelPage.Html().Contains("const T = {"), "string table");
            });
        }
    }
}
