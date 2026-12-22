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
                MonitorService.ResetForTests();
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
                MonitorService.ResetForTests();
                try { System.IO.File.Delete(log); } catch { }
            }
        }

        // OnList hook: counts calls, signals when a build started, blocks while Block is true until Release is set.
        sealed class Gate
        {
            public bool Block;
            public int Calls;
            public readonly ManualResetEventSlim Started = new ManualResetEventSlim(false);
            public readonly ManualResetEventSlim Release = new ManualResetEventSlim(false);
            public void Hook()
            {
                Interlocked.Increment(ref Calls);
                Started.Set();
                if (Block) Release.Wait(10000);
            }
        }

        static JObject Json(object o) { return JObject.Parse(JsonConvert.SerializeObject(o)); }

        static JObject RouterGet(Router router)
        {
            var response = (ApiResponse)router.Route(new RouteContext
            {
                Method = "GET", Path = "/api/Monitor/State", PanelSession = true,
                Query = new System.Collections.Specialized.NameValueCollection()
            });
            return Json(response.Data);
        }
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
                Check.Equal("valueonly", (string)dbs[2]["state"], "ro value-only");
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

            Program.Run("Monitor: a blocking provider returns the previous snapshot, stale, without waiting for it", () => Setup(m =>
            {
                var release = new ManualResetEventSlim(false);
                try
                {
                    m.OnList = () => release.Wait(10000);
                    var svc2 = new MonitorService(m, 100);
                    // no good snapshot in svc2 yet: empty stale, returned after the timeout
                    var sw = Stopwatch.StartNew();
                    var empty = Json(svc2.State());
                    sw.Stop();
                    Check.True(sw.ElapsedMilliseconds < 1500, "returned near the timeout (" + sw.ElapsedMilliseconds + " ms)");
                    Check.Equal(true, (bool)empty["stale"], "stale");
                    Check.Equal(0, ((JArray)empty["databases"]).Count, "empty snapshot");
                }
                finally { release.Set(); }
            }));

            Program.Run("Monitor: blocked build after a good snapshot returns that snapshot, stale", () => Setup(m =>
            {
                var gate = new Gate();
                try
                {
                    m.OnList = gate.Hook;
                    var svc = new MonitorService(m, 5000);
                    Check.Equal(false, (bool)Json(svc.State())["stale"], "first fresh");
                    gate.Block = true;
                    svc.TimeoutMs = 100;
                    var second = Json(svc.State());
                    Check.Equal(true, (bool)second["stale"], "stale");
                    Check.Equal(3, ((JArray)second["databases"]).Count, "previous snapshot content");
                }
                finally { gate.Release.Set(); }
            }));
            Program.Run("Monitor: a provider that throws after a good snapshot returns it, stale", () => Setup(m =>
            {
                var svc = new MonitorService(m, 5000);
                Check.Equal(false, (bool)Json(svc.State())["stale"], "first fresh");
                m.OnList = () => { throw new InvalidOperationException("boom"); };
                var s = Json(svc.State());
                Check.Equal(true, (bool)s["stale"], "stale");
                Check.Equal(3, ((JArray)s["databases"]).Count, "last good databases");
                Check.Equal("TST", (string)s["session"]["project"], "last good session");
            }));

            Program.Run("Monitor: stale reply carries fresh mode, guard state, violations and activity", () => Setup(m =>
            {
                var gate = new Gate();
                try
                {
                    m.OnList = gate.Hook;
                    var svc = new MonitorService(m, 5000);
                    var good = Json(svc.State());
                    Check.Equal(false, (bool)good["stale"], "first fresh");
                    Check.Equal("edit", (string)good["mode"], "initial mode");
                    Check.Equal("blocked", (string)good["databases"][0]["state"], "initial state");
                    Check.Equal(0, ((JArray)good["violations"]).Count, "no violations yet");

                    // things change in memory, then E3D gets slow
                    Environment.SetEnvironmentVariable(ReadOnlyMode.VariableName, "1");
                    GuardState.Current.Set("PIPING/DESI", DbState.Write);
                    AuditLog.Append(new AuditEntry { Utc = DateTime.UtcNow, Tool = "after", Status = "ok" });
                    using (RunWatch.Current.Begin(GuardState.Current.Clone()))
                    {
                        RunWatch.Current.OnTouch("OTHER/DB", "write");
                    }
                    gate.Block = true;
                    svc.TimeoutMs = 100;
                    var stale = Json(svc.State());
                    Check.Equal(true, (bool)stale["stale"], "stale");
                    Check.Equal("read-only", (string)stale["mode"], "fresh mode");
                    Check.Equal("write", (string)stale["databases"][0]["state"], "fresh guard state");
                    Check.True(((JArray)stale["violations"]).Count >= 1, "fresh violation");
                    Check.Equal("after", (string)stale["activity"][0]["Tool"], "fresh activity");
                    Check.Equal(3, ((JArray)stale["databases"]).Count, "database list is the stale one");
                }
                finally { gate.Release.Set(); }
            }));

            Program.Run("Monitor: overlapping calls do not start a second build", () => Setup(m =>
            {
                var gate = new Gate { Block = true };
                try
                {
                    m.OnList = gate.Hook;
                    var svc = new MonitorService(m, 100);
                    var a = Json(svc.State());
                    Check.True(gate.Started.Wait(5000), "build started");
                    var b = Json(svc.State());
                    Check.Equal(true, (bool)a["stale"], "first stale");
                    Check.Equal(true, (bool)b["stale"], "second stale");
                    Check.Equal(1, gate.Calls, "only one build started");
                }
                finally { gate.Release.Set(); }
            }));

            Program.Run("Monitor: cache survives across Router instances (the Router is built per request)", () => Setup(m =>
            {
                var gate = new Gate();
                try
                {
                    m.OnList = gate.Hook;
                    MonitorService.SharedTimeoutMs = 5000;
                    var first = RouterGet(new Router(m));
                    Check.Equal(false, (bool)first["stale"], "first request fresh");
                    MonitorService.SharedTimeoutMs = 100;
                    gate.Block = true;
                    var second = RouterGet(new Router(m));
                    Check.Equal(true, (bool)second["stale"], "second request stale");
                    Check.Equal(3, ((JArray)second["databases"]).Count, "first request's data, not an empty snapshot");
                }
                finally { gate.Release.Set(); }
            }));

            Program.Run("Monitor: overlapping calls across Router instances start one build", () => Setup(m =>
            {
                var gate = new Gate { Block = true };
                try
                {
                    m.OnList = gate.Hook;
                    MonitorService.SharedTimeoutMs = 100;
                    var a = RouterGet(new Router(m));
                    Check.True(gate.Started.Wait(5000), "build started");
                    var b = RouterGet(new Router(m));
                    Check.Equal(true, (bool)a["stale"], "first stale");
                    Check.Equal(true, (bool)b["stale"], "second stale");
                    Check.Equal(1, gate.Calls, "only one build across instances");
                }
                finally { gate.Release.Set(); }
            }));
            Program.Run("Monitor: JSON key sets match the panel contract", () => Setup(m =>
            {
                var s = Json(new MonitorService(m, 5000).State());
                Func<JToken, string> keys = t => string.Join(",", ((JObject)t).Properties().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal));
                Check.Equal("activity,claims,databases,mode,serverTimeUtc,session,sessions,stale,violations", keys(s), "top-level keys");
                Check.Equal("e3dVersion,mdb,module,port,project,user", keys(s["session"]), "session keys");
                Check.Equal("access,changed,hasChanged,isReadOnly,name,state,type", keys(s["databases"][0]), "database keys");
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