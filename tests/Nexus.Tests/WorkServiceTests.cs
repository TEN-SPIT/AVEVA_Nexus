using System;
using System.Linq;
using AVEVA_Nexus.Config;
using AVEVA_Nexus.Exceptions;
using AVEVA_Nexus.Guard;
using AVEVA_Nexus.Http;
using AVEVA_Nexus.Models;
using AVEVA_Nexus.Services;

namespace Nexus.Tests
{
    public static class WorkServiceTests
    {
        static void Setup(DbState state, Action<FakeProvider, WorkService> body)
        {
            string old = Environment.GetEnvironmentVariable(ReadOnlyMode.VariableName);
            string log = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nexus-work-" + Guid.NewGuid().ToString("N") + ".jsonl");
            try
            {
                Environment.SetEnvironmentVariable(ReadOnlyMode.VariableName, "0");
                AuditLog.ResetForTests(log);
                GuardState.Current = new GuardState();
                GuardState.Current.Reset(new[] { new DbInfo { Name = "PIPING/DESI", Type = "DESI" } });
                if (state != DbState.Blocked) GuardState.Current.Set("PIPING/DESI", state);
                var m = new FakeProvider();
                body(m, new WorkService(m));
            }
            finally
            {
                Environment.SetEnvironmentVariable(ReadOnlyMode.VariableName, old);
                GuardState.Current = new GuardState();
                AuditLog.ResetForTests(null);
                try { System.IO.File.Delete(log); } catch { }
            }
        }

        static void Refused(WorkService s, FakeProvider m, string body, int status, string name)
        {
            var ex = Check.Throws<NexusException>(() => s.Save(body), name);
            Check.Equal(status, ex.StatusCode, name + " status");
            Check.Equal(0, m.Saved.Count, name + " no save");
            Check.Equal("refused", AuditLog.Recent().First().Status, name + " audited");
        }

        public static void RunAll()
        {
            Program.Run("Work_Save_check_save_and_ClearWrites_happen_inside_one_gate_entry", () => Setup(DbState.Write, (m, s) =>
            {
                bool busy = false;
                m.OnSave = () => busy = AVEVA_Nexus.Integration.AvevaGate.State().Busy;
                RunWatch.Current.NoteWrite();
                s.Save("{\"db\":\"PIPING/DESI\"}");
                Check.True(busy, "the gate is held while saving");
                Check.True(!RunWatch.Current.ClaimsMayRemain, "writes cleared");
            }));

            Program.Run("Work_Save_writes_a_Write_db_and_audits_ok", () => Setup(DbState.Write, (m, s) =>
            {
                object res = s.Save("{\"db\":\"PIPING/DESI\"}");
                Check.Equal("PIPING/DESI", m.Saved.Single(), "saved");
                string json = Newtonsoft.Json.JsonConvert.SerializeObject(res);
                Check.True(json.Contains("\"saved\":\"PIPING/DESI\"") && json.Contains("\"claimsReleased\":true"), json);
                AuditEntry e = AuditLog.Recent().First();
                Check.Equal("ok", e.Status, "status");
                Check.Equal("save_work", e.Tool, "tool");
                Check.Equal("PIPING/DESI", e.Detail, "detail");
                Check.Equal("TST", e.Project, "project");
            }));

            Program.Run("Work_Save_ValueOnly_and_Blocked_are_403_and_not_saved", () =>
            {
                Setup(DbState.ValueOnly, (m, s) => Refused(s, m, "{\"db\":\"PIPING/DESI\"}", 403, "valueonly"));
                Setup(DbState.Blocked, (m, s) => Refused(s, m, "{\"db\":\"PIPING/DESI\"}", 403, "blocked"));
                Setup(DbState.Write, (m, s) => Refused(s, m, "{\"db\":\"NOPE/DESI\"}", 403, "unknown"));
            });

            Program.Run("Work_Save_read_only_mode_is_403", () => Setup(DbState.Write, (m, s) =>
            {
                Environment.SetEnvironmentVariable(ReadOnlyMode.VariableName, null);
                Refused(s, m, "{\"db\":\"PIPING/DESI\"}", 403, "readonly");
            }));

            Program.Run("Work_Save_bad_name_is_400", () => Setup(DbState.Write, (m, s) =>
            {
                Refused(s, m, "{\"db\":\"a b\"}", 400, "bad name");
                Refused(s, m, "{}", 400, "missing");
            }));

            Program.Run("Work_Save_provider_failure_is_audited_as_error_and_rethrown", () => Setup(DbState.Write, (m, s) =>
            {
                var failing = new WorkService(SaveFailsProxy.Wrap(m));
                var ex = Check.Throws<NexusException>(() => failing.Save("{\"db\":\"PIPING/DESI\"}"), "rethrown");
                Check.Equal(400, ex.StatusCode, "status");
                Check.Equal("error", AuditLog.Recent().First().Status, "audited");
            }));

            Program.Run("Work_Save_through_Router_POST_only", () => Setup(DbState.Write, (m, s) =>
            {
                var router = new Router(m);
                object ok = router.Route(new RouteContext { Method = "POST", Path = "/api/Work/Save", Body = "{\"db\":\"PIPING/DESI\"}" });
                Check.True(ok is ApiResponse && ((ApiResponse)ok).Success, "ok");
                Check.Equal(1, m.Saved.Count, "saved");
                var ex = Check.Throws<NexusException>(() => router.Route(new RouteContext { Method = "GET", Path = "/api/Work/Save" }), "get");
                Check.Equal(405, ex.StatusCode, "405");
            }));
        }

        // Forwards everything to the FakeProvider except SaveWork, which fails like AvevaProvider does.
        sealed class SaveFailsProxy : System.Runtime.Remoting.Proxies.RealProxy
        {
            readonly object _inner;
            SaveFailsProxy(object inner) : base(typeof(AVEVA_Nexus.Integration.IAvevaProvider)) { _inner = inner; }
            public static AVEVA_Nexus.Integration.IAvevaProvider Wrap(FakeProvider inner)
            {
                return (AVEVA_Nexus.Integration.IAvevaProvider)new SaveFailsProxy(inner).GetTransparentProxy();
            }
            public override System.Runtime.Remoting.Messaging.IMessage Invoke(System.Runtime.Remoting.Messaging.IMessage msg)
            {
                var call = (System.Runtime.Remoting.Messaging.IMethodCallMessage)msg;
                if (call.MethodName == "SaveWork")
                    return new System.Runtime.Remoting.Messaging.ReturnMessage(new NexusException("save failed", 400), call);
                try
                {
                    object r = call.MethodBase.Invoke(_inner, call.Args);
                    return new System.Runtime.Remoting.Messaging.ReturnMessage(r, null, 0, call.LogicalCallContext, call);
                }
                catch (System.Reflection.TargetInvocationException ex)
                {
                    return new System.Runtime.Remoting.Messaging.ReturnMessage(ex.InnerException, call);
                }
            }
        }
    }
}
