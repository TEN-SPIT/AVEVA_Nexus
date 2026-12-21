using System;
using System.Collections.Generic;
using System.Linq;
using AVEVA_Nexus.Config;
using AVEVA_Nexus.Exceptions;
using AVEVA_Nexus.Guard;
using AVEVA_Nexus.Integration;
using AVEVA_Nexus.Models;
using AVEVA_Nexus.Services;

namespace Nexus.Tests
{
    public static class GuardedRunTests
    {
        sealed class FakeLogFiles : ILogFiles
        {
            public string Path = "C:/Temp/logs/a.log";
            public string Text = "printed by E3D";
            public int Deleted;
            public bool ReadThrows;
            public string NewPath() { return Path; }
            public string ReadAndDelete(string path)
            {
                Deleted++;
                if (ReadThrows) throw new InvalidOperationException("boom");
                return Text;
            }
        }

        // DESI db "W" is Write, "B" stays Blocked; /MINE lives in W, /THEIRS in B.
        static FakeProvider Model()
        {
            var m = new FakeProvider();
            m.AddDb("W", "DESI").AddDb("B", "DESI");
            m.Add(m.World, "SITE", "/MINE", "W");
            m.Add(m.World, "SITE", "/THEIRS", "B");
            m.CurrentDbName = "W";
            GuardState.Current.Reset(m.ListDatabases());
            GuardState.Current.Set("W", DbState.Write);
            RunWatch.Current.ResetForTests();
            AuditLog.ResetForTests(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nexus-guardedrun-" + Guid.NewGuid().ToString("N") + ".jsonl"));
            return m;
        }

        static void Writable(Action body)
        {
            string old = Environment.GetEnvironmentVariable(ReadOnlyMode.VariableName);
            try
            {
                Environment.SetEnvironmentVariable(ReadOnlyMode.VariableName, "0");
                body();
            }
            finally
            {
                Environment.SetEnvironmentVariable(ReadOnlyMode.VariableName, old);
                GuardState.Current.Reset(null);
                RunWatch.Current.ResetForTests();
                AuditLog.ResetForTests(null);
            }
        }

        static RunRequest Req(string script, bool log = false)
        {
            return new RunRequest { Script = script, Log = log };
        }

        static PmlService Service(FakeProvider m, ILogFiles logs = null)
        {
            return new PmlService(m, logs ?? new FakeLogFiles());
        }

        static int StatusOf(Action a, string name)
        {
            var ex = Check.Throws<NexusException>(a, name);
            return ex == null ? 0 : ex.StatusCode;
        }

        static bool Locked(FakeProvider m) { return new SessionService(m).Info().GuardLocked; }

        public static void RunAll()
        {
            Program.Run("TopLevel_create_is_refused_while_a_Design_db_is_not_open_for_writing", () => Writable(() =>
            {
                var m = Model();
                Check.Equal(409, StatusOf(() => Service(m).Run(Req("NEW SITE /NEWONE")), "refused"), "status");
                Check.Equal(409, StatusOf(() => Service(m).Run(Req("new sit /NEWONE")), "abbreviated"), "abbreviated");
                Check.True(!ReadOnlyMode.IsOn, "refused before running: nothing touched, still writable");
            }));
            Program.Run("TopLevel_create_runs_when_every_Design_db_is_Write", () => Writable(() =>
            {
                var m = Model();
                GuardState.Current.Set("B", DbState.Write);
                Service(m).Run(Req("NEW SITE /NEWONE"));
            }));
            Program.Run("Inner_create_is_not_a_top_level_create", () => Writable(() =>
            {
                var m = Model();
                Check.True(!AVEVA_Nexus.Scripts.PmlScan.CreatesTopLevel("NEW ZONE /Z1"), "zone");
                Check.True(!AVEVA_Nexus.Scripts.PmlScan.CreatesTopLevel("$P NEW SITE"), "inside a $P text");
                Check.True(AVEVA_Nexus.Scripts.PmlScan.CreatesTopLevel("!a = 1; NEW SITE /X"), "after a semicolon");
            }));
            Program.Run("GuardLocked_violation_sets_it_and_Acknowledge_does_not_clear_it", () => Writable(() =>
            {
                var m = Model();
                m.OnRun = () => m.Touch("B", "claim");
                Service(m).Run(Req("!!a = 1"));
                Check.True(ReadOnlyMode.IsOn, "read-only after the violation");
                Check.True(Locked(m), "locked");
                RunWatch.Current.Acknowledge();
                Check.True(Locked(m), "still locked after Acknowledge");
            }));

            Program.Run("GuardLocked_after_Panic_with_a_prior_writable_run_and_no_save", () => Writable(() =>
            {
                var m = Model();
                Service(m).Run(Req("!!a = 1"));
                new GuardService(m).Panic(true);
                Check.True(ReadOnlyMode.IsOn, "panic is read-only");
                Check.True(Locked(m), "locked");
            }));

            Program.Run("GuardLocked_after_a_manual_switch_to_read_only_with_a_prior_run", () => Writable(() =>
            {
                var m = Model();
                Service(m).Run(Req("!!a = 1"));
                ReadOnlyMode.SetWritable(false);
                Check.True(Locked(m), "locked");
            }));

            Program.Run("GuardLocked_is_false_after_a_successful_Work_Save", () => Writable(() =>
            {
                var m = Model();
                Service(m).Run(Req("!!a = 1"));
                new WorkService(m).Save("{\"db\":\"W\"}");
                ReadOnlyMode.SetWritable(false);
                Check.True(!Locked(m), "claims released by the save");
            }));

            Program.Run("GuardLocked_is_false_when_nothing_was_ever_written", () => Writable(() =>
            {
                var m = Model();
                ReadOnlyMode.SetWritable(false);
                Check.True(!Locked(m), "read-only from the start");
            }));

            Program.Run("GuardLocked_is_false_in_writable_mode_whatever_the_flag", () => Writable(() =>
            {
                var m = Model();
                Service(m).Run(Req("!!a = 1"));
                Check.True(!ReadOnlyMode.IsOn, "writable");
                Check.True(!Locked(m), "not locked while writable");
            }));

            Program.Run("GuardLocked_a_refused_run_does_not_set_the_flag", () => Writable(() =>
            {
                var m = Model();
                Check.Equal(403, StatusOf(() => Service(m).Run(Req("SAVEWORK")), "refused"), "status");
                ReadOnlyMode.SetWritable(false);
                Check.True(!Locked(m), "a refusal wrote nothing");
            }));

            Program.Run("GuardLocked_Execute_that_runs_sets_the_flag", () => Writable(() =>
            {
                var m = Model();
                Service(m).Execute("!!a = 1");
                ReadOnlyMode.SetWritable(false);
                Check.True(Locked(m), "locked");
            }));

            Program.Run("GuardedRun_refuses_a_script_naming_a_blocked_db_element_with_403_and_does_not_run", () => Writable(() =>
            {
                var m = Model();
                Check.Equal(403, StatusOf(() => Service(m).Run(Req("CE /THEIRS")), "blocked"), "status");
                Check.Equal(0, m.RunUnits.Count, "RunScript not called");
            }));

            Program.Run("GuardedRun_refuses_SAVEWORK_with_403", () => Writable(() =>
            {
                var m = Model();
                Check.Equal(403, StatusOf(() => Service(m).Run(Req("SAVEWORK")), "save"), "status");
                Check.Equal(0, m.RunUnits.Count, "no run");
            }));

            Program.Run("GuardedRun_runs_a_legit_script", () => Writable(() =>
            {
                var m = Model();
                var r = Service(m).Run(Req("CE /MINE\n!!a = 1"));
                Check.True(r.Ok, "ok");
                Check.Equal(2, m.RunUnits.Count, "ran");
                Check.Equal(0, r.Violations.Count, "no violations");
            }));

            Program.Run("GuardedRun_fails_closed_when_DbOf_throws", () => Writable(() =>
            {
                var m = Model();
                m.DbOfThrows = true;
                Check.Equal(500, StatusOf(() => Service(m).Run(Req("CE /MINE")), "dbof"), "status");
                Check.Equal(0, m.RunUnits.Count, "no run");
            }));

            Program.Run("GuardedRun_parks_and_warns_when_the_current_db_is_not_write_afterwards", () => Writable(() =>
            {
                var m = Model();
                m.CurrentDbName = "B";
                var r = Service(m).Run(Req("!!a = 1"));
                Check.True(m.Parked, "parked");
                Check.True(r.Warnings.Count == 2, "warnings: before the run and after it");
                Check.True(r.Warnings.Any(w => w.Contains("moved to WORLD before running")), "up-front warning");
            }));

            Program.Run("GuardedRun_does_not_park_when_the_current_db_is_write", () => Writable(() =>
            {
                var m = Model();
                var r = Service(m).Run(Req("!!a = 1"));
                Check.True(!m.Parked, "not parked");
                Check.Equal(0, r.Warnings.Count, "no warning");
            }));

            Program.Run("GuardedRun_a_touch_of_a_blocked_db_during_the_run_is_a_violation_and_switches_to_read_only", () => Writable(() =>
            {
                var m = Model();
                var svc = Service(m);
                m.OnRun = () => m.Touch("B", "claim");
                var r = svc.Run(Req("!!a = 1"));
                Check.Equal(1, r.Violations.Count, "violations");
                Check.True(ReadOnlyMode.IsOn, "read-only afterwards");
                Check.Equal(1, RunWatch.Current.Pending().Count, "pending");
                RunWatch.Current.Acknowledge();
                Check.Equal(0, RunWatch.Current.Pending().Count, "acknowledged");
                Check.Equal(1, RunWatch.Current.All().Count, "all");
            }));

            Program.Run("GuardedRun_a_touch_of_an_unknown_db_or_the_sentinel_is_a_violation", () => Writable(() =>
            {
                var m = Model();
                var svc = Service(m);
                m.OnRun = () => { m.Touch("?", "change"); m.Touch("NOSUCHDB", "change"); };
                var r = svc.Run(Req("!!a = 1"));
                Check.Equal(2, r.Violations.Count, "both violate");
            }));

            Program.Run("GuardedRun_a_touch_of_a_write_db_is_fine", () => Writable(() =>
            {
                var m = Model();
                var svc = Service(m);
                m.OnRun = () => m.Touch("W", "change");
                var r = svc.Run(Req("!!a = 1"));
                Check.Equal(0, r.Violations.Count, "none");
                Check.True(!ReadOnlyMode.IsOn, "still writable");
            }));

            Program.Run("GuardedRun_a_touch_outside_a_run_adds_nothing", () => Writable(() =>
            {
                var m = Model();
                Service(m);
                m.Touch("B", "claim");
                Check.Equal(0, RunWatch.Current.Pending().Count, "nothing");
                Check.True(!ReadOnlyMode.IsOn, "still writable");
            }));

            Program.Run("GuardedRun_a_grant_during_the_run_does_not_stop_its_violation", () => Writable(() =>
            {
                var m = Model();
                var svc = Service(m);
                m.OnRun = () =>
                {
                    GuardState.Current.Set("B", DbState.Write);
                    m.Touch("B", "claim");
                };
                var r = svc.Run(Req("!!a = 1"));
                Check.Equal(1, r.Violations.Count, "snapshot decides");
            }));

            Program.Run("GuardedRun_audits_every_call_with_its_status", () => Writable(() =>
            {
                var m = Model();
                var svc = Service(m);
                svc.Run(Req("!!a = 1"));
                Check.Throws<NexusException>(() => svc.Run(Req("SAVEWORK")), "refused");
                svc.Run(Req("FAIL now"));
                m.OnRun = () => m.Touch("B", "claim");
                svc.Run(Req("!!a = 1"));
                var entries = AuditLog.Recent().Reverse().ToList();
                Check.Equal(4, entries.Count, "one per call");
                Check.Equal("ok", entries[0].Status, "ok");
                Check.Equal("refused", entries[1].Status, "refused");
                Check.Equal("pml_errors", entries[2].Status, "pml_errors");
                Check.Equal("violation", entries[3].Status, "violation");
                Check.Equal("run_pml", entries[0].Tool, "tool");
                Check.Equal("TST", entries[0].Project, "project");
                Check.Equal("/TST-MDB", entries[0].Mdb, "mdb");
                Check.True(entries[0].ScriptSha256 != null, "hash");
            }));

            Program.Run("GuardedExecute_scans_checks_audits_and_runs", () => Writable(() =>
            {
                var m = Model();
                var svc = Service(m);
                Check.True(svc.Execute("!!a = 1"), "ran");
                Check.Equal(403, StatusOf(() => svc.Execute("CE /THEIRS"), "blocked"), "blocked");
                Check.Equal(403, StatusOf(() => svc.Execute("SAVEWORK"), "save"), "save");
                Check.Equal(1, m.Executed.Count, "only the legit one ran");
                var entries = AuditLog.Recent().Reverse().ToList();
                Check.Equal(3, entries.Count, "audited");
                Check.Equal("pml_execute", entries[0].Tool, "tool");
                Check.Equal("refused", entries[1].Status, "refused");
            }));

            Program.Run("GuardedExecute_a_violation_fails_the_call_with_409_and_says_changes_were_not_discarded", () => Writable(() =>
            {
                var m = Model();
                var svc = Service(m);
                m.CurrentDbName = "B";
                // Execute has no OnRun hook: raise the touch from inside the command
                m.FailingLine = line => { m.Touch("B", "claim"); return false; };
                var ex = Check.Throws<NexusException>(() => svc.Execute("!!a = 1"), "violation");
                Check.Equal(409, ex.StatusCode, "status");
                Check.True(ex.Message.Contains("NOT discarded") && ex.Message.Contains("database B"), "message " + ex.Message);
                Check.True(m.Parked, "parked");
                Check.True(ReadOnlyMode.IsOn, "read-only");
                Check.Equal("violation", AuditLog.Recent()[0].Status, "audit");
            }));

            Program.Run("GuardedRun_wraps_with_ALPHA_LOG_after_the_scan_and_returns_the_log", () => Writable(() =>
            {
                var m = Model();
                var logs = new FakeLogFiles();
                var r = Service(m, logs).Run(Req("!!a = 1", true));
                var lines = m.RunUnits.SelectMany(u => u.Lines).ToList();
                Check.Equal("ALPHA LOG /C:/Temp/logs/a.log", lines.First(), "start");
                Check.Equal("ALPHA LOG END", lines.Last(), "end");
                Check.Equal("printed by E3D", r.Log, "log");
                Check.Equal(1, logs.Deleted, "read and deleted once");
            }));

            Program.Run("GuardedRun_without_log_does_not_wrap_and_log_is_null", () => Writable(() =>
            {
                var m = Model();
                var r = Service(m).Run(Req("!!a = 1"));
                Check.Equal(1, m.RunUnits.Count, "no wrap");
                Check.Equal(null, r.Log, "no log");
            }));

            Program.Run("GuardedRun_user_ALPHA_LOG_is_refused_even_with_log_on", () => Writable(() =>
            {
                var m = Model();
                Check.Equal(403, StatusOf(() => Service(m).Run(Req("ALPHA LOG /x.log", true)), "refused"), "status");
            }));

            Program.Run("GuardedRun_drops_ALPHA_LOG_errors", () => Writable(() =>
            {
                var m = Model();
                m.FailingLine = line => line.StartsWith("ALPHA LOG", StringComparison.Ordinal);
                var r = Service(m, new FakeLogFiles()).Run(Req("!!a = 1", true));
                Check.True(r.Ok, "ok after dropping ALPHA LOG errors");
                Check.Equal(0, r.Errors.Count, "errors");
            }));

            Program.Run("GuardedRun_skips_the_capture_when_the_log_path_has_spaces", () => Writable(() =>
            {
                var m = Model();
                var spaced = new FakeLogFiles { Path = "C:/Temp/with space/a.log" };
                var r = Service(m, spaced).Run(Req("!!a = 1", true));
                Check.Equal("(not captured: temp path has spaces)", r.Log, "message");
                Check.Equal(1, m.RunUnits.Count, "no wrap");
                Check.Equal(0, spaced.Deleted, "nothing read");
            }));

            Program.Run("GuardedRun_log_read_failure_does_not_fail_the_run", () => Writable(() =>
            {
                var m = Model();
                var r = Service(m, new FakeLogFiles { ReadThrows = true }).Run(Req("!!a = 1", true));
                Check.True(r.Ok, "ok");
                Check.True(r.Log != null && r.Log.StartsWith("(log not readable"), "message " + r.Log);
            }));

            Program.Run("GuardedRun_RunScript_throwing_after_a_blocked_touch_parks_and_audits_violation", () => Writable(() =>
            {
                var m = Model();
                m.CurrentDbName = "B";
                m.OnRun = () => { m.Touch("B", "claim"); throw new NexusException("E3D exploded", 500); };
                var ex = Check.Throws<NexusException>(() => Service(m).Run(Req("!!a = 1")), "throws");
                Check.Equal(409, ex.StatusCode, "status");
                Check.True(ex.Message.Contains("E3D exploded") && ex.Message.Contains("B"), "message " + ex.Message);
                Check.True(m.Parked, "parked");
                Check.Equal("violation", AuditLog.Recent()[0].Status, "audit");
                Check.True(ReadOnlyMode.IsOn, "read-only");
            }));

            Program.Run("GuardedRun_RunScript_throwing_without_violation_parks_and_audits_pml_errors", () => Writable(() =>
            {
                var m = Model();
                m.CurrentDbName = "B";
                m.OnRun = () => { throw new NexusException("E3D exploded", 500); };
                var ex = Check.Throws<NexusException>(() => Service(m).Run(Req("!!a = 1")), "throws");
                Check.Equal(500, ex.StatusCode, "original status");
                Check.True(m.Parked, "parked");
                Check.Equal("pml_errors", AuditLog.Recent()[0].Status, "audit");
            }));

            Program.Run("GuardedExecute_a_non_Nexus_exception_still_audits_parks_and_reports_violation", () => Writable(() =>
            {
                var m = Model();
                m.CurrentDbName = "B";
                m.FailingLine = line => { m.Touch("B", "claim"); throw new InvalidOperationException("raw"); };
                var ex = Check.Throws<NexusException>(() => Service(m).Execute("!!a = 1"), "throws");
                Check.Equal(409, ex.StatusCode, "status");
                Check.True(m.Parked, "parked");
                Check.Equal("violation", AuditLog.Recent()[0].Status, "audit");
            }));

            Program.Run("GuardedRun_a_scan_that_throws_is_a_403_refusal_and_nothing_runs", () => Writable(() =>
            {
                var m = Model();
                var old = PmlService.Scanner;
                try
                {
                    PmlService.Scanner = s => { throw new System.Text.RegularExpressions.RegexMatchTimeoutException(); };
                    Check.Equal(403, StatusOf(() => Service(m).Run(Req("!!a = 1")), "scan"), "run");
                    Check.Equal(403, StatusOf(() => Service(m).Execute("!!a = 1"), "scan"), "execute");
                }
                finally { PmlService.Scanner = old; }
                Check.Equal(0, m.RunUnits.Count + m.Executed.Count, "nothing ran");
                Check.Equal("refused", AuditLog.Recent()[0].Status, "audit");
            }));

            Program.Run("GuardedRun_read_only_is_rechecked_inside_the_gate", () => Writable(() =>
            {
                var m = Model();
                var svc = Service(m);
                ReadOnlyMode.SetWritable(false); // another run's violation switched Nexus to read-only
                Check.Equal(403, StatusOf(() => svc.Run(Req("!!a = 1")), "run"), "run");
                Check.Equal(403, StatusOf(() => svc.Execute("!!a = 1"), "execute"), "execute");
                Check.Equal(0, m.RunUnits.Count + m.Executed.Count, "nothing ran");
            }));
        }
    }
}
