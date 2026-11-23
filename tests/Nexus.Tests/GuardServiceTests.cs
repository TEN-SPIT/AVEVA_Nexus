using System;
using System.Linq;
using AVEVA_Nexus.Config;
using AVEVA_Nexus.Controllers;
using AVEVA_Nexus.Exceptions;
using AVEVA_Nexus.Guard;
using AVEVA_Nexus.Services;

namespace Nexus.Tests
{
    public static class GuardServiceTests
    {
        static void Setup(Action<FakeProvider, GuardService> body)
        {
            string old = Environment.GetEnvironmentVariable(ReadOnlyMode.VariableName);
            string log = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nexus-guard-" + Guid.NewGuid().ToString("N") + ".jsonl");
            try
            {
                Environment.SetEnvironmentVariable(ReadOnlyMode.VariableName, "0");
                AuditLog.ResetForTests(log);
                GuardState.Current = new GuardState();
                RunWatch.Current.ResetForTests();
                var m = new FakeProvider().AddDb("PI/DESI/X", "DESI").AddDb("PI/CATA", "CATA").AddDb("PI/RO", "DESI", "READ");
                body(m, new GuardService(m));
            }
            finally
            {
                Environment.SetEnvironmentVariable(ReadOnlyMode.VariableName, old);
                GuardState.Current = new GuardState();
                RunWatch.Current.ResetForTests();
                AuditLog.ResetForTests(null);
                try { System.IO.File.Delete(log); } catch { }
            }
        }

        static int Status(Action a, string name)
        {
            return Check.Throws<NexusException>(a, name).StatusCode;
        }

        static void LastAudit(string status, string detailPart, string name)
        {
            AuditEntry e = AuditLog.Recent().First();
            Check.Equal("panel", e.Tool, name + " tool");
            Check.Equal(status, e.Status, name + " status");
            Check.True(detailPart == null || (e.Detail ?? "").Contains(detailPart), name + " detail <" + e.Detail + ">");
        }

        public static void RunAll()
        {
            Program.Run("Guard_every_route_without_panel_session_is_401_changes_nothing_and_is_audited", () => Setup((m, s) =>
            {
                Action[] calls =
                {
                    () => s.Set(false, "{\"db\":\"PI/DESI/X\",\"state\":\"write\"}"),
                    () => s.Mode(false, "{\"writable\":false}"),
                    () => s.Panic(false),
                    () => s.Acknowledge(false),
                    () => s.Discard(false, "{\"db\":\"PI/DESI/X\"}")
                };
                foreach (Action call in calls)
                {
                    Check.Equal(401, Status(call, "401"), "status");
                    LastAudit("refused", null, "401 audit");
                }
                Check.Equal(DbState.Blocked, GuardState.Current.Get("PI/DESI/X"), "unchanged");
                Check.True(!ReadOnlyMode.IsOn, "mode unchanged");
                Check.Equal(0, m.Discarded.Count, "no discard");
            }));

            Program.Run("Guard_Set_write_is_reflected_and_audited_with_the_registered_spelling", () => Setup((m, s) =>
            {
                s.Set(true, "{\"db\":\"pi/desi/x\",\"state\":\"WRITE\"}");
                Check.Equal(DbState.Write, GuardState.Current.Get("PI/DESI/X"), "write");
                LastAudit("ok", "set PI/DESI/X write", "audit");
                s.Set(true, "{\"db\":\"PI/DESI/X\",\"state\":\"valueonly\"}");
                Check.Equal(DbState.ValueOnly, GuardState.Current.Get("PI/DESI/X"), "valueonly");
                s.Set(true, "{\"db\":\"PI/DESI/X\",\"state\":\"blocked\"}");
                Check.Equal(DbState.Blocked, GuardState.Current.Get("PI/DESI/X"), "blocked");
            }));

            Program.Run("Guard_Set_validation_409_400", () => Setup((m, s) =>
            {
                Check.Equal(409, Status(() => s.Set(true, "{\"db\":\"NOPE\",\"state\":\"write\"}"), "unknown"), "unknown db");
                LastAudit("refused", "NOPE", "unknown audit");
                Check.Equal(400, Status(() => s.Set(true, "{\"db\":\"PI/DESI/X\",\"state\":\"admin\"}"), "bad"), "bad state");
                Check.Equal(400, Status(() => s.Set(true, "{\"db\":\"PI/DESI/X\"}"), "nostate"), "missing state");
                Check.Equal(400, Status(() => s.Set(true, "{\"state\":\"write\"}"), "nodb"), "missing db");
                Check.Equal(400, Status(() => s.Set(true, "{\"db\":\"PI/RO\",\"state\":\"write\"}"), "ro"), "read-only db");
                Check.Equal(DbState.Blocked, GuardState.Current.Get("PI/DESI/X"), "unchanged");
            }));

            Program.Run("Guard_Mode_sets_read_only_mode_and_audits", () => Setup((m, s) =>
            {
                s.Mode(true, "{\"writable\":false}");
                Check.True(ReadOnlyMode.IsOn, "read-only on");
                LastAudit("ok", "mode", "audit off");
                s.Mode(true, "{\"writable\":true}");
                Check.True(!ReadOnlyMode.IsOn, "read-only off");
                Check.Equal(400, Status(() => s.Mode(true, "{}"), "missing"), "writable required");
            }));

            Program.Run("Guard_Panic_blocks_write_dbs_and_turns_read_only_on", () => Setup((m, s) =>
            {
                s.Set(true, "{\"db\":\"PI/DESI/X\",\"state\":\"write\"}");
                s.Panic(true);
                Check.Equal(DbState.Blocked, GuardState.Current.Get("PI/DESI/X"), "blocked");
                Check.Equal(DbState.ValueOnly, GuardState.Current.Get("PI/CATA"), "cata default");
                Check.True(ReadOnlyMode.IsOn, "read-only on");
                LastAudit("ok", "panic", "audit");
            }));

            Program.Run("Guard_Acknowledge_clears_pending_and_does_not_enable_writing", () => Setup((m, s) =>
            {
                using (RunWatch.Current.Begin(new GuardState()))
                {
                    RunWatch.Current.OnTouch("PI/DESI/X", "write");
                }
                Check.True(ReadOnlyMode.IsOn, "the violation turned read-only on");
                Check.True(RunWatch.Current.Pending().Count > 0, "precondition: pending violation");
                s.Acknowledge(true);
                Check.Equal(0, RunWatch.Current.Pending().Count, "no pending");
                Check.True(ReadOnlyMode.IsOn, "still read-only");
                LastAudit("ok", "acknowledge", "audit");
            }));

            Program.Run("Guard_Discard_discards_a_db_of_the_mdb_only_and_always_audits", () => Setup((m, s) =>
            {
                s.Discard(true, "{\"db\":\"pi/desi/x\"}");
                Check.Equal("PI/DESI/X", m.Discarded.Single(), "discarded with registered spelling");
                LastAudit("ok", "discard PI/DESI/X", "audit ok");
                Check.Equal(409, Status(() => s.Discard(true, "{\"db\":\"OTHER\"}"), "other"), "not in mdb");
                LastAudit("refused", "OTHER", "audit refused");
                Check.Equal(400, Status(() => s.Discard(true, "{}"), "nodb"), "db required");
                Check.Equal(1, m.Discarded.Count, "still one");
            }));

            Program.Run("Guard_resets_state_lazily_from_the_provider_and_again_on_mdb_change", () => Setup((m, s) =>
            {
                Check.Equal(0, GuardState.Current.Snapshot().Count, "not reset before use");
                s.Set(true, "{\"db\":\"PI/DESI/X\",\"state\":\"write\"}");
                Check.Equal(3, GuardState.Current.Snapshot().Count, "reset on first use");
                m.AddDb("PI/NEW", "DESI");
                m.ChangeMdb();
                Check.Equal(4, GuardState.Current.Snapshot().Count, "reset on MDB change");
                Check.Equal(DbState.Blocked, GuardState.Current.Get("PI/DESI/X"), "grants dropped");
            }));

            Program.Run("GuardController_wraps_results_in_ApiResponse", () => Setup((m, s) =>
            {
                var c = new GuardController(m);
                Check.True(c.Panic(true).Success, "panic ok");
                Check.Equal(401, Status(() => c.Panic(false), "401"), "401");
            }));
        }
    }
}
