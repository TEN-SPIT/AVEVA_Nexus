using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using AVEVA_Nexus.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace AVEVA_Nexus.Guard
{
    // Pure logic: no Aveva.* references (compiled by the unit-test runner).
    public sealed class AuditEntry
    {
        public DateTime Utc;
        public string Tool;
        public string Project;
        public string Mdb;
        public string Status;
        public string ScriptSha256;
        public string ScriptHead;
        public string Detail;
    }

    // Same JSONL format as mcp/audit.py, plus an in-memory ring of the last entries for the panel.
    // A failure to write the file is logged and swallowed; the entry stays in the ring.
    public static class AuditLog
    {
        const int RingSize = 200;
        const int HeadChars = 200;
        const int DetailChars = 300;

        static readonly object Gate = new object();
        static readonly List<AuditEntry> Ring = new List<AuditEntry>(); // oldest first
        static string _path;

        public static string PathFor(Func<string, string> env)
        {
            string explicitPath = env("NEXUS_AUDIT_LOG");
            if (!string.IsNullOrEmpty(explicitPath)) return explicitPath;
            string baseDir = env("LOCALAPPDATA");
            if (string.IsNullOrEmpty(baseDir)) baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(baseDir, "NexusMCP", "audit.jsonl");
        }

        public static string Sha256Hex(string script)
        {
            using (var sha = SHA256.Create())
            {
                var sb = new StringBuilder();
                foreach (byte b in sha.ComputeHash(Encoding.UTF8.GetBytes(script ?? ""))) sb.Append(b.ToString("x2"));
                return sb.ToString();
            }
        }

        // Pass null to go back to the default path.
        public static void ResetForTests(string path)
        {
            lock (Gate)
            {
                _path = path;
                Ring.Clear();
            }
        }

        public static void Append(AuditEntry e)
        {
            if (e == null) return;
            // Cut before the entry goes into the ring: the ring must never pin whole scripts in memory.
            e.ScriptHead = Cut(e.ScriptHead, HeadChars);
            e.Detail = Cut(e.Detail, DetailChars);
            lock (Gate)
            {
                Ring.Add(e);
                if (Ring.Count > RingSize) Ring.RemoveRange(0, Ring.Count - RingSize);
                try
                {
                    string path = _path ?? PathFor(Environment.GetEnvironmentVariable);
                    string dir = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    WriteLine(path, new UTF8Encoding(false).GetBytes(ToJson(e) + "\n"));
                }
                catch (Exception ex)
                {
                    try { NexusLogger.Info("could not write the audit log: " + ex.Message); } catch { }
                }
            }
        }

        public static IList<AuditEntry> Recent(int max = 200)
        {
            lock (Gate)
            {
                var result = new List<AuditEntry>();
                for (int i = Ring.Count - 1; i >= 0 && result.Count < max; i--) result.Add(Ring[i]);
                return result;
            }
        }

        // One Write call, shared read/write, so the Python MCP can append to the same file; retried on IOException.
        static void WriteLine(string path, byte[] bytes)
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    using (var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
                        fs.Write(bytes, 0, bytes.Length);
                    return;
                }
                catch (IOException)
                {
                    if (attempt >= 2) throw;
                    System.Threading.Thread.Sleep(20);
                }
            }
        }

        static string ToJson(AuditEntry e)
        {
            var o = new JObject
            {
                ["ts"] = e.Utc.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'+00:00'", System.Globalization.CultureInfo.InvariantCulture),
                ["tool"] = e.Tool,
                ["project"] = e.Project,
                ["mdb"] = e.Mdb,
                ["status"] = e.Status
            };
            if (e.ScriptSha256 != null)
            {
                o["script_sha256"] = e.ScriptSha256;
                o["script_head"] = Cut(e.ScriptHead, HeadChars) ?? "";
            }
            if (!string.IsNullOrEmpty(e.Detail)) o["detail"] = Cut(e.Detail, DetailChars);
            return o.ToString(Formatting.None);
        }

        static string Cut(string s, int n)
        {
            return s == null || s.Length <= n ? s : s.Substring(0, n);
        }
    }
}
