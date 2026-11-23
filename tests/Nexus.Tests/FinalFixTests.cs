using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AVEVA_Nexus.Config;
using AVEVA_Nexus.Exceptions;
using AVEVA_Nexus.Guard;
using AVEVA_Nexus.Http;
using AVEVA_Nexus.Models;
using AVEVA_Nexus.Scripts;
using AVEVA_Nexus.Services;

namespace Nexus.Tests
{
    // Tests of the final fix wave: scan rules for the control object, selected-element parking, event backstop,
    // audit of read-only refusals and of the sandbox, bounded audit ring, discard warning in the panel.
    public static class FinalFixTests
    {
        static FakeProvider Model()
        {
            var m = new FakeProvider();
            m.AddDb("W", "DESI").AddDb("B", "DESI");
            m.Add(m.World, "SITE", "/MINE", "W");
            m.Add(m.World, "SITE", "/THEIRS", "B");
            m.CurrentDbName = "W";
            GuardState.Current = new GuardState();
            GuardState.Current.Reset(m.ListDatabases());
            GuardState.Current.Set("W", DbState.Write);
            RunWatch.Current.ResetForTests();
            GuardStartup.ResetForTests();
            return m;
        }

        static void Isolated(string readOnlyVar, Action body)
        {
            string old = Environment.GetEnvironmentVariable(ReadOnlyMode.VariableName);
            string log = Path.Combine(Path.GetTempPath(), "nexus-finalfix-" + Guid.NewGuid().ToString("N") + ".jsonl");
            try
            {
                Environment.SetEnvironmentVariable(ReadOnlyMode.VariableName, readOnlyVar);
                AuditLog.ResetForTests(log);
                body();
            }
            finally
            {
                Environment.SetEnvironmentVariable(ReadOnlyMode.VariableName, old);
                GuardState.Current = new GuardState();
                GuardStartup.ResetForTests();
                RunWatch.Current.ResetForTests();
                AuditLog.ResetForTests(null);
                try { File.Delete(log); } catch { }
            }
        }

        static RunRequest Req(string script) { return new RunRequest { Script = script }; }

        public static void RunAll()
        {
            // ---- finding 1c: scan rules --------------------------------------------------------------------------
            foreach (string bad in new[]
            {
                "!!nexusHost.SetWritable(true)", "!!NEXUSHOST.start()", "!h = object HostConfig()", "!x = !!hostconfig.Prefix()",
                "if (true) then\n  !!nexusHost.Stop()\nendif"
            })
            {
                string script = bad;
                Program.Run("Scan_refuses_the_control_object: " + script.Replace('\n', ' '), () =>
                    Check.True(PmlScan.Forbidden(script) != null, "refused"));
            }
            Program.Run("Scan_refuses_syscom_as_a_statement_and_says_so", () =>
            {
                foreach (string s in new[] { "syscom 'dir'", "SYSCOM |del x|", "!a = 1; syscom 'x'", "if (true) then syscom 'x'" })
                {
                    string reason = PmlScan.Forbidden(s);
                    Check.True(reason != null && reason.Contains("not allowed"), "refused: " + s);
                }
            });
            Program.Run("Scan_allows_the_words_in_strings_comments_and_longer_names", () =>
            {
                Check.True(PmlScan.Forbidden("!a = |nexushost|\n-- hostconfig\n$P syscom here") == null, "strings, comments, print");
                Check.True(PmlScan.Forbidden("!nexushostile = 1\n!x = :hostconfigs") == null, "longer words");
            });

            Program.Run("Guarded_script_touching_a_blocked_db_then_calling_SetWritable_is_refused_before_running", () => Isolated("0", () =>
            {
                var m = Model();
                var svc = new PmlService(m, new TempLogFiles());
                var ex = Check.Throws<NexusException>(() => svc.Run(Req("CE /THEIRS\n!!nexusHost.SetWritable(true)")), "refused");
                Check.Equal(403, ex.StatusCode, "status");
                Check.Equal(0, m.RunUnits.Count, "nothing ran");
                Check.True(!ReadOnlyMode.IsOn, "the scan refusal does not change the mode");
            }));

            // ---- finding 3: selected element --------------------------------------------------------------------
            Program.Run("Run_parks_at_WORLD_before_running_when_the_selected_element_is_in_a_non_write_db", () => Isolated("0", () =>
            {
                var m = Model();
                m.CurrentDbName = "B";
                bool parkedBeforeRun = false;
                m.OnRun = () => parkedBeforeRun = m.Parked;
                var r = new PmlService(m, new TempLogFiles()).Run(Req("!!a = 1"));
                Check.True(parkedBeforeRun, "parked before RunScript");
                Check.True(r.Warnings.Any(w => w.Contains("moved to WORLD before running")), "warning");
                Check.Equal(1, m.RunUnits.Count, "the run still happened");
            }));
            Program.Run("Run_does_not_park_up_front_when_the_current_db_is_Write", () => Isolated("0", () =>
            {
                var m = Model();
                bool parkedBeforeRun = true;
                m.OnRun = () => parkedBeforeRun = m.Parked;
                var r = new PmlService(m, new TempLogFiles()).Run(Req("!!a = 1"));
                Check.True(!parkedBeforeRun && !m.Parked, "no parking");
                Check.Equal(0, r.Warnings.Count, "no warning");
            }));
            Program.Run("Execute_parks_up_front_when_the_current_db_is_unknown", () => Isolated("0", () =>
            {
                var m = Model();
                m.CurrentDbName = null;
                new PmlService(m, new TempLogFiles()).Execute("!!a = 1");
                Check.True(m.Parked, "parked");
                Check.Equal(1, m.Executed.Count, "ran");
            }));

            // ---- finding 5: event backstop -----------------------------------------------------------------------
            Program.Run("Run_and_Execute_are_refused_503_when_the_touch_events_are_not_active_and_audited", () => Isolated("0", () =>
            {
                var m = Model();
                var svc = new PmlService(m, new TempLogFiles());
                m.TouchEventsActiveValue = false;
                int before = m.TouchListenerRegistrations;
                var ex = Check.Throws<NexusException>(() => svc.Run(Req("!!a = 1")), "run");
                Check.Equal(503, ex.StatusCode, "status");
                Check.True(ex.Message.Contains("events are not active"), ex.Message);
                Check.True(m.TouchListenerRegistrations > before, "subscription attempted again");
                Check.Equal(503, Check.Throws<NexusException>(() => svc.Execute("!!a = 1"), "execute").StatusCode, "execute status");
                Check.Equal(0, m.RunUnits.Count + m.Executed.Count, "nothing ran");
                Check.Equal("refused", AuditLog.Recent().First().Status, "audited");
            }));
            Program.Run("Run_works_when_the_retry_of_the_subscription_succeeds", () => Isolated("0", () =>
            {
                var m = Model();
                var svc = new PmlService(m, new TempLogFiles());
                m.TouchEventsActiveValue = false;
                m.HealOnListen = true;
                Check.True(svc.Run(Req("!!a = 1")).Ok, "ran after the retry");
            }));

            // ---- finding 12: read-only refusal audited, status unchanged -----------------------------------------
            Program.Run("Read_only_refusal_of_Run_and_Execute_is_403_with_the_same_message_and_audited", () => Isolated(null, () =>
            {
                var m = Model();
                var c = new AVEVA_Nexus.Controllers.PmlController(m);
                var ex = Check.Throws<NexusException>(() => c.Run("{\"script\":\"!!a = 1\"}"), "run");
                Check.Equal(403, ex.StatusCode, "run status");
                Check.Equal(ReadOnlyMode.BlockedMessage, ex.Message, "run message");
                Check.Equal("refused", AuditLog.Recent().First().Status, "run audited");
                Check.Equal("run_pml", AuditLog.Recent().First().Tool, "run tool");
                var ex2 = Check.Throws<NexusException>(() => c.Execute("{\"command\":\"!!a = 1\"}"), "execute");
                Check.Equal(403, ex2.StatusCode, "execute status");
                Check.Equal(ReadOnlyMode.BlockedMessage, ex2.Message, "execute message");
                Check.Equal("pml_execute", AuditLog.Recent().First().Tool, "execute audited");
                Check.Equal(0, m.RunUnits.Count + m.Executed.Count, "nothing ran");
            }));

            // ---- finding 6: ring bounded --------------------------------------------------------------------------
            Program.Run("AuditLog_ring_keeps_at_most_200_chars_of_the_script_head_and_300_of_the_detail", () => Isolated("0", () =>
            {
                string big = new string('x', 1000000);
                AuditLog.Append(new AuditEntry { Utc = DateTime.UtcNow, Tool = "run_pml", Status = "ok", ScriptSha256 = "s", ScriptHead = big, Detail = big });
                AuditEntry e = AuditLog.Recent().First();
                Check.True(e.ScriptHead.Length <= 200, "head " + e.ScriptHead.Length);
                Check.True(e.Detail.Length <= 300, "detail " + e.Detail.Length);
            }));

            // ---- finding 11: sandbox audit -----------------------------------------------------------------------
            Program.Run("Sandbox_save_and_delete_are_audited_ok_refused_and_error", () => Isolated("0", () =>
            {
                string dir = Path.Combine(Path.GetTempPath(), "nexus-sbx-" + Guid.NewGuid().ToString("N"));
                try
                {
                    var m = new FakeProvider();
                    var svc = new SandboxService(dir, m);
                    svc.Save("function", "mcpecho", "define function !!mcpecho()\nendfunction\n");
                    AuditEntry e = AuditLog.Recent().First();
                    Check.Equal("sandbox_save", e.Tool, "tool");
                    Check.Equal("ok", e.Status, "ok");
                    Check.True(e.Detail.Contains("function") && e.Detail.Contains("mcpecho"), "detail " + e.Detail);
                    Check.Equal("TST", e.Project, "project");

                    Check.Throws<NexusException>(() => svc.Save("function", "mcpecho", "define function !!mcpecho()\nsavework\nendfunction\n"), "scan");
                    Check.Equal("refused", AuditLog.Recent().First().Status, "refused");
                    Check.Throws<NexusException>(() => svc.Save("function", "BadName", "x"), "name");
                    Check.Equal("refused", AuditLog.Recent().First().Status, "bad name refused");

                    svc.Delete("function", "mcpecho");
                    e = AuditLog.Recent().First();
                    Check.Equal("sandbox_delete", e.Tool, "delete tool");
                    Check.Equal("ok", e.Status, "delete ok");
                    Check.Throws<NexusException>(() => svc.Delete("nope", "mcpecho"), "kind");
                    Check.Equal("refused", AuditLog.Recent().First().Status, "delete refused");

                    // an I/O failure is an error
                    string blocker = Path.Combine(Path.GetTempPath(), "nexus-sbx-file-" + Guid.NewGuid().ToString("N"));
                    File.WriteAllText(blocker, "x");
                    try
                    {
                        var bad = new SandboxService(blocker, m);   // a file where the folder should be
                        Check.Throws<Exception>(() => bad.Save("function", "mcpecho", "define function !!mcpecho()\nendfunction\n"), "io");
                        Check.Equal("error", AuditLog.Recent().First().Status, "error");
                    }
                    finally { File.Delete(blocker); }

                    // no provider: still audited, no project
                    new SandboxService(dir).Save("function", "mcpecho", "define function !!mcpecho()\nendfunction\n");
                    Check.True(AuditLog.Recent().First().Project == null && AuditLog.Recent().First().Status == "ok", "no provider");
                }
                finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
            }));

            // ---- finding 4: panel confirmation -------------------------------------------------------------------
            Program.Run("Panel_discard_confirmation_warns_that_manual_unsaved_changes_are_lost_too", () =>
            {
                string html = PanelPage.Html();
                Check.True(html.Contains("discardWarn:") && html.Contains("T.discardWarn"), "warning wired into the confirmation");
                Check.True(html.Contains("TAMBIEN tus cambios manuales sin guardar"), "text mentions the manual changes");
            });
        }
    }
}
