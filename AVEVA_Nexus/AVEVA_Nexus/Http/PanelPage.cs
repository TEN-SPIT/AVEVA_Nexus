using System;
using System.IO;
using System.Reflection;

namespace AVEVA_Nexus.Http
{
    // The panel web page. Embedded in the DLL as AVEVA_Nexus.Panel.panel.html; env NEXUS_PANEL_HTML (tests,
    // quick edits) reads the file at that path instead. AVEVA-free.
    public static class PanelPage
    {
        public const string ResourceName = "AVEVA_Nexus.Panel.panel.html";

        public static string Html()
        {
            string path = Environment.GetEnvironmentVariable("NEXUS_PANEL_HTML");
            if (!string.IsNullOrEmpty(path)) return File.ReadAllText(path, System.Text.Encoding.UTF8);
            using (Stream s = typeof(PanelPage).Assembly.GetManifestResourceStream(ResourceName))
            {
                if (s == null) throw new InvalidOperationException("Embedded resource not found: " + ResourceName);
                using (var r = new StreamReader(s, System.Text.Encoding.UTF8)) return r.ReadToEnd();
            }
        }
    }
}
