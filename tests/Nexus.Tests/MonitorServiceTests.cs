using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using AVEVA_Nexus.Config;
using AVEVA_Nexus.Exceptions;
using AVEVA_Nexus.Guard;
using AVEVA_Nexus.Http;
using AVEVA_Nexus.Models;
using AVEVA_Nexus.Services;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Nexus.Tests
{
    public static class MonitorServiceTests
    {
        static void Setup(Action<FakeProvider> body)
        {
            string old = Environment.GetEnvironmentVariable(ReadOnlyMode.VariableName);
            string log = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nexus-mon-" + Guid.NewGuid().ToString("N") + ".jsonl");
            try
            {
                Environment.SetEnvironmentVariable(ReadOnlyMode.VariableName, "0");
                AuditLog.ResetForTests(log);
                RunWatch.Current.ResetForTests();
                var m = new FakeProvider();
                m.AddDb("PIPING/DESI", "DESI").AddDb("CATA/CAT", "CATA").AddDb("SYS/RO", "DESI", "READ");
                GuardState.Current = new GuardState();
                GuardState.Current.Reset(m.ListDatabases());
                body(m);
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

        static JObject Json(object o) { return JObject.Parse(JsonConvert.SerializeObject(o)); }

        public static void RunAll()
        {
            Program.Run("Monitor: lists databases with their guard state, session, mode, claims", () => Setup(m =>
            {
                GuardState.Current.Set("PIPING/DESI", DbState.Write);
                m.Claimed.Add("=1/2");
                m.Changed["PIPING/DESI"] = new[] { "=1/2" };
                var s = Json(new MonitorService(m).State());
                Check.Equal(false, (bool)s["stale"], "not stale");
                Check.Equal("edit", (string)s["mode"], "mode edit");
                Check.Equal("TST", (string)s["session"]["project"], "project");
                Check.Equal("/TST-MDB", (string)s["session"]["mdb"], "mdb");
                Check.Equal("3.1.0", (string)s["session"]["e3dVersion"], "version");
                Check.Equal(5000, (int)s["session"]["port"], "port from SimpleHttpServer.Prefix");
                var dbs = (JArray)s["databases"];
                Check.Equal(3, dbs.Count, "3 dbs");
                Check.Equal("write", (string)dbs[0]["state"], "write state");
                Check.Equal("valueonly", (string)dbs[1]["state"], "cata valueonly");
                Check.Equal("blocked", (string)dbs[2]["state"], "ro blocked");
                Check.Equal(true, (bool)dbs[2]["isReadOnly"], "isReadOnly");
                Check.Equal("=1/2", (string)dbs[0]["changed"][0], "changed list");
                Check.True(dbs[1]["changed"].Type == JTokenType.Null, "changed null when provider cannot say");
                Check.Equal("=1/2", (string)s["claims"][0], "claims");
                Check.Equal(1, ((JArray)s["sessions"]).Count, "one session");
                Check.Equal("SYSTEM (Design) TST//TST-MDB", (string)s["sessions"][0], "this session first");
                Check.True(((string)s["serverTimeUtc"]).Length > 0, "serverTimeUtc");
            }));

            Program.Run("Monitor: read-only mode reported", () => Setup(m =>
            {
                Environment.SetEnvironmentVariable(ReadOnlyMode.VariableName, "1");
                Check.Equal("read-only", (string)Json(new MonitorService(m).State())["mode"], "mode");
            }));

            Program.Run("Monitor: activity comes from AuditLog.Recent, violations from RunWatch", () => Setup(m =>
            {
                AuditLog.Append(new AuditEntry { Utc = DateTime.UtcNow, Tool = "save_work", Status = "ok", Detail = "x" });
                using (RunWatch.Current.Begin(GuardState.Current.Clone()))
                {
                    RunWatch.Current.OnTouch("PIPING/DESI", "write");
                }
                var s = Json(new MonitorService(m).State());
                Check.Equal(1, ((JArray)s["activity"]).Count, "one activity entry");
                Check.Equal("save_work", (string)s["activity"][0]["Tool"], "activity PascalCase entry");
                Check.True(((JArray)s["violations"]).Count >= 1, "violation listed");
                Check.Equal("PIPING/DESI", (string)s["violations"][0]["Db"], "violation db");
            }));

            Program.Run("Monitor: first call with a throwing provider gives an empty stale snapshot", () => Setup(m =>
            {
                m.OnList = () => { throw new InvalidOperationException("boom"); };
                var s = Json(new MonitorService(m).State());
                Check.Equal(true, (bool)s["stale"], "stale");
                Check.Equal(0, ((JArray)s["databases"]).Count, "no databases");
                Check.Equal(0, ((JArray)s["claims"]).Count, "no claims");
                Check.Equal(0, ((JArray)s["sessions"]).Count, "no sessions");
            }));

            Program.Run("Monitor: a blocking provider returns the previous snapshot, stale, within the timeout", () => Setup(m =>
            {
                var svc = new MonitorService(m, 50);
                var first = Json(svc.State());
                Check.Equal(false, (bool)first["stale"], "first fresh");
                m.OnList = () => Thread.Sleep(800);
                var sw = Stopwatch.StartNew();
                var second = Json(svc.State());
                sw.Stop();
                Check.True(sw.ElapsedMilliseconds < 600, "did not block past the timeout (" + sw.ElapsedMilliseconds + " ms)");
                Check.Equal(true, (bool)second["stale"], "stale");
                Check.Equal(3, ((JArray)second["databases"]).Count, "previous snapshot content");
            }));

            Program.Run("Monitor: overlapping calls do not start a second build", () => Setup(m =>
            {
                int calls = 0;
                m.OnList = () => { Interlocked.Increment(ref calls); Thread.Sleep(500); };
                var svc = new MonitorService(m, 30);
                var a = Json(svc.State());
                var b = Json(svc.State());
                Check.Equal(true, (bool)a["stale"], "first stale");
                Check.Equal(true, (bool)b["stale"], "second stale");
                Check.Equal(1, calls, "only one build started");
                Thread.Sleep(700);
                m.OnList = null;
                Check.Equal(false, (bool)Json(svc.State())["stale"], "a new build runs once the old one finished");
            }));

            Program.Run("Monitor: Router needs the panel session, GET only", () => Setup(m =>
            {
                var router = new Router(m);
                Func<string, bool, int> call = (method, panel) =>
                {
                    try
                    {
                        object r = router.Route(new RouteContext
                        {
                            Method = method, Path = "/api/Monitor/State", PanelSession = panel,
                            Query = new System.Collections.Specialized.NameValueCollection()
                        });
                        Check.True(r is ApiResponse && ((ApiResponse)r).Success, "ApiResponse envelope");
                        return 200;
                    }
                    catch (NexusException ex) { return ex.StatusCode; }
                };
                Check.Equal(401, call("GET", false), "no panel session");
                Check.Equal(401, call("POST", false), "post without session");
                Check.Equal(200, call("GET", true), "panel session");
                Check.Equal(405, call("POST", true), "POST not allowed");
            }));
        }
    }
}
