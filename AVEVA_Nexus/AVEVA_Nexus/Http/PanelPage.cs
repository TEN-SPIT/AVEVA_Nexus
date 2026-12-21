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

        // Security headers of the page: one self-contained file (inline script and style, fetch to its own origin).
        public const string ContentSecurityPolicy =
            "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; connect-src 'self'; "
            + "img-src 'self' data:; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";

        public static readonly string[][] Headers =
        {
            new[] { "Cache-Control", "no-store" },
            new[] { "X-Content-Type-Options", "nosniff" },
            new[] { "X-Frame-Options", "DENY" },
            new[] { "Referrer-Policy", "no-referrer" },
            new[] { "Content-Security-Policy", ContentSecurityPolicy },
        };

        // UTF-8 bytes of the page without a byte-order mark (a stray U+FEFF would be rendered or break the doctype).
        public static byte[] Bytes()
        {
            return new System.Text.UTF8Encoding(false).GetBytes(Html().TrimStart('﻿'));
        }

        // The request URL as it may appear in a trace: the query of /panel carries the one-time nonce.
        public static string RedactForTrace(string rawUrl)
        {
            if (string.IsNullOrEmpty(rawUrl)) return rawUrl;
            int q = rawUrl.IndexOf('?');
            if (q < 0) return rawUrl;
            return PanelPolicy.IsPanelPage(rawUrl.Substring(0, q)) ? rawUrl.Substring(0, q) + "?<redacted>" : rawUrl;
        }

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
