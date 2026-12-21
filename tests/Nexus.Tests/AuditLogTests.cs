using System;
using System.IO;
using System.Linq;
using AVEVA_Nexus.Guard;
using Newtonsoft.Json.Linq;

namespace Nexus.Tests
{
    public static class AuditLogTests
    {
        static AuditEntry Entry(string tool, string script = null, string detail = null)
        {
            return new AuditEntry
            {
                Utc = DateTime.UtcNow, Tool = tool, Project = "DEMO", Mdb = "/MDB1", Status = "ok",
                ScriptSha256 = script == null ? null : AuditLog.Sha256Hex(script),
                ScriptHead = script, Detail = detail
            };
        }

        static JObject ParseRaw(string line)
        {
            using (var r = new Newtonsoft.Json.JsonTextReader(new StringReader(line)) { DateParseHandling = Newtonsoft.Json.DateParseHandling.None })
                return JObject.Load(r);
        }

        static void WithTempLog(Action<string> body)
        {
            string path = Path.Combine(Path.GetTempPath(), "nexus-audit-" + Guid.NewGuid().ToString("N") + ".jsonl");
            AuditLog.ResetForTests(path);
            try { body(path); }
            finally
            {
                AuditLog.ResetForTests(null);
                try { File.Delete(path); } catch { }
            }
        }

        public static void RunAll()
        {
            Program.Run("AuditLog_writes_one_json_line_per_entry_with_the_python_keys", () => WithTempLog(path =>
            {
                AuditLog.Append(Entry("run_pml", "!x = 1"));
                AuditLog.Append(Entry("save_work", null, "saved"));
                var lines = File.ReadAllLines(path);
                Check.Equal(2, lines.Length, "lines");
                var first = ParseRaw(lines[0]);
                Check.Equal(JTokenType.String, first["ts"].Type, "ts is a string");
                foreach (var k in new[] { "ts", "tool", "project", "mdb", "status", "script_sha256", "script_head" })
                    Check.True(first[k] != null, "key " + k);
                Check.Equal("run_pml", (string)first["tool"], "tool");
                Check.Equal(64, ((string)first["script_sha256"]).Length, "sha length");
                Check.True(((string)first["script_sha256"]).All(c => "0123456789abcdef".IndexOf(c) >= 0), "sha hex");
                Check.True(System.Text.RegularExpressions.Regex.IsMatch((string)first["ts"], @"^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}\+00:00$"), "ts iso seconds utc like python");
                var second = ParseRaw(lines[1]);
                Check.Equal("saved", (string)second["detail"], "detail");
                Check.True(second["script_sha256"] == null, "no script keys without script");
            }));

            Program.Run("AuditLog_truncates_head_to_200_and_detail_to_300", () => WithTempLog(path =>
            {
                AuditLog.Append(Entry("run_pml", new string('a', 500), new string('d', 500)));
                var o = JObject.Parse(File.ReadAllLines(path)[0]);
                Check.Equal(200, ((string)o["script_head"]).Length, "head");
                Check.Equal(300, ((string)o["detail"]).Length, "detail");
            }));

            Program.Run("AuditLog_recent_is_newest_first", () => WithTempLog(path =>
            {
                AuditLog.Append(Entry("one"));
                AuditLog.Append(Entry("two"));
                var r = AuditLog.Recent();
                Check.Equal(2, r.Count, "count");
                Check.Equal("two", r[0].Tool, "newest");
                Check.Equal("one", r[1].Tool, "oldest");
                Check.Equal(1, AuditLog.Recent(1).Count, "max");
            }));

            Program.Run("AuditLog_ring_keeps_the_last_200", () => WithTempLog(path =>
            {
                for (int i = 0; i < 250; i++) AuditLog.Append(Entry("t" + i));
                var r = AuditLog.Recent(1000);
                Check.Equal(200, r.Count, "count");
                Check.Equal("t249", r[0].Tool, "newest");
                Check.Equal("t50", r[199].Tool, "oldest");
                Check.Equal(250, File.ReadAllLines(path).Length, "file keeps all");
            }));

            Program.Run("AuditLog_unwritable_path_does_not_throw_and_keeps_the_entry", () =>
            {
                string dir = Path.Combine(Path.GetTempPath(), "nexus-audit-dir-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(dir);
                try
                {
                    AuditLog.ResetForTests(dir); // a directory cannot be opened as a file
                    AuditLog.Append(Entry("x"));
                    Check.Equal(1, AuditLog.Recent().Count, "kept in memory");
                }
                finally { AuditLog.ResetForTests(null); Directory.Delete(dir); }
            });

            Program.Run("AuditLog_path_for_uses_env_override_then_localappdata", () =>
            {
                Check.Equal(@"C:\Temp\a.jsonl", AuditLog.PathFor(n => n == "NEXUS_AUDIT_LOG" ? @"C:\Temp\a.jsonl" : null), "explicit");
                Check.Equal(Path.Combine(@"C:\Users\x", "NexusMCP", "audit.jsonl"),
                    AuditLog.PathFor(n => n == "LOCALAPPDATA" ? @"C:\Users\x" : null), "default");
            });

            Program.Run("AuditLog_appends_while_another_process_holds_the_file_open", () => WithTempLog(path =>
            {
                using (var other = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
                {
                    AuditLog.Append(Entry("shared"));
                }
                var lines = File.ReadAllLines(path);
                Check.Equal(1, lines.Length, "line written");
                Check.Equal("shared", (string)JObject.Parse(lines[0])["tool"], "tool");
            }));

            Program.Run("AuditLog_concurrent_appends_write_whole_lines", () => WithTempLog(path =>
            {
                var threads = Enumerable.Range(0, 8).Select(t => new System.Threading.Thread(() =>
                {
                    for (int i = 0; i < 25; i++) AuditLog.Append(Entry("c" + t));
                })).ToList();
                threads.ForEach(t => t.Start());
                threads.ForEach(t => t.Join());
                var lines = File.ReadAllLines(path);
                Check.Equal(200, lines.Length, "lines");
                foreach (var l in lines) JObject.Parse(l);
            }));
        }
    }
}
