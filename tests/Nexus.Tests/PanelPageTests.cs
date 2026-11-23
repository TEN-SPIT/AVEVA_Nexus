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

            Program.Run("Panel_inserts_data_only_through_textContent_or_the_escape_helper", () =>
            {
                string html = PanelPage.Html();
                Check.True(html.Contains("textContent"), "uses textContent");
                foreach (Match m in Regex.Matches(html, @"innerHTML\s*=\s*([^;\r\n]*)"))
                {
                    string rhs = m.Groups[1].Value.Trim();
                    Check.True(rhs == "''" || rhs == "\"\"" || rhs.Contains("esc("), "innerHTML only empty or escaped: " + rhs);
                }
            });

            Program.Run("Panel_keeps_UI_text_in_one_string_table", () =>
            {
                Check.True(PanelPage.Html().Contains("const T = {"), "string table");
            });
        }
    }
}
