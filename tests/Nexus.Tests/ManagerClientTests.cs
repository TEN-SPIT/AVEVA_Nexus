using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AVEVA_Nexus.Config;
using AVEVA_Nexus.Http;
using AVEVA_Nexus.Integration;
using AVEVA_Nexus.Models;
using Newtonsoft.Json.Linq;
using Nexus.Contracts;

namespace Nexus.Tests
{
    // The Nexus Manager client (docs/manager/protocol.md) against a real named pipe with a random name, plus the
    // pure parts: register content, free-port selection, autostart decision.
    public static class ManagerClientTests
    {
        const int Wait = 5000;

        // The Manager's end of one connection: reads the add-in's JSON lines.
        sealed class FakeManager : IDisposable
        {
            readonly NamedPipeServerStream _pipe;
            StreamReader _reader;
            Task<string> _pending;

            public FakeManager(string name)
            {
                _pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);
            }

            public bool WaitForClient()
            {
                if (!_pipe.WaitForConnectionAsync().Wait(Wait)) return false;
                _reader = new StreamReader(_pipe, new UTF8Encoding(false));
                return true;
            }

            // Next message, or null on timeout / end of stream.
            public JObject Next(int timeoutMs = Wait)
            {
                if (_pending == null) _pending = _reader.ReadLineAsync();
                try
                {
                    if (!_pending.Wait(timeoutMs)) return null;
                }
                catch (AggregateException) { _pending = null; return null; }
                string line = _pending.Result;
                _pending = null;
                return line == null ? null : JObject.Parse(line);
            }

            // Next message of that type, skipping the others (heartbeats).
            public JObject NextOf(string type, int timeoutMs = Wait)
            {
                DateTime end = DateTime.UtcNow.AddMilliseconds(timeoutMs);
                while (DateTime.UtcNow < end)
                {
                    JObject m = Next((int)Math.Max(1, (end - DateTime.UtcNow).TotalMilliseconds));
                    if (m == null) return null;
                    if ((string)m["type"] == type) return m;
                }
                return null;
            }

            public void Send(string line)
            {
                byte[] bytes = new UTF8Encoding(false).GetBytes(line + "\n");
                _pipe.Write(bytes, 0, bytes.Length);
                _pipe.Flush();
            }

            public void Dispose()
            {
                try { _pipe.Dispose(); } catch { }
            }
        }

        sealed class LoopContext : SynchronizationContext { }

        static string NewPipeName()
        {
            return "nexus-test-" + Guid.NewGuid().ToString("N").Substring(0, 12);
        }

        sealed class Session
        {
            public volatile string Module = "Design";
            public volatile string Mdb = "/TST-MDB";
            public volatile bool Writable;
            public volatile bool Enabled = true;
        }

        static ManagerClient NewClient(string pipe, Session session, Func<Stream> connect = null,
            Func<RegisterMessage> register = null, Action<bool> setEnabled = null, Func<ManagerClient.SessionState> readState = null,
            Action<bool> setWritable = null, bool quickListener = false)
        {
            return new ManagerClient("sid-1", new ManagerClient.Options
            {
                Connect = connect ?? ManagerClient.DefaultConnector(pipe, 500),
                BuildRegister = register ?? (() => new RegisterMessage
                {
                    SessionId = "sid-1", Pid = 42, Port = 5555, BaseUrl = "http://localhost:5555/",
                    Module = session.Module, Mdb = session.Mdb, Writable = session.Writable,
                }),
                ReadState = readState ?? (() => new ManagerClient.SessionState
                {
                    Module = session.Module, Mdb = session.Mdb, Writable = session.Writable, Enabled = session.Enabled,
                    Port = session.Enabled ? 5555 : 0, BaseUrl = session.Enabled ? "http://localhost:5555/" : null,
                }),
                ReadListener = !quickListener ? (Func<ManagerClient.SessionState>)null : () => new ManagerClient.SessionState
                {
                    Writable = session.Writable, Enabled = session.Enabled,
                    Port = session.Enabled ? 5555 : 0, BaseUrl = session.Enabled ? "http://localhost:5555/" : null,
                },
                SetEnabled = setEnabled,
                SetWritable = setWritable,
                HeartbeatMs = 100,
                ReconnectMs = 100,
            });
        }

        static bool WaitUntil(Func<bool> condition, int timeoutMs = Wait)
        {
            DateTime end = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < end)
            {
                if (condition()) return true;
                Thread.Sleep(10);
            }
            return condition();
        }

        static Func<string, string> Env(params string[] pairs)
        {
            var map = new Dictionary<string, string>();
            for (int i = 0; i + 1 < pairs.Length; i += 2) map[pairs[i]] = pairs[i + 1];
            return name => { string v; return map.TryGetValue(name, out v) ? v : null; };
        }

        public static void RunAll()
        {
            // ---- wire format -----------------------------------------------------------------------------------

            Program.Run("ManagerClient_messages_are_camelCase_lines_with_explicit_nulls", () =>
            {
                string json = ManagerClient.Serialize(new RegisterMessage { SessionId = "s", Pid = 7, Graphical = true });
                Check.True(!json.Contains("\n"), "one line");
                JObject m = JObject.Parse(json);
                Check.Equal("register", (string)m["type"], "type");
                Check.Equal("s", (string)m["sessionId"], "sessionId");
                Check.Equal(7, (int)m["pid"], "pid");
                Check.Equal(true, (bool)m["graphical"], "graphical");
                Check.True(m["launchId"] != null && m["launchId"].Type == JTokenType.Null, "launchId null, present");
                foreach (string field in new[] { "port", "baseUrl", "token", "project", "mdb", "module", "user",
                                                 "e3dVersion", "writable", "addinVersion" })
                    Check.True(m[field] != null, "has " + field);
                JObject hb = JObject.Parse(ManagerClient.Serialize(new HeartbeatMessage { SessionId = "s" }));
                Check.Equal("heartbeat", (string)hb["type"], "heartbeat type");
                Check.Equal(2, hb.Count, "heartbeat fields");
                JObject up = JObject.Parse(ManagerClient.Serialize(new UpdateMessage { SessionId = "s", Module = "Draw" }));
                Check.Equal("update", (string)up["type"], "update type");
                Check.Equal("Draw", (string)up["module"], "update module");
                Check.Equal("bye", (string)JObject.Parse(ManagerClient.Serialize(new ByeMessage()))["type"], "bye type");
            });

            Program.Run("ManagerClient_pipe_name_defaults_to_nexus_manager", () =>
            {
                Check.Equal("nexus-manager", ManagerClient.PipeNameFrom(Env()), "default");
                Check.Equal("nexus-manager", ManagerClient.PipeNameFrom(Env("NEXUS_MANAGER_PIPE", "  ")), "blank");
                Check.Equal("mine", ManagerClient.PipeNameFrom(Env("NEXUS_MANAGER_PIPE", "mine")), "override");
            });

            // ---- register content ------------------------------------------------------------------------------

            Program.Run("ManagerClient_BuildRegister_reports_the_session_and_the_environment", () =>
            {
                var fake = new FakeProvider();
                var info = new AVEVA_Nexus.Services.SessionService(fake);
                RegisterMessage r = ManagerClient.BuildRegister("sid", () => { var i = info.Info(); i.ReadOnly = false; return i; },
                    Env("NEXUS_LAUNCH_ID", "L-1", "NEXUS_TOKEN", "tok"), 1234, "http://localhost:51234/", true,
                    () => false, "1.2.3+abc");
                Check.Equal("sid", r.SessionId, "sessionId");
                Check.Equal("L-1", r.LaunchId, "launchId");
                Check.Equal(1234, r.Pid, "pid");
                Check.Equal(51234, r.Port, "port");
                Check.Equal("http://localhost:51234/", r.BaseUrl, "baseUrl");
                Check.Equal("tok", r.Token, "token");
                Check.Equal("TST", r.Project, "project");
                Check.Equal("/TST-MDB", r.Mdb, "mdb");
                Check.Equal("Design", r.Module, "module");
                Check.Equal("SYSTEM", r.User, "user");
                Check.Equal("3.1.0", r.E3dVersion, "e3dVersion");
                Check.Equal(true, r.Graphical, "graphical");
                Check.Equal(true, r.Writable, "writable from the session info");
                Check.Equal("1.2.3+abc", r.AddinVersion, "addinVersion");
            });

            Program.Run("ManagerClient_BuildRegister_still_registers_when_E3D_cannot_be_read", () =>
            {
                RegisterMessage r = ManagerClient.BuildRegister("sid",
                    () => { throw new InvalidOperationException("gate busy"); },
                    Env("NEXUS_TOKEN", ""), 99, "http://+:5001/", false, () => true, null);
                Check.Equal("sid", r.SessionId, "sessionId");
                Check.Equal(null, r.Project, "project null");
                Check.Equal(null, r.Mdb, "mdb null");
                Check.Equal(null, r.Module, "module null");
                Check.Equal(null, r.User, "user null");
                Check.Equal(null, r.E3dVersion, "e3dVersion null");
                Check.Equal(null, r.LaunchId, "launchId null");
                Check.Equal(null, r.Token, "empty token is null");
                Check.Equal(5001, r.Port, "port of a + prefix");
                Check.Equal("http://localhost:5001/", r.BaseUrl, "callable base url");
                Check.Equal(true, r.Writable, "writable from ReadOnlyMode when the info failed");
            });

            // ---- the client against a real pipe -----------------------------------------------------------------

            Program.Run("ManagerClient_registers_then_sends_heartbeats", () =>
            {
                string name = NewPipeName();
                var session = new Session();
                using (var manager = new FakeManager(name))
                {
                    ManagerClient client = NewClient(name, session);
                    client.Start();
                    try
                    {
                        Check.True(manager.WaitForClient(), "connected");
                        JObject reg = manager.Next();
                        Check.True(reg != null, "register received");
                        if (reg == null) return;
                        Check.Equal("register", (string)reg["type"], "first message is register");
                        Check.Equal("sid-1", (string)reg["sessionId"], "sessionId");
                        Check.Equal(5555, (int)reg["port"], "port");
                        Check.Equal("Design", (string)reg["module"], "module");
                        manager.Send("{\"type\":\"ack\",\"sessionId\":\"sid-1\"}");
                        JObject hb = manager.Next();
                        Check.True(hb != null && (string)hb["type"] == "heartbeat", "heartbeat follows");
                        Check.True(hb != null && (string)hb["sessionId"] == "sid-1", "heartbeat sessionId");
                        Check.True(manager.NextOf("heartbeat") != null, "heartbeats keep coming after an ack");
                        Check.True(client.IsRegistered, "registered");
                    }
                    finally { client.Stop(); }
                }
            });

            Program.Run("ManagerClient_sends_update_when_module_mdb_or_mode_change", () =>
            {
                string name = NewPipeName();
                var session = new Session();
                using (var manager = new FakeManager(name))
                {
                    ManagerClient client = NewClient(name, session);
                    client.Start();
                    try
                    {
                        Check.True(manager.WaitForClient(), "connected");
                        Check.True(manager.NextOf("register") != null, "register");
                        Check.True(manager.NextOf("heartbeat") != null, "heartbeat");
                        session.Module = "Draw";
                        JObject up = manager.NextOf("update");
                        Check.True(up != null, "update after a module change");
                        if (up != null)
                        {
                            Check.Equal("sid-1", (string)up["sessionId"], "sessionId");
                            Check.Equal("Draw", (string)up["module"], "module");
                            Check.Equal("/TST-MDB", (string)up["mdb"], "mdb");
                            Check.Equal(false, (bool)up["writable"], "writable");
                        }
                        session.Writable = true;
                        client.RequestRefresh();
                        up = manager.NextOf("update");
                        Check.True(up != null && (bool)up["writable"], "update after a mode change");
                        // Nothing changed: no further update, only heartbeats.
                        Check.True(manager.NextOf("update", 500) == null, "no update without a change");
                    }
                    finally { client.Stop(); }
                }
            });

            Program.Run("ManagerClient_Stop_and_IsRegistered_do_not_wait_for_a_Manager_that_stopped_reading", () =>
            {
                // A pipe write blocks until the other end reads it. Stop and IsRegistered used to take the write lock,
                // so with a heartbeat stuck in the pipe they waited for ever (a CI run hung 12 min in the test below).
                string name = NewPipeName();
                var session = new Session();
                using (var manager = new FakeManager(name))
                {
                    ManagerClient client = NewClient(name, session);
                    client.Start();
                    Check.True(manager.WaitForClient(), "connected");
                    Check.True(manager.NextOf("register") != null, "register");
                    Thread.Sleep(400);   // heartbeats every 100 ms and nobody reads them now: one is stuck in the pipe
                    bool registered = false;
                    Check.True(Task.Run(() => registered = client.IsRegistered).Wait(2000), "IsRegistered answers");
                    Check.True(registered, "still registered");
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    Check.True(Task.Run(() => client.Stop(200)).Wait(3000), "Stop returns");
                    Check.True(watch.ElapsedMilliseconds < 3000, "Stop took " + watch.ElapsedMilliseconds + " ms");
                }
            });

            Program.Run("ManagerClient_switches_the_listener_when_the_manager_asks_and_reports_it", () =>
            {
                string name = NewPipeName();
                var session = new Session();
                using (var manager = new FakeManager(name))
                {
                    ManagerClient client = NewClient(name, session, setEnabled: on => session.Enabled = on);
                    client.Start();
                    try
                    {
                        Check.True(manager.WaitForClient(), "connected");
                        Check.True(manager.NextOf("register") != null, "register");
                        manager.Send("{\"type\":\"disable\",\"sessionId\":\"someone-else\"}");
                        Check.True(manager.NextOf("update", 400) == null, "another session's request is ignored");
                        manager.Send(ManagerClient.Serialize(new DisableMessage { SessionId = "sid-1" }));
                        JObject up = manager.NextOf("update");
                        Check.True(up != null && !(bool)up["enabled"] && (int)up["port"] == 0, "reported off, no port");
                        Check.True(up != null && up["error"].Type == JTokenType.Null, "no error");
                        Check.True(client.IsRegistered, "still registered while off");
                        manager.Send(ManagerClient.Serialize(new EnableMessage { SessionId = "sid-1" }));
                        up = manager.NextOf("update");
                        Check.True(up != null && (bool)up["enabled"] && (int)up["port"] == 5555, "reported on, with its port");
                    }
                    finally { client.Stop(); }
                }
            });

            Program.Run("ManagerClient_reports_a_switch_at_once_while_E3D_is_slow_to_answer", () =>
            {
                string name = NewPipeName();
                var session = new Session();
                var e3d = new ManualResetEvent(false);   // E3D does not answer until the end of the test
                using (var manager = new FakeManager(name))
                {
                    ManagerClient client = NewClient(name, session, setEnabled: on => session.Enabled = on,
                        readState: () => { e3d.WaitOne(); return null; }, quickListener: true);
                    client.Start();
                    try
                    {
                        Check.True(manager.WaitForClient(), "connected");
                        Check.True(manager.NextOf("register") != null, "register");
                        Thread.Sleep(300);   // a heartbeat started the slow read
                        manager.Send(ManagerClient.Serialize(new DisableMessage { SessionId = "sid-1" }));
                        JObject up = manager.NextOf("update", 1500);
                        Check.True(up != null && !(bool)up["enabled"], "off reported without waiting for E3D");
                        Check.Equal("Design", up == null ? null : (string)up["module"], "last known module kept");
                        manager.Send(ManagerClient.Serialize(new EnableMessage { SessionId = "sid-1" }));
                        up = manager.NextOf("update", 1500);
                        Check.True(up != null && (bool)up["enabled"], "on again, reported at once");
                    }
                    finally { e3d.Set(); client.Stop(); }
                }
            });

            Program.Run("ManagerClient_sets_edit_or_read_only_when_the_manager_asks_and_reports_it", () =>
            {
                string name = NewPipeName();
                var session = new Session();
                using (var manager = new FakeManager(name))
                {
                    ManagerClient client = NewClient(name, session, setWritable: w => session.Writable = w, quickListener: true);
                    client.Start();
                    try
                    {
                        Check.True(manager.WaitForClient(), "connected");
                        Check.True(manager.NextOf("register") != null, "register");
                        manager.Send(ManagerClient.Serialize(new AccessMessage { SessionId = "sid-1", Writable = true }));
                        JObject up = manager.NextOf("update");
                        Check.True(up != null && (bool)up["writable"], "reported writable");
                        manager.Send(ManagerClient.Serialize(new AccessMessage { SessionId = "sid-1", Writable = false }));
                        up = manager.NextOf("update");
                        Check.True(up != null && !(bool)up["writable"], "reported read-only");
                    }
                    finally { client.Stop(); }
                }
            });

            Program.Run("ManagerClient_reports_why_the_listener_could_not_be_switched", () =>
            {
                string name = NewPipeName();
                using (var manager = new FakeManager(name))
                {
                    ManagerClient client = NewClient(name, new Session(),
                        setEnabled: on => { throw new InvalidOperationException("a run is active"); });
                    client.Start();
                    try
                    {
                        Check.True(manager.WaitForClient(), "connected");
                        Check.True(manager.NextOf("register") != null, "register");
                        manager.Send(ManagerClient.Serialize(new DisableMessage { SessionId = "sid-1" }));
                        JObject up = manager.NextOf("update");
                        Check.True(up != null && (string)up["error"] == "a run is active", "the reason");
                        Check.True(up != null && (bool)up["enabled"], "still on");
                    }
                    finally { client.Stop(); }
                }
            });

            Program.Run("ManagerClient_keeps_the_last_module_when_E3D_cannot_be_read", () =>
            {
                string name = NewPipeName();
                var session = new Session();
                using (var manager = new FakeManager(name))
                {
                    ManagerClient client = NewClient(name, session);
                    client.Start();
                    try
                    {
                        Check.True(manager.WaitForClient(), "connected");
                        Check.True(manager.NextOf("register") != null, "register");
                        session.Module = null;
                        session.Mdb = null;
                        session.Writable = true;
                        JObject up = manager.NextOf("update");
                        Check.True(up != null && (string)up["module"] == "Design" && (string)up["mdb"] == "/TST-MDB", "kept");
                    }
                    finally { client.Stop(); }
                }
            });

            Program.Run("AvevaGate_CaptureUiContextIfAny_never_goes_back_to_direct", () =>
            {
                try
                {
                    AvevaGate.CaptureUiContextIfAny(null);
                    Check.Equal("direct", AvevaGate.Mode, "nothing captured");
                    AvevaGate.CaptureUiContextIfAny(new LoopContext());
                    AvevaGate.CaptureUiContextIfAny(null);
                    Check.Equal("ui-thread", AvevaGate.Mode, "kept");
                }
                finally { AvevaGate.Reset(); }
            });

            Program.Run("ManagerClient_sends_bye_on_stop_and_writes_nothing_after", () =>
            {
                string name = NewPipeName();
                using (var manager = new FakeManager(name))
                {
                    ManagerClient client = NewClient(name, new Session());
                    client.Start();
                    Check.True(manager.WaitForClient(), "connected");
                    Check.True(manager.NextOf("register") != null, "register");
                    client.Stop();
                    JObject bye = manager.NextOf("bye");
                    Check.True(bye != null && (string)bye["sessionId"] == "sid-1", "bye with the session id");
                    Check.True(manager.Next(500) == null, "pipe closed after bye");
                    client.Stop();   // twice: nothing
                }
            });

            Program.Run("ManagerClient_reconnects_with_the_same_session_after_the_manager_went_away", () =>
            {
                string name = NewPipeName();
                ManagerClient client = NewClient(name, new Session());
                try
                {
                    using (var first = new FakeManager(name))
                    {
                        client.Start();
                        Check.True(first.WaitForClient(), "first connection");
                        Check.True(first.NextOf("register") != null, "first register");
                    }
                    // The Manager is gone; a new one comes up later.
                    Thread.Sleep(300);
                    using (var second = new FakeManager(name))
                    {
                        Check.True(second.WaitForClient(), "reconnected");
                        JObject reg = second.NextOf("register");
                        Check.True(reg != null && (string)reg["sessionId"] == "sid-1", "same session registers again");
                        Check.True(second.NextOf("heartbeat") != null, "heartbeats resume");
                        Check.True(client.Registrations >= 2, "registered twice");
                    }
                }
                finally { client.Stop(); }
            });

            Program.Run("ManagerClient_keeps_retrying_and_never_throws_when_the_manager_is_absent", () =>
            {
                int calls = 0;
                ManagerClient client = NewClient(null, new Session(),
                    connect: () => { Interlocked.Increment(ref calls); throw new IOException("no pipe"); });
                client.Start();
                Check.True(WaitUntil(() => Volatile.Read(ref calls) >= 3), "retries");
                Check.True(!client.IsRegistered, "not registered");
                client.Stop();
                int after = Volatile.Read(ref calls);
                Thread.Sleep(300);
                Check.True(Volatile.Read(ref calls) <= after + 1, "no retries after stop");

                // The real connector with no server behind the name.
                ManagerClient real = NewClient(NewPipeName(), new Session());
                real.Start();
                Check.True(WaitUntil(() => real.ConnectAttempts >= 2), "real connector retries");
                real.Stop();

                // A connector returning null, and Stop before Start.
                ManagerClient nothing = NewClient(null, new Session(), connect: () => null);
                nothing.Stop();
                nothing.Start();   // stopped: does not start
                Check.Equal(0, nothing.ConnectAttempts, "stopped client never connects");
            });

            Program.Run("ManagerClient_registers_with_the_session_id_when_building_register_throws", () =>
            {
                string name = NewPipeName();
                using (var manager = new FakeManager(name))
                {
                    ManagerClient client = NewClient(name, new Session(),
                        register: () => { throw new InvalidOperationException("E3D unreachable"); });
                    client.Start();
                    try
                    {
                        Check.True(manager.WaitForClient(), "connected");
                        JObject reg = manager.NextOf("register");
                        Check.True(reg != null && (string)reg["sessionId"] == "sid-1", "register with the session id");
                        Check.True(reg != null && reg["module"].Type == JTokenType.Null, "module null");
                    }
                    finally { client.Stop(); }
                }
            });

            Program.Run("ManagerClient_survives_a_failing_state_read_and_manager_errors", () =>
            {
                string name = NewPipeName();
                using (var manager = new FakeManager(name))
                {
                    var client = new ManagerClient("sid-2", new ManagerClient.Options
                    {
                        Connect = ManagerClient.DefaultConnector(name, 500),
                        BuildRegister = () => new RegisterMessage { SessionId = "sid-2" },
                        ReadState = () => { throw new InvalidOperationException("gate stuck"); },
                        HeartbeatMs = 50,
                        ReconnectMs = 100,
                    });
                    client.Start();
                    try
                    {
                        Check.True(manager.WaitForClient(), "connected");
                        Check.True(manager.NextOf("register") != null, "register");
                        manager.Send("not json");
                        manager.Send("{\"type\":\"error\",\"message\":\"bad register\"}");
                        Check.True(WaitUntil(() => client.LastManagerError == "bad register"), "error text kept");
                        Check.True(manager.NextOf("heartbeat") != null && manager.NextOf("heartbeat") != null,
                            "heartbeats go on");
                    }
                    finally { client.Stop(); }
                }
            });

            Program.Run("ManagerClient_PipeExists_sees_a_listening_manager_without_connecting", () =>
            {
                string name = NewPipeName();
                Check.True(!ManagerClient.PipeExists(name), "absent");
                using (new FakeManager(name))
                {
                    Check.True(ManagerClient.PipeExists(name), "present while the server listens");
                }
                Check.True(!ManagerClient.PipeExists(name), "gone after dispose");
            });

            Program.Run("ReadOnlyMode_SetWritable_raises_Changed", () =>
            {
                string old = Environment.GetEnvironmentVariable(ReadOnlyMode.VariableName);
                int raised = 0;
                Action handler = () => raised++;
                Action thrower = () => { throw new InvalidOperationException("handler bug"); };
                ReadOnlyMode.Changed += handler;
                ReadOnlyMode.Changed += thrower;
                try
                {
                    ReadOnlyMode.SetWritable(false);
                    Check.Equal(1, raised, "raised");
                    Check.True(ReadOnlyMode.IsOn, "the mode changed although a handler threw");
                }
                finally
                {
                    ReadOnlyMode.Changed -= handler;
                    ReadOnlyMode.Changed -= thrower;
                    Environment.SetEnvironmentVariable(ReadOnlyMode.VariableName, old);
                }
            });

            // ---- free port ---------------------------------------------------------------------------------------

            Program.Run("PortSelection_picks_a_free_port_only_when_nobody_chose_one", () =>
            {
                Check.True(PortSelection.ShouldPickFreePort(false, null), "nothing set");
                Check.True(PortSelection.ShouldPickFreePort(false, " "), "blank NEXUS_PORT");
                Check.True(!PortSelection.ShouldPickFreePort(false, "5001"), "NEXUS_PORT");
                Check.True(!PortSelection.ShouldPickFreePort(true, null), "SetPrefix");
                Check.Equal("http://localhost:6001/", PortSelection.LoopbackPrefix(6001), "loopback prefix");
            });

            Program.Run("PortSelection_free_loopback_port_can_be_bound", () =>
            {
                int port = PortSelection.PickFreeLoopbackPort();
                Check.True(port > 0 && port < 65536, "valid port");
                var again = new TcpListener(IPAddress.Loopback, port);
                again.Start();
                again.Stop();
            });

            Program.Run("AcceptLoop_backs_off_while_accepts_keep_failing_and_resets_after_one_succeeds", () =>
            {
                Check.Equal(0, AVEVA_Nexus.Http.AcceptLoop.DelayAfter(0), "no failure, no wait");
                Check.Equal(AVEVA_Nexus.Http.AcceptLoop.FirstDelayMs, AVEVA_Nexus.Http.AcceptLoop.DelayAfter(1), "first failure");
                Check.Equal(AVEVA_Nexus.Http.AcceptLoop.FirstDelayMs * 2, AVEVA_Nexus.Http.AcceptLoop.DelayAfter(2), "doubles");
                Check.Equal(AVEVA_Nexus.Http.AcceptLoop.MaxDelayMs, AVEVA_Nexus.Http.AcceptLoop.DelayAfter(1000), "capped");

                // Three failures, one success, two failures, then stop: the waits grow, reset, and nothing spins.
                var waits = new System.Collections.Generic.List<int>();
                var handled = new System.Collections.Generic.List<int>();
                int calls = 0;
                var cts = new CancellationTokenSource();
                Func<Task<int>> accept = () =>
                {
                    calls++;
                    if (calls == 4) return Task.FromResult(42);
                    if (calls == 7) { cts.Cancel(); }
                    return Task.FromException<int>(new System.Net.HttpListenerException(995));
                };
                AVEVA_Nexus.Http.AcceptLoop.RunAsync(accept, handled.Add, () => true, null, cts.Token,
                    (ms, ct) => { waits.Add(ms); return Task.CompletedTask; }).Wait(Wait);
                Check.Equal("42", string.Join(",", handled), "the accepted request is handled");
                Check.Equal("10,20,40,10,20,40", string.Join(",", waits), "waits grow, reset after the success");
                Check.Equal(7, calls, "stops once cancelled");
            });

            Program.Run("AcceptLoop_stops_without_waiting_when_the_listener_is_closed", () =>
            {
                int calls = 0, waits = 0;
                bool done = AVEVA_Nexus.Http.AcceptLoop.RunAsync<int>(
                    () => { calls++; return Task.FromException<int>(new ObjectDisposedException("listener")); },
                    _ => { }, () => false, null, CancellationToken.None,
                    (ms, ct) => { waits++; return Task.CompletedTask; }).Wait(Wait);
                Check.True(done, "returns");
                Check.Equal(1, calls, "one accept");
                Check.Equal(0, waits, "no wait");
            });

            Program.Run("AcceptLoop_failing_for_real_costs_few_accepts", () =>
            {
                // With the real Task.Delay: half a second of failures is a handful of accepts, not thousands.
                int calls = 0;
                var cts = new CancellationTokenSource(500);
                AVEVA_Nexus.Http.AcceptLoop.RunAsync<int>(
                    () => { Interlocked.Increment(ref calls); return Task.FromException<int>(new System.Net.HttpListenerException(995)); },
                    _ => { }, () => true, null, cts.Token).Wait(Wait);
                Check.True(calls >= 2 && calls <= 12, "accepts in 0.5 s: " + calls);
            });

            Program.Run("PortSelection_retries_another_port_when_the_bind_fails", () =>
            {
                var ports = new Queue<int>(new[] { 7001, 7002, 7003 });
                var tried = new List<string>();
                string prefix;
                string result = PortSelection.StartOnFreePort(() => ports.Dequeue(), p =>
                {
                    tried.Add(p);
                    if (tried.Count < 3) throw new HttpListenerException(183, "taken");
                    return "listener";
                }, 5, out prefix);
                Check.Equal("listener", result, "result");
                Check.Equal("http://localhost:7003/", prefix, "prefix of the attempt that worked");
                Check.Equal(3, tried.Count, "attempts");

                int attempts = 0;
                Check.Throws<InvalidOperationException>(() => PortSelection.StartOnFreePort<string>(() => 7000 + attempts,
                    p => { attempts++; throw new InvalidOperationException("never"); }, 5, out prefix), "all fail");
                Check.Equal(5, attempts, "five attempts at most");
            });

            Program.Run("SimpleHttpServer_without_a_chosen_prefix_listens_on_a_free_loopback_port", () =>
            {
                FieldInfo field = typeof(SimpleHttpServer).GetField("_prefix", BindingFlags.NonPublic | BindingFlags.Static);
                string oldPrefix = SimpleHttpServer.Prefix;
                string oldPort = Environment.GetEnvironmentVariable("NEXUS_PORT");
                var server = new SimpleHttpServer();
                try
                {
                    if (SimpleHttpServer.PrefixIsExplicit) return;   // another test chose one: nothing to check here
                    Environment.SetEnvironmentVariable("NEXUS_PORT", null);
                    server.Start();
                    Check.True(server.IsRunning, "running");
                    string prefix = SimpleHttpServer.Prefix;
                    Check.True(prefix.StartsWith("http://localhost:") && prefix != SimpleHttpServer.DefaultPrefix,
                        "free port chosen: " + prefix);
                    Check.True(!SimpleHttpServer.PrefixIsExplicit, "still not explicit");
                }
                finally
                {
                    server.Stop();
                    Environment.SetEnvironmentVariable("NEXUS_PORT", oldPort);
                    field.SetValue(null, oldPrefix);   // other suites read the default port
                }
            });

            Program.Run("SimpleHttpServer_moves_to_an_address_chosen_after_the_automatic_start", () =>
            {
                FieldInfo field = typeof(SimpleHttpServer).GetField("_prefix", BindingFlags.NonPublic | BindingFlags.Static);
                FieldInfo isExplicit = typeof(SimpleHttpServer).GetField("_prefixIsExplicit", BindingFlags.NonPublic | BindingFlags.Static);
                string oldPrefix = SimpleHttpServer.Prefix;
                object oldExplicit = isExplicit.GetValue(null);
                string oldPort = Environment.GetEnvironmentVariable("NEXUS_PORT");
                var server = new SimpleHttpServer();
                try
                {
                    Environment.SetEnvironmentVariable("NEXUS_PORT", null);
                    isExplicit.SetValue(null, false);
                    server.Start();
                    string automatic = SimpleHttpServer.Prefix;
                    server.Start();
                    Check.Equal(automatic, SimpleHttpServer.Prefix, "a second start changes nothing");
                    int port = PortSelection.PickFreeLoopbackPort();
                    SimpleHttpServer.Prefix = PortSelection.LoopbackPrefix(port);
                    server.Start();
                    Check.True(server.IsRunning, "running");
                    // A gateway that stops accepting fails here in seconds, not after HttpClient's 100 s.
                    using (var client = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(15) })
                    {
                        Check.True(client.GetAsync(PortSelection.LoopbackPrefix(port) + "api/Health").Result.IsSuccessStatusCode,
                            "answers on the chosen address");
                        Check.Throws<AggregateException>(() => client.GetAsync(automatic + "api/Health").Result.Dispose(), "left the first one");
                    }
                }
                finally
                {
                    server.Stop();
                    Environment.SetEnvironmentVariable("NEXUS_PORT", oldPort);
                    isExplicit.SetValue(null, oldExplicit);
                    field.SetValue(null, oldPrefix);
                }
            });

            Program.Run("PortSelection_BaseUrlOf_gives_a_callable_address", () =>
            {
                Check.Equal("http://localhost:5001/", PortSelection.BaseUrlOf("http://localhost:5001/"), "localhost");
                Check.Equal("http://localhost:5001/", PortSelection.BaseUrlOf("http://+:5001/"), "+");
                Check.Equal("http://localhost:5001/", PortSelection.BaseUrlOf("http://*:5001/"), "*");
                Check.Equal("http://127.0.0.1:80/", PortSelection.BaseUrlOf("http://127.0.0.1/"), "default port");
                Check.Equal(null, PortSelection.BaseUrlOf(null), "null");
            });

            // ---- autostart ---------------------------------------------------------------------------------------

            Program.Run("AutoStartPolicy_starts_with_NEXUS_PORT_or_a_running_manager", () =>
            {
                Func<string, bool> none = n => false;
                var d = AutoStartPolicy.Decide(Env("NEXUS_PORT", "5001"), none);
                Check.True(d.Start, "NEXUS_PORT starts");
                Check.Equal("http://+:5001/", d.Prefix, "NEXUS_PORT prefix as before");

                string asked = null;
                d = AutoStartPolicy.Decide(Env("NEXUS_MANAGER_PIPE", "mgr"), n => { asked = n; return true; });
                Check.True(d.Start, "manager pipe starts");
                Check.Equal(null, d.Prefix, "free port");
                Check.Equal("mgr", asked, "pipe name from NEXUS_MANAGER_PIPE");

                Check.True(!AutoStartPolicy.Decide(Env(), none).Start, "nothing: no start");
                Check.True(!AutoStartPolicy.Decide(Env(), n => { throw new IOException(); }).Start, "check failure: no start");
                Check.True(!AutoStartPolicy.Decide(Env("NEXUS_AUTOSTART", "0", "NEXUS_PORT", "5001"), n => true).Start,
                    "NEXUS_AUTOSTART=0 wins over NEXUS_PORT and the manager");
                Check.True(AutoStartPolicy.Decide(Env("NEXUS_AUTOSTART", "1"), n => true).Start, "NEXUS_AUTOSTART=1");
                Check.True(!AutoStartPolicy.Decide(Env(), n => true, resident: true).Start,
                    "graphical: waits for the person even with the manager running");
                Check.True(AutoStartPolicy.Decide(Env("NEXUS_AUTOSTART", "1"), n => true, resident: true).Start,
                    "graphical with NEXUS_AUTOSTART=1");
                Check.True(AutoStartPolicy.Decide(Env("NEXUS_PORT", "5001"), n => false, resident: true).Start,
                    "graphical with NEXUS_PORT");
            });
        }
    }
}
