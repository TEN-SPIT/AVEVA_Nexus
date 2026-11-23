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
