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
                GuardStartup.ResetForTests();
                RunWatch.Current.ResetForTests();
                var m = new FakeProvider().AddDb("PI/DESI/X", "DESI").AddDb("PI/CATA", "CATA").AddDb("PI/RO", "DESI", "READ");
                body(m, new GuardService(m));
            }
            finally
            {
                Environment.SetEnvironmentVariable(ReadOnlyMode.VariableName, old);
                GuardState.Current = new GuardState();
                GuardStartup.ResetForTests();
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

            Program.Run("Guard_grants_survive_separate_service_and_router_instances_like_one_per_request", () => Setup((m, s) =>
            {
                new GuardService(m).Set(true, "{\"db\":\"PI/DESI/X\",\"state\":\"write\"}");
                new GuardService(m).Set(true, "{\"db\":\"PI/CATA\",\"state\":\"write\"}");
                Check.Equal(DbState.Write, GuardState.Current.Get("PI/DESI/X"), "A still Write after a second service");
                Check.Equal(DbState.Write, GuardState.Current.Get("PI/CATA"), "B Write");
                new GuardService(m).Mode(true, "{\"writable\":true}");
                new GuardService(m).Acknowledge(true);
                Check.Equal(DbState.Write, GuardState.Current.Get("PI/DESI/X"), "A survives Mode and Acknowledge");

                var r1 = new AVEVA_Nexus.Http.Router(m);
                var r2 = new AVEVA_Nexus.Http.Router(m);
                r1.Route(new AVEVA_Nexus.Http.RouteContext { Method = "POST", Path = "/api/Guard/Set", PanelSession = true, Body = "{\"db\":\"PI/RO\",\"state\":\"valueonly\"}" });
                r2.Route(new AVEVA_Nexus.Http.RouteContext { Method = "POST", Path = "/api/Guard/Mode", PanelSession = true, Body = "{\"writable\":true}" });
                Check.Equal(DbState.ValueOnly, GuardState.Current.Get("PI/RO"), "router grant survives a second router");
                Check.Equal(DbState.Write, GuardState.Current.Get("PI/DESI/X"), "A survives routers");
            }));

            Program.Run("Guard_fails_closed_when_the_database_list_fails_after_an_MDB_change", () => Setup((m, s) =>
            {
                var failing = new FakeProvider().AddDb("PI/DESI/X", "DESI");
                var svc = new GuardService(failing);
                svc.Set(true, "{\"db\":\"PI/DESI/X\",\"state\":\"write\"}");
                Check.Equal(DbState.Write, GuardState.Current.Get("PI/DESI/X"), "precondition");
                failing.ListDatabasesThrows = true;
                failing.ChangeMdb();
                Check.Equal(0, GuardState.Current.Snapshot().Count, "nothing known after the failed reset");
                Check.Equal(DbState.Blocked, GuardState.Current.Get("PI/DESI/X"), "no Write survives");
            }));

            Program.Run("GuardStartup_registers_the_mdb_listener_once", () => Setup((m, s) =>
            {
                var counting = new FakeProvider().AddDb("PI/DESI/X", "DESI");
                new GuardService(counting).EnsureStarted();
                new GuardService(counting).EnsureStarted();
                new GuardController(counting).EnsureStarted();
                Check.Equal(1, counting.MdbListenerRegistrations, "listener registered once");
            }));

            Program.Run("GuardStartup_Clear_drops_the_grants_and_the_next_start_rereads_the_databases", () => Setup((m, s) =>
            {
                GuardStartup.EnsureStarted(m);
                s.Set(true, "{\"db\":\"PI/DESI/X\",\"state\":\"write\"}");
                Check.Equal(DbState.Write, GuardState.Current.Get("PI/DESI/X"), "precondition");
                GuardStartup.Clear();
                Check.Equal(0, GuardState.Current.Snapshot().Count, "nothing known after Clear");
                Check.Equal(DbState.Blocked, GuardState.Current.Get("PI/DESI/X"), "grant gone");
                GuardStartup.EnsureStarted(m);
                Check.Equal(DbState.Blocked, GuardState.Current.Get("PI/DESI/X"), "re-read: Blocked again");
                Check.True(GuardState.Current.Snapshot().Count > 0, "databases re-read at the next start");
            }));

            Program.Run("GuardStartup_StopSession_runs_every_cleanup_even_when_the_stop_throws", () => Setup((m, s) =>
            {
                GuardStartup.EnsureStarted(m);
                s.Set(true, "{\"db\":\"PI/DESI/X\",\"state\":\"write\"}");
                bool revoked = false;
                var ex = Check.Throws<InvalidOperationException>(() => GuardStartup.StopSession(
                    () => { throw new InvalidOperationException("stop failed"); },
                    () => { revoked = true; },
                    () => { throw new Exception("cleanup step failed"); },
                    GuardStartup.Clear), "stop exception propagates");
                Check.True(revoked, "first cleanup ran");
                Check.Equal(DbState.Blocked, GuardState.Current.Get("PI/DESI/X"), "grants cleared despite both failures");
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
