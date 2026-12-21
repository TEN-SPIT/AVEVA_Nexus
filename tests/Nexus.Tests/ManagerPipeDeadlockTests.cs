using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AVEVA_Nexus.Integration;
using Newtonsoft.Json.Linq;
using Nexus.Contracts;
using FakeManager = Nexus.Tests.ManagerClientTests.FakeManager;

namespace Nexus.Tests
{
    // A connected pair of streams with the semantics of a Windows named pipe created without buffers: a Write returns
    // only once the other end has read every byte of it. On Linux .NET pipes are Unix sockets with kernel buffers, so
    // the add-in/Manager deadlock (both sides blocked writing to a peer that does not read) only shows over this.
    internal static class RendezvousPipe
    {
        public static void Create(out Stream a, out Stream b)
        {
            var aToB = new Lane();
            var bToA = new Lane();
            a = new End(bToA, aToB);
            b = new End(aToB, bToA);
        }

        // One direction: at most one write in flight, handed over to the reader byte by byte.
        sealed class Lane
        {
            readonly object _gate = new object();
            byte[] _data;
            int _offset;
            bool _closed;

            public void Write(byte[] buffer, int offset, int count)
            {
                if (count == 0) return;
                var mine = new byte[count];
                Buffer.BlockCopy(buffer, offset, mine, 0, count);
                lock (_gate)
                {
                    while (_data != null && !_closed) Monitor.Wait(_gate);   // one write at a time
                    if (_closed) throw new IOException("pipe closed");
                    _data = mine;
                    _offset = 0;
                    Monitor.PulseAll(_gate);
                    while (ReferenceEquals(_data, mine) && !_closed) Monitor.Wait(_gate);   // until all read
                    if (ReferenceEquals(_data, mine)) throw new IOException("pipe closed before the write was read");
                }
            }

            public int Read(byte[] buffer, int offset, int count)
            {
                lock (_gate)
                {
                    while (_data == null && !_closed) Monitor.Wait(_gate);
                    if (_data == null) return 0;
                    int n = Math.Min(count, _data.Length - _offset);
                    Buffer.BlockCopy(_data, _offset, buffer, offset, n);
                    _offset += n;
                    if (_offset == _data.Length)
                    {
                        _data = null;
                        Monitor.PulseAll(_gate);
                    }
                    return n;
                }
            }

            public void Close()
            {
                lock (_gate)
                {
                    _closed = true;
                    Monitor.PulseAll(_gate);
                }
            }
        }

        sealed class End : Stream
        {
            readonly Lane _in;
            readonly Lane _out;

            public End(Lane input, Lane output)
            {
                _in = input;
                _out = output;
            }

            public override bool CanRead { get { return true; } }
            public override bool CanWrite { get { return true; } }
            public override bool CanSeek { get { return false; } }
            public override long Length { get { throw new NotSupportedException(); } }
            public override long Position
            {
                get { throw new NotSupportedException(); }
                set { throw new NotSupportedException(); }
            }

            public override int Read(byte[] buffer, int offset, int count) { return _in.Read(buffer, offset, count); }
            public override void Write(byte[] buffer, int offset, int count) { _out.Write(buffer, offset, count); }

            // Overridden so reads and writes never share the base Stream's async serialisation (.NET Framework).
            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
            {
                return Task.Factory.StartNew(() => Read(buffer, offset, count), ct, TaskCreationOptions.LongRunning,
                    TaskScheduler.Default);
            }

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
            {
                return Task.Factory.StartNew(() => Write(buffer, offset, count), ct, TaskCreationOptions.LongRunning,
                    TaskScheduler.Default);
            }

            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
            public override void SetLength(long value) { throw new NotSupportedException(); }

            protected override void Dispose(bool disposing)
            {
                _in.Close();
                _out.Close();
                base.Dispose(disposing);
            }
        }
    }

    // Regression tests for the Windows pipe deadlock (net48 run of ManagerV2_panelLink_returns_a_one_time_panel_url
    // hung in FakeManager.Send; E3D froze after a few enable/disable): the add-in must keep reading the Manager and
    // must never block a caller while the Manager does not read.
    public static class ManagerPipeDeadlockTests
    {
        const int Wait = 5000;
        const int Fast = 100;   // what "returns at once" means for a caller on E3D's interface thread

        static string Command(string id, string command)
        {
            return "{\"type\":\"command\",\"id\":\"" + id + "\",\"command\":\"" + command + "\"}";
        }

        // One rendezvous connection, then nothing (a reconnect finds no Manager).
        static Func<Stream> Once(Stream stream)
        {
            int used = 0;
            return () =>
            {
                if (Interlocked.Exchange(ref used, 1) == 0) return stream;
                throw new IOException("no Manager");
            };
        }

        static ManagerClient NewClient(Stream stream, Func<CommandMessage, ResultMessage> handle, Func<ManagerClient.LocalState> local,
            int maxQueued = 256, int heartbeatMs = 20)
        {
            return new ManagerClient("sid-dl", new ManagerClient.Options
            {
                Connect = Once(stream),
                BuildRegister = () => new RegisterMessage { SessionId = "sid-dl", Pid = 42, Module = "Design", Mdb = "/TST-MDB" },
                ReadState = () => new ManagerClient.SessionState { Module = "Design", Mdb = "/TST-MDB" },
                ReadLocal = local,
                HandleCommand = handle,
                CommandTimeoutMs = 2000,
                HeartbeatMs = heartbeatMs,
                ReconnectMs = 100,
                MaxQueued = maxQueued,
            });
        }

        // How long a call took, run on another thread so a call that blocks (the regression) fails the test after
        // Wait ms instead of hanging the run.
        static long Time(Action action)
        {
            var clock = Stopwatch.StartNew();
            Task call = Task.Factory.StartNew(action, CancellationToken.None, TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
            if (!call.Wait(Wait)) return long.MaxValue;
            return clock.ElapsedMilliseconds;
        }

        // IsRegistered, or null when the call blocked.
        static bool? Registered(ManagerClient client)
        {
            Task<bool> call = Task.Factory.StartNew(() => client.IsRegistered, CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default);
            return call.Wait(Wait) ? call.Result : (bool?)null;
        }

        static void StopBounded(ManagerClient client, int waitMs)
        {
            Check.True(Time(() => client.Stop(waitMs)) < waitMs + 1000, "Stop returns within its waitMs");
        }

        // Every message that is not a heartbeat, until `until` matches or the time is up.
        static List<JObject> ReadUntil(FakeManager manager, Func<JObject, bool> until, int timeoutMs = Wait)
        {
            var got = new List<JObject>();
            DateTime end = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < end)
            {
                JObject m = manager.Next((int)Math.Max(1, (end - DateTime.UtcNow).TotalMilliseconds));
                if (m == null) break;
                if ((string)m["type"] == "heartbeat") continue;
                got.Add(m);
                if (until(m)) break;
            }
            return got;
        }

        public static void RunAll()
        {
            Program.Run("RendezvousPipe_write_returns_only_once_the_peer_read_it", () =>
            {
                Stream a, b;
                RendezvousPipe.Create(out a, out b);
                using (a)
                using (b)
                {
                    Task write = a.WriteAsync(new byte[] { 1, 2, 3 }, 0, 3);
                    Check.True(!write.Wait(200), "write pending while nobody reads");
                    var buffer = new byte[2];
                    Check.Equal(2, b.Read(buffer, 0, 2), "first part");
                    Check.True(!write.Wait(100), "still pending: one byte unread");
                    Check.Equal(1, b.Read(buffer, 0, 2), "rest");
                    Check.True(write.Wait(Wait), "write done once all was read");
                }
                Check.Throws<IOException>(() => a.Write(new byte[1], 0, 1), "closed");
            });

            Program.Run("ManagerClient_keeps_reading_commands_and_never_blocks_callers_while_the_manager_does_not_read", () =>
            {
                Stream managerEnd, addinEnd;
                RendezvousPipe.Create(out managerEnd, out addinEnd);
                string prefix = null;
                Func<ManagerClient.LocalState> local = () =>
                    ManagerClient.ListenerState(Volatile.Read(ref prefix), n => null, false);
                Func<CommandMessage, ResultMessage> handle = c =>
                {
                    if (c.Command == ManagerCommands.Enable) Volatile.Write(ref prefix, "http://localhost:51888/");
                    if (c.Command == ManagerCommands.Disable) Volatile.Write(ref prefix, null);
                    return new ResultMessage { Ok = true };
                };
                using (var manager = new FakeManager(managerEnd))
                {
                    ManagerClient client = NewClient(addinEnd, handle, local);
                    client.Start();
                    try
                    {
                        Check.True(manager.NextOf("register") != null, "register");
                        Check.True(ManagerClientTests.WaitUntil(() => Registered(client) == true), "registered");

                        // The Manager stops reading (~1.5 s) while it writes commands, as the Manager window does with
                        // enable/disable/enable. Heartbeats pile up on the add-in side meanwhile.
                        var clock = Stopwatch.StartNew();
                        Thread.Sleep(200);
                        Check.True(manager.TrySend(Command("d-1", "enable"), 1000), "1st command read by the add-in");
                        Check.True(manager.TrySend(Command("d-2", "disable"), 1000), "2nd command read while the 1st answers");
                        Check.True(manager.TrySend(Command("d-3", "enable"), 1000), "3rd command read");

                        // What E3D's interface thread calls (HostConfig.Start/Stop -> ListenerStarted/Stopped ->
                        // RequestRefresh; ReadOnlyMode.Changed; status checks) returns at once.
                        long worst = 0;
                        for (int i = 0; i < 10; i++)
                        {
                            worst = Math.Max(worst, Time(() => client.RequestRefresh()));
                            worst = Math.Max(worst, Time(() => { var ignored = client.IsRegistered; }));
                            if (worst == long.MaxValue) break;
                            Thread.Sleep(20);
                        }
                        Check.True(worst < Fast, "callers never wait for the pipe (worst "
                            + (worst == long.MaxValue ? "blocked" : worst + " ms") + ")");
                        while (clock.ElapsedMilliseconds < 1500) Thread.Sleep(20);

                        // The Manager reads again: every answer is there, in order, each result before its update.
                        var got = new List<JObject>();
                        bool sawLast = false;
                        got.AddRange(ReadUntil(manager, m =>
                        {
                            if (FoundResult(m, "d-3")) sawLast = true;
                            return sawLast && (string)m["type"] == "update";
                        }));
                        var results = got.FindAll(m => (string)m["type"] == "result");
                        Check.Equal(3, results.Count, "three results: " + string.Join(" | ", got));
                        if (results.Count == 3)
                        {
                            Check.Equal("d-1", (string)results[0]["id"], "1st");
                            Check.Equal("d-2", (string)results[1]["id"], "2nd");
                            Check.Equal("d-3", (string)results[2]["id"], "3rd");
                        }
                        int firstResult = got.FindIndex(m => (string)m["type"] == "result");
                        int firstUpdate = got.FindIndex(m => (string)m["type"] == "update");
                        Check.True(firstUpdate < 0 || firstResult < firstUpdate, "a result before any update it causes");
                        JObject last = got.FindLast(m => (string)m["type"] == "update");
                        Check.True(last != null && (bool)last["enabled"] && (int)last["port"] == 51888, "ends enabled");
                        Check.Equal(3, client.CommandsHandled, "handled");
                        Check.True(manager.NextOf("heartbeat") != null, "heartbeats go on");
                        Check.True(Registered(client) == true, "still registered");
                    }
                    finally { StopBounded(client, 200); }
                }
            });

            Program.Run("ManagerClient_bounds_its_queue_and_Stop_returns_when_the_manager_never_reads", () =>
            {
                Stream managerEnd, addinEnd;
                RendezvousPipe.Create(out managerEnd, out addinEnd);
                using (var manager = new FakeManager(managerEnd))
                {
                    ManagerClient client = NewClient(addinEnd, null, null, maxQueued: 8, heartbeatMs: 5);
                    client.Start();
                    Check.True(manager.NextOf("register") != null, "register");
                    // Not reading: heartbeats past 8 waiting lines are dropped, the client stays connected.
                    Check.True(ManagerClientTests.WaitUntil(() => client.Dropped > 0), "heartbeats dropped");
                    Check.True(Registered(client) == true, "a dropped heartbeat does not end the connection");
                    // The Manager reads again: what was queued arrives, then live heartbeats.
                    int received = 0;
                    while (manager.Next(300) != null && received < 100) received++;
                    Check.True(received >= 8, "queued heartbeats arrive (" + received + ")");

                    // Never reading again: Stop waits for the bye at most its waitMs.
                    Thread.Sleep(200);
                    long took = Time(() => client.Stop(150));
                    Check.True(took < 1000, "Stop bounded (" + took + " ms)");
                    Check.True(Registered(client) == false, "stopped");
                }
            });

            Program.Run("ManagerClient_a_command_running_on_a_busy_UI_does_not_stop_the_reader", () =>
            {
                Stream managerEnd, addinEnd;
                RendezvousPipe.Create(out managerEnd, out addinEnd);
                var release = new ManualResetEventSlim(false);
                var order = new List<string>();
                Func<CommandMessage, ResultMessage> handle = c =>
                {
                    if (c.Id == "slow") release.Wait(Wait);
                    lock (order) order.Add(c.Id);
                    return new ResultMessage { Ok = true };
                };
                using (var manager = new FakeManager(managerEnd))
                {
                    ManagerClient client = NewClient(addinEnd, handle, null);
                    client.Start();
                    try
                    {
                        Check.True(manager.NextOf("register") != null, "register");
                        manager.Send(Command("slow", "enable"));
                        // The slow enable (E3D's UI thread busy) runs; the reader still takes the next lines.
                        Check.True(manager.TrySend(Command("next", "panelLink"), 1000), "next command read during the slow one");
                        Check.True(manager.TrySend("{\"type\":\"error\",\"message\":\"m\"}", 1000), "and an error line");
                        Check.True(ManagerClientTests.WaitUntil(() => client.LastManagerError == "m", 1000), "error handled meanwhile");
                        release.Set();
                        List<JObject> got = ReadUntil(manager, m => (string)m["id"] == "next");
                        var ids = got.FindAll(m => (string)m["type"] == "result").ConvertAll(m => (string)m["id"]);
                        Check.Equal("slow,next", string.Join(",", ids), "results in arrival order");
                        lock (order) Check.Equal("slow,next", string.Join(",", order), "run one at a time, in order");
                    }
                    finally
                    {
                        release.Set();
                        StopBounded(client, 200);
                    }
                }
            });
        }

        static bool FoundResult(JObject m, string id)
        {
            return (string)m["type"] == "result" && (string)m["id"] == id;
        }
    }
}
