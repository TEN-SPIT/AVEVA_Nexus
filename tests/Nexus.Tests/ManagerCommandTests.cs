using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AVEVA_Nexus.Config;
using AVEVA_Nexus.Guard;
using AVEVA_Nexus.Http;
using AVEVA_Nexus.Integration;
using AVEVA_Nexus.Models;
using Newtonsoft.Json.Linq;
using Nexus.Contracts;
using FakeManager = Nexus.Tests.ManagerClientTests.FakeManager;

namespace Nexus.Tests
{
    // Protocol v2 on the add-in side (docs/manager/protocol.md, "Version 2"): presence before the HTTP listener,
    // the Manager's commands (enable, disable, setWritable, panelLink), their results and the updates that follow,
    // and the dispatch of E3D-touching commands to the UI context.
    public static class ManagerCommandTests
    {
        const int Wait = 5000;

        // A listener that only exists as a prefix: what HostConfig.Start / Stop change, without HttpListener.
        sealed class FakeHost
        {
            public volatile string Prefix;
            public volatile bool Writable;
            public int Starts;
            public int Stops;

            public ManagerClient.LocalState Local()
            {
                return ManagerClient.ListenerState(Prefix, n => n == "NEXUS_TOKEN" ? "tok" : null, Writable);
            }
        }

        // A UI thread of its own: Post queues the work there (like WindowsFormsSynchronizationContext).
        sealed class FakeUiContext : SynchronizationContext, IDisposable
        {
            readonly System.Collections.Concurrent.BlockingCollection<KeyValuePair<SendOrPostCallback, object>> _queue =
                new System.Collections.Concurrent.BlockingCollection<KeyValuePair<SendOrPostCallback, object>>();
            readonly Thread _thread;
            public int Posts;

            public FakeUiContext()
            {
                _thread = new Thread(() =>
                {
                    SetSynchronizationContext(this);
                    foreach (var item in _queue.GetConsumingEnumerable()) item.Key(item.Value);
                }) { IsBackground = true, Name = "fake UI" };
                _thread.Start();
            }

            public int ThreadId { get { return _thread.ManagedThreadId; } }

            public override void Post(SendOrPostCallback d, object state)
            {
                Interlocked.Increment(ref Posts);
                _queue.Add(new KeyValuePair<SendOrPostCallback, object>(d, state));
            }

            public void Dispose() { _queue.CompleteAdding(); }
        }

        // A UI thread that never pumps (a modal dialog in E3D).
        sealed class DeadUiContext : SynchronizationContext
        {
            public int Posts;
            public override void Post(SendOrPostCallback d, object state) { Interlocked.Increment(ref Posts); }
        }

        static ManagerCommandHandler.Operations Operations(FakeHost host)
        {
            return new ManagerCommandHandler.Operations
            {
                Enable = () =>
                {
                    if (host.Prefix != null) return;
                    host.Writable = false;
                    Interlocked.Increment(ref host.Starts);
                    host.Prefix = "http://localhost:" + (51000 + host.Starts) + "/";
                },
                Disable = () =>
                {
                    if (host.Prefix == null) return;
                    Interlocked.Increment(ref host.Stops);
                    host.Prefix = null;
                },
                // The HostConfig.SetWritable path: the guard decides.
                SetWritable = writable =>
                {
                    if (writable) HostConfigGuard.EnsureCanBecomeWritable();
                    host.Writable = writable;
                },
                PanelLink = () =>
                {
                    if (host.Prefix == null) throw new InvalidOperationException("Nexus is off in this session: turn it on first");
                    return ManagerCommandHandler.PanelUrl(host.Prefix, "n0nce");
                },
            };
        }

        static ManagerClient NewClient(string pipe, FakeHost host, Func<CommandMessage, ResultMessage> handle,
            int commandTimeoutMs = 30000)
        {
            return new ManagerClient("sid-v2", new ManagerClient.Options
            {
                Connect = ManagerClient.DefaultConnector(pipe, 500),
                BuildRegister = () => ManagerClient.BuildRegister("sid-v2",
                    () => new SessionInfo { Project = "TST", Module = "Design", Mdb = "/TST-MDB", ReadOnly = !host.Writable },
                    n => n == "NEXUS_TOKEN" ? "tok" : null, 42, host.Prefix, true, () => host.Writable, "2.0.0"),
                ReadState = () => new ManagerClient.SessionState { Module = "Design", Mdb = "/TST-MDB", Writable = host.Writable },
                ReadLocal = host.Local,
                HandleCommand = handle,
                CommandTimeoutMs = commandTimeoutMs,
                HeartbeatMs = 100,
                ReconnectMs = 100,
            });
        }

        // The next message that is not a heartbeat.
        static JObject NextReal(FakeManager manager, int timeoutMs = Wait)
        {
            DateTime end = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < end)
            {
                JObject m = manager.Next((int)Math.Max(1, (end - DateTime.UtcNow).TotalMilliseconds));
                if (m == null) return null;
                if ((string)m["type"] != "heartbeat") return m;
            }
            return null;
        }

        static string Command(string id, string command, string extra = "")
        {
            return "{\"type\":\"command\",\"id\":\"" + id + "\",\"command\":\"" + command + "\"" + extra + "}";
        }

        static bool IsNull(JToken token)
        {
            return token != null && token.Type == JTokenType.Null;
        }

        public static void RunAll()
        {
            // ---- contracts ---------------------------------------------------------------------------------------

            Program.Run("ManagerV2_command_and_result_wire_format", () =>
            {
                JObject r = JObject.Parse(ManagerClient.Serialize(new ResultMessage { Id = "c1", Ok = true }));
                Check.Equal("result", (string)r["type"], "type");
                Check.Equal("c1", (string)r["id"], "id");
                Check.Equal(true, (bool)r["ok"], "ok");
                Check.True(IsNull(r["message"]) && IsNull(r["url"]), "message and url null, present");
                JObject c = JObject.Parse(ManagerClient.Serialize(new CommandMessage
                {
                    Id = "c2", Command = ManagerCommands.SetWritable, Writable = true
                }));
                Check.Equal("command", (string)c["type"], "command type");
                Check.Equal("setWritable", (string)c["command"], "command name");
                Check.Equal(true, (bool)c["writable"], "writable");
                Check.Equal("enable", ManagerCommands.Enable, "enable");
                Check.Equal("disable", ManagerCommands.Disable, "disable");
                Check.Equal("panelLink", ManagerCommands.PanelLink, "panelLink");
                JObject u = JObject.Parse(ManagerClient.Serialize(new UpdateMessage { SessionId = "s", Enabled = false }));
                Check.Equal(false, (bool)u["enabled"], "update enabled");
                Check.True(IsNull(u["port"]) && IsNull(u["baseUrl"]) && IsNull(u["token"]), "update address null");
            });

            // ---- presence ----------------------------------------------------------------------------------------

            Program.Run("ManagerV2_BuildRegister_while_off_has_enabled_false_and_no_address", () =>
            {
                RegisterMessage r = ManagerClient.BuildRegister("sid", () => new SessionInfo { Module = "Design" },
                    ManagerClientTests.Env("NEXUS_TOKEN", "tok"), 7, null, true, () => false, "2.0.0");
                Check.Equal(false, r.Enabled, "enabled");
                Check.Equal(null, r.Port, "port");
                Check.Equal(null, r.BaseUrl, "baseUrl");
                Check.Equal(null, r.Token, "token hidden while off");
                Check.Equal("Design", r.Module, "module still reported");
                JObject json = JObject.Parse(ManagerClient.Serialize(r));
                Check.Equal(false, (bool)json["enabled"], "enabled on the wire");
                Check.True(IsNull(json["port"]), "port null on the wire");

                r = ManagerClient.BuildRegister("sid", () => null, ManagerClientTests.Env("NEXUS_TOKEN", "tok"), 7,
                    "http://localhost:5123/", false, () => false, null);
                Check.Equal(true, r.Enabled, "enabled with a prefix");
                Check.Equal(5123, r.Port, "port");
                Check.Equal("tok", r.Token, "token while on");
            });

            Program.Run("ManagerV2_presence_registers_off_then_reports_a_listener_started_and_stopped_elsewhere", () =>
            {
                string name = ManagerClientTests.NewPipeName();
                var host = new FakeHost();
                using (var manager = new FakeManager(name))
                {
                    ManagerClient client = NewClient(name, host, null);
                    client.Start();
                    try
                    {
                        Check.True(manager.WaitForClient(), "connected");
                        JObject reg = manager.NextOf("register");
                        Check.True(reg != null, "register");
                        if (reg == null) return;
                        Check.Equal(false, (bool)reg["enabled"], "enabled false");
                        Check.True(IsNull(reg["port"]) && IsNull(reg["baseUrl"]) && IsNull(reg["token"]), "no address");
                        Check.Equal("Design", (string)reg["module"], "module");

                        // The PML panel starts Nexus (HostConfig.Start -> ListenerStarted -> RequestRefresh).
                        host.Prefix = "http://localhost:51999/";
                        client.RequestRefresh();
                        JObject up = manager.NextOf("update");
                        Check.True(up != null && (bool)up["enabled"], "update enabled");
                        Check.True(up != null && (int)up["port"] == 51999, "update port");
                        Check.True(up != null && (string)up["baseUrl"] == "http://localhost:51999/", "update baseUrl");
                        Check.True(up != null && (string)up["token"] == "tok", "update token");

                        host.Prefix = null;
                        client.RequestRefresh();
                        up = manager.NextOf("update");
                        Check.True(up != null && !(bool)up["enabled"], "update disabled");
                        Check.True(up != null && IsNull(up["port"]) && IsNull(up["baseUrl"]), "address cleared");
                        Check.True(manager.NextOf("update", 400) == null, "no update without a change");
                        Check.True(manager.NextOf("bye", 200) == null, "stopping the listener is not a bye");
                    }
                    finally { client.Stop(); }
                }
            });

            // ---- commands over the pipe ------------------------------------------------------------------------

            Program.Run("ManagerV2_enable_and_disable_answer_a_result_then_an_update", () =>
            {
                string name = ManagerClientTests.NewPipeName();
                var host = new FakeHost();
                var handler = new ManagerCommandHandler(Operations(host), null);
                using (var manager = new FakeManager(name))
                {
                    ManagerClient client = NewClient(name, host, handler.Handle);
                    client.Start();
                    try
                    {
                        Check.True(manager.WaitForClient(), "connected");
                        Check.True(manager.NextOf("register") != null, "register");

                        manager.Send(Command("c-1", "enable"));
                        JObject result = NextReal(manager);
                        Check.True(result != null && (string)result["type"] == "result", "result first");
                        if (result == null) return;
                        Check.Equal("c-1", (string)result["id"], "id");
                        Check.Equal(true, (bool)result["ok"], "ok");
                        JObject up = NextReal(manager);
                        Check.True(up != null && (string)up["type"] == "update", "then an update");
                        if (up == null) return;
                        Check.Equal(true, (bool)up["enabled"], "enabled");
                        Check.Equal(51001, (int)up["port"], "port");
                        Check.Equal("http://localhost:51001/", (string)up["baseUrl"], "baseUrl");
                        Check.Equal(false, (bool)up["writable"], "read-only");

                        manager.Send(Command("c-2", "enable"));   // already on: ok, nothing changes
                        result = NextReal(manager);
                        Check.True(result != null && (bool)result["ok"] && (string)result["id"] == "c-2", "second enable ok");
                        Check.Equal(1, host.Starts, "started once");
                        Check.True(manager.NextOf("update", 400) == null, "no update without a change");

                        manager.Send(Command("c-3", "disable"));
                        result = NextReal(manager);
                        Check.True(result != null && (string)result["type"] == "result" && (bool)result["ok"], "disable ok");
                        up = NextReal(manager);
                        Check.True(up != null && (string)up["type"] == "update" && !(bool)up["enabled"], "update off");
                        Check.True(up != null && IsNull(up["port"]) && IsNull(up["baseUrl"]) && IsNull(up["token"]),
                            "address cleared");
                        Check.True(manager.NextOf("heartbeat") != null, "heartbeats go on");
                        Check.Equal(3, client.CommandsHandled, "three commands");
                    }
                    finally { client.Stop(); }
                }
            });

            Program.Run("ManagerV2_setWritable_refused_by_the_guard_answers_ok_false_with_the_reason", () =>
            {
                RunWatch.Current.ResetForTests();
                GuardState.Current = new GuardState();
                string name = ManagerClientTests.NewPipeName();
                var host = new FakeHost();
                var handler = new ManagerCommandHandler(Operations(host), null);
                using (var manager = new FakeManager(name))
                {
                    ManagerClient client = NewClient(name, host, handler.Handle);
                    client.Start();
                    try
                    {
                        Check.True(manager.WaitForClient(), "connected");
                        Check.True(manager.NextOf("register") != null, "register");

                        // An unacknowledged violation: becoming writable is refused.
                        using (RunWatch.Current.Begin(new GuardState())) RunWatch.Current.OnTouch("X", "claim");
                        manager.Send(Command("w-1", "setWritable", ",\"writable\":true"));
                        JObject result = NextReal(manager);
                        Check.True(result != null && (string)result["type"] == "result", "result");
                        if (result == null) return;
                        Check.Equal(false, (bool)result["ok"], "refused");
                        Check.True(((string)result["message"] ?? "").Contains("acknowledge"), "guard message: " + result["message"]);
                        Check.True(!host.Writable, "still read-only");
                        Check.True(manager.NextOf("update", 400) == null, "no update: nothing changed");

                        RunWatch.Current.Acknowledge();
                        manager.Send(Command("w-2", "setWritable", ",\"writable\":true"));
                        result = NextReal(manager);
                        Check.True(result != null && (bool)result["ok"], "allowed once acknowledged");
                        JObject up = NextReal(manager);
                        Check.True(up != null && (string)up["type"] == "update" && (bool)up["writable"], "update writable");

                        manager.Send(Command("w-3", "setWritable"));   // no "writable"
                        result = NextReal(manager);
                        Check.True(result != null && !(bool)result["ok"] && (string)result["id"] == "w-3", "writable missing");
                    }
                    finally
                    {
                        client.Stop();
                        RunWatch.Current.ResetForTests();
                    }
                }
            });

            Program.Run("ManagerV2_panelLink_returns_a_one_time_panel_url", () =>
            {
                string name = ManagerClientTests.NewPipeName();
                var host = new FakeHost();
                var handler = new ManagerCommandHandler(Operations(host), null);
                using (var manager = new FakeManager(name))
                {
                    ManagerClient client = NewClient(name, host, handler.Handle);
                    client.Start();
                    try
                    {
                        Check.True(manager.WaitForClient(), "connected");
                        Check.True(manager.NextOf("register") != null, "register");
                        manager.Send(Command("p-1", "panelLink"));
                        JObject result = NextReal(manager);
                        Check.True(result != null && !(bool)result["ok"] && IsNull(result["url"]), "off: no link");

                        host.Prefix = "http://localhost:51555/";
                        manager.Send(Command("p-2", "panelLink"));
                        result = NextReal(manager);
                        while (result != null && (string)result["type"] == "update") result = NextReal(manager);
                        Check.True(result != null && (bool)result["ok"], "ok");
                        Check.Equal("http://localhost:51555/panel?nonce=n0nce", result == null ? null : (string)result["url"], "url");
                    }
                    finally { client.Stop(); }
                }

                // The real nonce, from a + prefix: callable and redeemable once.
                var auth = new PanelAuth();
                string url = ManagerCommandHandler.PanelUrl("http://+:5001/", auth.IssueNonce(DateTime.UtcNow));
                Check.True(url.StartsWith("http://localhost:5001/panel?nonce="), "callable url: " + url);
                string nonce = url.Substring(url.IndexOf("nonce=", StringComparison.Ordinal) + 6);
                Check.True(auth.RedeemNonce(nonce, DateTime.UtcNow) != null, "nonce redeemable");
                Check.True(auth.RedeemNonce(nonce, DateTime.UtcNow) == null, "only once");
                Check.Throws<InvalidOperationException>(() => ManagerCommandHandler.PanelUrl(null, "x"), "no prefix");
            });

            Program.Run("ManagerV2_unknown_command_and_handler_failures_answer_ok_false_and_the_client_goes_on", () =>
            {
                string name = ManagerClientTests.NewPipeName();
                var host = new FakeHost();
                var handler = new ManagerCommandHandler(Operations(host), null);
                int calls = 0;
                Func<CommandMessage, ResultMessage> handle = c =>
                {
                    if (Interlocked.Increment(ref calls) == 2) throw new InvalidOperationException("handler bug");
                    return handler.Handle(c);
                };
                using (var manager = new FakeManager(name))
                {
                    ManagerClient client = NewClient(name, host, handle);
                    client.Start();
                    try
                    {
                        Check.True(manager.WaitForClient(), "connected");
                        Check.True(manager.NextOf("register") != null, "register");

                        manager.Send(Command("u-1", "reboot"));
                        JObject result = NextReal(manager);
                        Check.True(result != null && !(bool)result["ok"], "unknown: ok false");
                        Check.True(result != null && ((string)result["message"]).Contains("reboot"), "names the command");
                        Check.Equal("u-1", result == null ? null : (string)result["id"], "id");

                        manager.Send(Command("u-2", "enable"));   // the handler throws
                        result = NextReal(manager);
                        Check.True(result != null && !(bool)result["ok"] && (string)result["message"] == "handler bug",
                            "exception message");

                        manager.Send("{\"type\":\"command\",\"id\":\"u-3\",\"command\":\"setWritable\",\"writable\":\"maybe\"}");
                        result = NextReal(manager);
                        Check.True(result != null && !(bool)result["ok"] && (string)result["id"] == "u-3", "unreadable command");

                        manager.Send("{\"type\":\"command\"");   // not even JSON
                        manager.Send(Command("u-4", "enable"));   // still served
                        result = NextReal(manager);
                        Check.True(result != null && (bool)result["ok"] && (string)result["id"] == "u-4", "client still serves");
                        Check.True(manager.NextOf("heartbeat") != null, "heartbeats go on");
                        Check.True(client.IsRegistered, "registered");
                    }
                    finally { client.Stop(); }
                }

                // No handler at all (phase-1 host): every command is refused, nothing breaks.
                using (var manager = new FakeManager(name))
                {
                    ManagerClient client = NewClient(name, host, null);
                    client.Start();
                    try
                    {
                        Check.True(manager.WaitForClient(), "connected");
                        Check.True(manager.NextOf("register") != null, "register");
                        manager.Send(Command("n-1", "enable"));
                        JObject result = NextReal(manager);
                        Check.True(result != null && (string)result["type"] == "result" && !(bool)result["ok"], "refused");
                    }
                    finally { client.Stop(); }
                }
            });

            Program.Run("ManagerV2_a_command_that_hangs_answers_timeout_and_frees_the_reader", () =>
            {
                string name = ManagerClientTests.NewPipeName();
                var host = new FakeHost();
                var release = new ManualResetEventSlim(false);
                Func<CommandMessage, ResultMessage> handle = c =>
                {
                    if (c.Id == "t-1") release.Wait(10000);
                    return new ResultMessage { Ok = true };
                };
                using (var manager = new FakeManager(name))
                {
                    ManagerClient client = NewClient(name, host, handle, commandTimeoutMs: 300);
                    client.Start();
                    try
                    {
                        Check.True(manager.WaitForClient(), "connected");
                        Check.True(manager.NextOf("register") != null, "register");
                        var clock = System.Diagnostics.Stopwatch.StartNew();
                        manager.Send(Command("t-1", "enable"));
                        JObject result = NextReal(manager);
                        Check.True(result != null && !(bool)result["ok"] && (string)result["message"] == "timeout", "timeout");
                        Check.True(clock.ElapsedMilliseconds < 3000, "answered after the timeout, not the work");
                        manager.Send(Command("t-2", "enable"));
                        result = NextReal(manager);
                        Check.True(result != null && (bool)result["ok"] && (string)result["id"] == "t-2", "next command served");
                    }
                    finally
                    {
                        release.Set();
                        client.Stop();
                    }
                }
            });

            // ---- the handler on its own -------------------------------------------------------------------------

            Program.Run("ManagerV2_handler_runs_E3D_commands_on_the_UI_context", () =>
            {
                var host = new FakeHost();
                int enableThread = 0;
                var ops = Operations(host);
                Action enable = ops.Enable;
                ops.Enable = () => { enableThread = Thread.CurrentThread.ManagedThreadId; enable(); };
                using (var ui = new FakeUiContext())
                {
                    var handler = new ManagerCommandHandler(ops, ui, 2000);
                    ResultMessage r = handler.Handle(new CommandMessage { Id = "e", Command = ManagerCommands.Enable });
                    Check.True(r.Ok, "ok");
                    Check.Equal("e", r.Id, "id");
                    Check.Equal(ui.ThreadId, enableThread, "ran on the UI thread");
                    Check.True(enableThread != Thread.CurrentThread.ManagedThreadId, "not on the caller");
                    Check.Equal(1, ui.Posts, "posted once");

                    // A failure on the UI thread comes back as ok:false with its message.
                    ops.Disable = () => { throw new InvalidOperationException("stop refused"); };
                    r = handler.Handle(new CommandMessage { Id = "d", Command = ManagerCommands.Disable });
                    Check.True(!r.Ok && r.Message == "stop refused", "failure message");

                    // panelLink does not touch E3D: inline, no post.
                    r = handler.Handle(new CommandMessage { Id = "p", Command = ManagerCommands.PanelLink });
                    Check.True(r.Ok && r.Url != null, "panel link");
                    Check.Equal(2, ui.Posts, "panelLink not posted");
                }

                // Headless: no context, inline on the caller's thread.
                var inline = new ManagerCommandHandler(ops, null, 2000);
                host.Prefix = null;
                Check.True(inline.Handle(new CommandMessage { Id = "e2", Command = ManagerCommands.Enable }).Ok, "headless ok");
                Check.Equal(Thread.CurrentThread.ManagedThreadId, enableThread, "headless runs inline");
            });

            Program.Run("ManagerV2_handler_times_out_when_the_UI_thread_does_not_pump_and_never_runs_it_later", () =>
            {
                var host = new FakeHost();
                var dead = new DeadUiContext();
                var handler = new ManagerCommandHandler(Operations(host), dead, 200);
                var clock = System.Diagnostics.Stopwatch.StartNew();
                ResultMessage r = handler.Handle(new CommandMessage { Id = "x", Command = ManagerCommands.Enable });
                Check.True(!r.Ok && r.Message == ManagerCommandHandler.TimeoutMessage, "timeout");
                Check.True(clock.ElapsedMilliseconds < 2000, "bounded wait");
                Check.Equal("x", r.Id, "id");
                Check.Equal(null, host.Prefix, "not started");

                // A UI thread that pumps late: the abandoned command is skipped.
                var queued = new List<SendOrPostCallback>();
                var late = new LateUiContext(queued);
                handler = new ManagerCommandHandler(Operations(host), late, 100);
                r = handler.Handle(new CommandMessage { Id = "y", Command = ManagerCommands.Enable });
                Check.True(!r.Ok, "timeout");
                foreach (var work in queued) work(null);
                Check.Equal(null, host.Prefix, "abandoned command did not run when the UI thread came back");
                Check.Equal(0, host.Starts, "never started");
            });

            Program.Run("ManagerV2_handler_rejects_bad_commands_without_throwing", () =>
            {
                var handler = new ManagerCommandHandler(new ManagerCommandHandler.Operations(), null, 100);
                Check.True(!handler.Handle(null).Ok, "null command");
                Check.True(!handler.Handle(new CommandMessage { Id = "a" }).Ok, "no command name");
                ResultMessage r = handler.Handle(new CommandMessage { Id = "b", Command = ManagerCommands.Enable });
                Check.True(!r.Ok && r.Id == "b", "operation missing");
                Check.True(!handler.Handle(new CommandMessage { Id = "c", Command = ManagerCommands.PanelLink }).Ok, "no panel");
                Check.True(!handler.Handle(new CommandMessage { Id = "d", Command = ManagerCommands.SetWritable, Writable = false }).Ok,
                    "no setWritable");
            });

            // ---- the process-wide client (what the add-in and HostConfig call) ------------------------------------

            Program.Run("ManagerV2_presence_at_load_then_ListenerStarted_and_Stopped_send_updates_and_unload_says_bye", () =>
            {
                string name = ManagerClientTests.NewPipeName();
                string oldPipe = Environment.GetEnvironmentVariable(ManagerProtocol.PipeNameVariable);
                Func<AVEVA_Nexus.Integration.IAvevaProvider> oldFactory = Providers.Factory;
                Environment.SetEnvironmentVariable(ManagerProtocol.PipeNameVariable, name);
                Providers.Factory = () => new FakeProvider();
                ManagerClient.StopCurrent();
                try
                {
                    using (var manager = new FakeManager(name))
                    {
                        int calls = 0;
                        ManagerClient.StartPresence(null, "2.0.0", c =>
                        {
                            Interlocked.Increment(ref calls);
                            return new ResultMessage { Ok = true };
                        });
                        Check.True(manager.WaitForClient(), "connected at load");
                        JObject reg = manager.NextOf("register");
                        Check.True(reg != null, "register");
                        if (reg == null) return;
                        Check.Equal(false, (bool)reg["enabled"], "Nexus off at load");
                        Check.Equal(ManagerClient.ProcessSessionId, (string)reg["sessionId"], "the process session id");
                        Check.Equal("2.0.0", (string)reg["addinVersion"], "version");

                        ManagerClient.ListenerStarted("http://localhost:51777/", false, "2.0.0");
                        JObject up = manager.NextOf("update");
                        Check.True(up != null && (bool)up["enabled"] && (int)up["port"] == 51777, "update on start");
                        Check.Equal("http://localhost:51777/", ManagerClient.ListenerPrefix, "prefix kept");

                        manager.Send(Command("k-1", "panelLink"));
                        Check.True(manager.NextOf("result") != null, "commands reach the handler");
                        Check.Equal(1, Volatile.Read(ref calls), "handler called");

                        ManagerClient.ListenerStopping();   // presence: no bye
                        ManagerClient.ListenerStopped();
                        up = manager.NextOf("update");
                        Check.True(up != null && !(bool)up["enabled"], "update on stop");
                        Check.Equal(null, ManagerClient.ListenerPrefix, "prefix cleared");

                        Task unload = Task.Run(() => ManagerClient.StopCurrent());   // the add-in unloads
                        JObject bye = manager.NextOf("bye");
                        Check.True(unload.Wait(5000), "StopCurrent returns");
                        Check.True(bye != null && (string)bye["sessionId"] == (string)reg["sessionId"], "bye on unload");
                    }

                    // No presence (NEXUS_AUTOSTART=0, then the PML panel starts Nexus): phase-1 behaviour, bye on stop.
                    using (var manager = new FakeManager(name))
                    {
                        ManagerClient.ListenerStarted("http://localhost:51778/", false, "2.0.0");
                        Check.True(manager.WaitForClient(), "connected on start");
                        JObject reg = manager.NextOf("register");
                        Check.True(reg != null && (bool)reg["enabled"] && (int)reg["port"] == 51778, "register enabled");
                        Check.True(reg != null && (string)reg["sessionId"] == ManagerClient.ProcessSessionId,
                            "same session id for the whole add-in load");
                        // The bye is written while this Manager reads (a Windows pipe write waits for the reader).
                        Task stopping = Task.Run(() => ManagerClient.ListenerStopping());
                        Check.True(manager.NextOf("bye") != null, "bye on stop without presence");
                        Check.True(stopping.Wait(5000), "ListenerStopping returns");
                        ManagerClient.ListenerStopped();
                        Check.True(ManagerClient.Current == null, "client gone");
                    }
                }
                finally
                {
                    ManagerClient.StopCurrent();
                    ManagerClient.ListenerStopped();
                    Providers.Factory = oldFactory;
                    Environment.SetEnvironmentVariable(ManagerProtocol.PipeNameVariable, oldPipe);
                }
            });
        }

        // Queues posts for the test to run later (a UI thread that comes back after the timeout).
        sealed class LateUiContext : SynchronizationContext
        {
            readonly List<SendOrPostCallback> _queued;
            public LateUiContext(List<SendOrPostCallback> queued) { _queued = queued; }
            public override void Post(SendOrPostCallback d, object state) { lock (_queued) _queued.Add(d); }
        }
    }
}
