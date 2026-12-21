using AVEVA_Nexus.Config;
using AVEVA_Nexus.Http;
using AVEVA_Nexus.Logging;
using AVEVA_Nexus.Models;
using AVEVA_Nexus.Services;
using AVEVA_Nexus.Validation;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using Nexus.Contracts;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AVEVA_Nexus.Integration
{
    // Registers this E3D session with the Nexus Manager over its named pipe (docs/manager/protocol.md): register when
    // connected, heartbeat every 5 s, update when the module, MDB, read-only mode or (v2) the HTTP listener changed,
    // bye on stop. Everything runs on a background thread and nothing here can block or throw into E3D: with no
    // Manager the add-in works as before (HTTP only) and the client retries every 10 s, so a Manager started later
    // still learns about the session.
    //
    // Protocol v2: the client starts when the add-in loads (presence), whether the HTTP listener runs or not, and
    // answers the Manager's `command` lines (enable, disable, setWritable, panelLink) through Options.HandleCommand
    // with a `result` line, followed by an `update` when the state changed. Commands run one at a time, in arrival
    // order, on a command worker of the connection, at most Options.CommandTimeoutMs each; a handler that throws or
    // hangs never stops the client, and the pipe reader keeps reading while a command runs.
    //
    // No caller ever waits on the pipe. On Windows a pipe write completes only when the other side reads (pipes with
    // no buffer), so a thread that writes while holding a lock, or a reader that stops to write, deadlocks with a
    // Manager doing the same. Every line is queued (in order: register first, a result before the update it
    // causes) and written by the connection's writer thread alone; the locks here are only held for in-memory work.
    // A Manager that stops reading only delays the lines (heartbeats are dropped past Options.MaxQueued); one that
    // never reads again ends the connection, and the client reconnects.
    //
    // E3D is only read through Options.BuildRegister / Options.ReadState, which production wires to SessionService
    // (so to the provider and AvevaGate, like any request), always from this client's threads, never from E3D's.
    // Heartbeats never wait for E3D: the state is re-read on a separate worker, at most one at a time.
    // Options.ReadLocal (listener and read-only mode) does not touch E3D and is read on every check.
    //
    // Pure logic: no Aveva.* references (it is compiled by the unit-test runner).
    public sealed class ManagerClient
    {
        // What `update` reports.
        public sealed class SessionState
        {
            public string Module;
            public string Mdb;
            public bool Writable;

            public bool SameAs(SessionState other)
            {
                return other != null && Module == other.Module && Mdb == other.Mdb && Writable == other.Writable;
            }
        }

        // What `update` reports besides SessionState, read without touching E3D (protocol v2).
        public sealed class LocalState
        {
            public bool Enabled;
            public int? Port;
            public string BaseUrl;
            public string Token;
            public bool Writable;
        }

        // Everything `register` / `update` report, as last sent.
        sealed class Snapshot
        {
            public string Module;
            public string Mdb;
            public bool Writable;
            public bool Enabled;
            public int? Port;
            public string BaseUrl;
            public string Token;

            public bool SameAs(Snapshot other)
            {
                return other != null && Module == other.Module && Mdb == other.Mdb && Writable == other.Writable
                    && Enabled == other.Enabled && Port == other.Port && BaseUrl == other.BaseUrl && Token == other.Token;
            }
        }

        public sealed class Options
        {
            // Opens a connection to the Manager; throws (or returns null) when it is not there. Required.
            public Func<Stream> Connect;
            // The register message, built again at each connection, on the client's thread. Required.
            public Func<RegisterMessage> BuildRegister;
            // Current module/MDB/mode, read after each heartbeat; null (or a null result) means "skip this time".
            public Func<SessionState> ReadState;
            // Listener and read-only mode, read without E3D (cheap, on the client's threads). Null: the listener
            // fields stay as registered and Writable comes from ReadState (phase 1).
            public Func<LocalState> ReadLocal;
            // Runs a Manager `command` and returns its result (production: ManagerCommandHandler.Handle). Called on
            // a worker thread; null answers every command ok:false.
            public Func<CommandMessage, ResultMessage> HandleCommand;
            public int CommandTimeoutMs = ManagerProtocol.CommandTimeoutSeconds * 1000;
            public int HeartbeatMs = ManagerProtocol.HeartbeatSeconds * 1000;
            public int ReconnectMs = ManagerProtocol.ReconnectSeconds * 1000;
            // Lines waiting for a Manager that does not read: past this many, heartbeats are dropped; past four
            // times as many, the connection ends (and the client reconnects and registers again).
            public int MaxQueued = 256;
        }

        static readonly JsonSerializerSettings Wire = new JsonSerializerSettings
        {
            ContractResolver = new CamelCasePropertyNamesContractResolver(),
            Formatting = Formatting.None,
        };
        static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);

        readonly Options _options;
        readonly string _sessionId;
        readonly ManualResetEvent _stopEvent = new ManualResetEvent(false);
        readonly AutoResetEvent _refreshNow = new AutoResetEvent(false);
        // Guards _connection, _stopped, _e3d, _sent and _thread. Only ever held for in-memory work: no pipe I/O, no
        // E3D call and no wait happens under it, so any thread (E3D's interface thread included) gets it at once.
        readonly object _state = new object();
        Connection _connection;   // the live pipe connection, or null
        bool _stopped;
        SessionState _e3d;   // last module/MDB/mode read from E3D (or registered)
        Snapshot _sent;      // last state queued (register or update)
        Thread _thread;
        int _refreshing;
        int _commandsHandled;
        int _connectAttempts;
        int _registrations;
        string _lastNote;

        public ManagerClient(string sessionId, Options options)
        {
            if (options == null) throw new ArgumentNullException("options");
            _sessionId = sessionId;
            _options = options;
        }

        public string SessionId { get { return _sessionId; } }
        // True once `register` was written on the live connection (and until bye or the connection ends).
        public bool IsRegistered
        {
            get
            {
                lock (_state) return !_stopped && _connection != null && _connection.RegisterWritten && !_connection.IsClosed;
            }
        }
        public int ConnectAttempts { get { return Volatile.Read(ref _connectAttempts); } }
        public int Registrations { get { return Volatile.Read(ref _registrations); } }
        public int CommandsHandled { get { return Volatile.Read(ref _commandsHandled); } }
        // Messages dropped because the Manager did not read them (heartbeats first), for diagnostics and tests.
        public int Dropped { get { return Volatile.Read(ref _dropped); } }
        int _dropped;
        // Text of the last `error` the Manager sent, for diagnostics.
        public string LastManagerError { get; private set; }

        public void Start()
        {
            try
            {
                lock (_state)
                {
                    if (_thread != null || _stopped) return;
                    _thread = new Thread(Loop) { IsBackground = true, Name = "Nexus Manager client" };
                    _thread.Start();
                }
                ReadOnlyMode.Changed += OnReadOnlyModeChanged;
            }
            catch (Exception ex) { Log(ex); }
        }

        // Queues bye (when registered) and stops. Waits at most waitMs for the writer to put the bye on the pipe, so a
        // Manager that does not read never holds the caller (E3D's interface thread when PML calls HostConfig.Stop)
        // for longer.
        public void Stop(int waitMs = 1000)
        {
            try
            {
                Connection connection;
                bool bye;
                lock (_state)
                {
                    if (_stopped) return;
                    _stopped = true;   // from here no register, heartbeat, update or result is queued
                    connection = _connection;
                    bye = connection != null && connection.RegisterQueued
                        && connection.PostLast(Serialize(new ByeMessage { SessionId = _sessionId }));
                }
                ReadOnlyMode.Changed -= OnReadOnlyModeChanged;
                if (bye)
                {
                    try { connection.WaitFlushed(Math.Max(0, waitMs)); } catch (Exception ex) { Log(ex); }
                }
                _stopEvent.Set();   // the loop closes the pipe and ends
            }
            catch (Exception ex) { Log(ex); }
        }

        // Asks for the session state (E3D and listener) to be re-read now (an `update` follows if it changed).
        // Only sets an event: safe on any thread.
        public void RequestRefresh()
        {
            try { _refreshNow.Set(); } catch (ObjectDisposedException) { }
        }

        void OnReadOnlyModeChanged()
        {
            RequestRefresh();
        }

        void Loop()
        {
            try
            {
                while (!_stopEvent.WaitOne(0))
                {
                    Stream stream = TryConnect();
                    if (stream != null) RunConnection(stream);
                    if (_stopEvent.WaitOne(Math.Max(0, _options.ReconnectMs))) break;
                }
            }
            catch (Exception ex) { Log(ex); }
        }

        Stream TryConnect()
        {
            Interlocked.Increment(ref _connectAttempts);
            try
            {
                Stream stream = _options.Connect();
                if (stream == null) Note("Nexus Manager not reachable");
                return stream;
            }
            catch (Exception ex)
            {
                Note("Nexus Manager not reachable (" + ex.GetType().Name + ": " + ex.Message + "); retrying every "
                    + _options.ReconnectMs / 1000.0 + " s");
                return null;
            }
        }

        // Runs on the client's loop thread for the life of one connection. The connection's own threads do the
        // pipe I/O (writer), the reading (reader) and the commands (command worker); this thread only queues
        // register, heartbeats and updates, so it never waits on the pipe either.
        void RunConnection(Stream stream)
        {
            var connection = new Connection(this, stream);
            lock (_state)
            {
                if (_stopped) { Dispose(stream); return; }
                _connection = connection;
                _e3d = null;
                _sent = null;
            }
            try
            {
                connection.Start();

                RegisterMessage register = BuildRegister();
                lock (_state)
                {
                    // First message of the connection: the queue is empty until it is in.
                    if (!Send(connection, register, Kind.Register)) return;
                    _e3d = new SessionState { Module = register.Module, Mdb = register.Mdb, Writable = register.Writable };
                    _sent = new Snapshot
                    {
                        Module = register.Module, Mdb = register.Mdb, Writable = register.Writable,
                        Enabled = register.Enabled, Port = register.Port, BaseUrl = register.BaseUrl, Token = register.Token,
                    };
                }
                Interlocked.Increment(ref _registrations);
                Note("Registered with the Nexus Manager: session " + _sessionId + (register.Enabled
                    ? ", port " + register.Port : ", Nexus off"));
                SendUpdateIfChanged(false);   // the listener may have started or stopped while register was built

                var waits = new WaitHandle[] { _stopEvent, connection.Disconnected, _refreshNow };
                var clock = Stopwatch.StartNew();
                long nextHeartbeat = _options.HeartbeatMs;
                while (true)
                {
                    int timeout = (int)Math.Max(0, nextHeartbeat - clock.ElapsedMilliseconds);
                    int signalled = WaitHandle.WaitAny(waits, timeout);
                    if (signalled == 0 || signalled == 1) break;
                    if (signalled == WaitHandle.WaitTimeout)
                    {
                        nextHeartbeat = clock.ElapsedMilliseconds + _options.HeartbeatMs;
                        if (!Send(connection, new HeartbeatMessage { SessionId = _sessionId }, Kind.Heartbeat)) break;
                    }
                    SendUpdateIfChanged(false);
                    StartRefresh();
                }
            }
            catch (Exception ex) { Log(ex); }
            finally
            {
                bool stopped;
                lock (_state)
                {
                    if (ReferenceEquals(_connection, connection)) _connection = null;
                    stopped = _stopped;
                }
                connection.Close();
                Dispose(stream);   // also ends a write or a read still pending on it
                if (!stopped) Note("Disconnected from the Nexus Manager; retrying every " + _options.ReconnectMs / 1000.0 + " s");
            }
        }

        // Never null: a failed build still registers, with the fields it could not read left null.
        RegisterMessage BuildRegister()
        {
            try
            {
                RegisterMessage register = _options.BuildRegister();
                if (register != null) return register;
            }
            catch (Exception ex) { Log(ex); }
            return new RegisterMessage { SessionId = _sessionId };
        }

        void StartRefresh()
        {
            Func<SessionState> read = _options.ReadState;
            if (read == null) return;
            if (Interlocked.CompareExchange(ref _refreshing, 1, 0) != 0) return;   // the previous read is still running
            try
            {
                Task.Run(() =>
                {
                    try
                    {
                        SessionState state = read();
                        if (state == null) return;
                        lock (_state)
                        {
                            if (_e3d == null) return;   // not registered on this connection (yet)
                            _e3d = state;
                        }
                        SendUpdateIfChanged(false);
                    }
                    catch (Exception ex) { Note("Nexus Manager: session state not read (" + ex.Message + ")"); }
                    finally { Volatile.Write(ref _refreshing, 0); }
                });
            }
            catch (Exception ex)
            {
                Volatile.Write(ref _refreshing, 0);
                Log(ex);
            }
        }

        // Queues `update` with the whole current state when it differs from what was last sent. While commands are
        // queued or running only the command worker sends it (after the `result`), so the Manager always sees the
        // result first.
        void SendUpdateIfChanged(bool fromCommand)
        {
            try
            {
                LocalState local = ReadLocal();
                lock (_state)
                {
                    Connection connection = _connection;
                    if (connection == null) return;
                    if (!fromCommand && connection.CommandsPending > 0) return;
                    if (_e3d == null || _sent == null) return;
                    Snapshot now = new Snapshot { Module = _e3d.Module, Mdb = _e3d.Mdb, Writable = _e3d.Writable };
                    if (local != null)
                    {
                        now.Writable = local.Writable;
                        now.Enabled = local.Enabled;
                        now.Port = local.Enabled ? local.Port : null;
                        now.BaseUrl = local.Enabled ? local.BaseUrl : null;
                        now.Token = local.Enabled ? local.Token : null;
                    }
                    else
                    {
                        now.Enabled = _sent.Enabled;
                        now.Port = _sent.Port;
                        now.BaseUrl = _sent.BaseUrl;
                        now.Token = _sent.Token;
                    }
                    if (now.SameAs(_sent)) return;
                    if (Send(connection, new UpdateMessage
                    {
                        SessionId = _sessionId,
                        Module = now.Module,
                        Mdb = now.Mdb,
                        Writable = now.Writable,
                        Enabled = now.Enabled,
                        Port = now.Port,
                        BaseUrl = now.BaseUrl,
                        Token = now.Token,
                    }, Kind.Normal))
                    {
                        _sent = now;
                    }
                }
            }
            catch (Exception ex) { Log(ex); }
        }

        LocalState ReadLocal()
        {
            Func<LocalState> read = _options.ReadLocal;
            if (read == null) return null;
            try { return read(); }
            catch (Exception ex)
            {
                Note("Nexus Manager: listener state not read (" + ex.Message + ")");
                return null;
            }
        }

        // A `command` from the Manager, on the connection's command worker (one at a time, in arrival order): run it
        // (at most CommandTimeoutMs), queue the `result`, then the `update` if the state changed. Never throws.
        void RunCommand(Connection connection, PendingCommand pending)
        {
            CommandMessage command = pending.Command;
            ResultMessage result = pending.Answer;
            try
            {
                if (result == null) result = Execute(command);
            }
            catch (Exception ex)
            {
                result = new ResultMessage { Ok = false, Message = ex.Message };
            }
            try
            {
                if (result == null) result = new ResultMessage { Ok = false, Message = "no result" };
                result.Id = command.Id;
                if (!result.Ok && pending.Answer == null) Note("Nexus Manager command " + command.Command + " failed: " + result.Message);
                Send(connection, result, Kind.Normal);
            }
            catch (Exception ex) { Log(ex); }
            finally
            {
                connection.CommandDone();
                if (pending.Answer == null) Interlocked.Increment(ref _commandsHandled);
            }
            if (pending.Answer == null) SendUpdateIfChanged(true);
        }

        ResultMessage Execute(CommandMessage command)
        {
            Func<CommandMessage, ResultMessage> handler = _options.HandleCommand;
            if (handler == null)
                return new ResultMessage { Ok = false, Message = "this add-in does not accept commands" };
            Task<ResultMessage> run = Task.Run(() => handler(command));
            try
            {
                if (!run.Wait(Math.Max(0, _options.CommandTimeoutMs)))
                {
                    // Observed later so a late failure is not an unobserved task exception.
                    run.ContinueWith(t => { var ignored = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                    return new ResultMessage { Ok = false, Message = ManagerCommandHandler.TimeoutMessage };
                }
                return run.Result;
            }
            catch (AggregateException ex)
            {
                Exception inner = ex.GetBaseException();
                return new ResultMessage { Ok = false, Message = inner.Message };
            }
        }

        enum Kind { Normal, Register, Heartbeat }

        // Queues a message on a connection; never waits for the pipe. register: allowed before registration (and
        // marks it queued); everything else needs the register queued first (so it is written after it). False when
        // the client stopped or the connection is no longer the live one.
        bool Send(Connection connection, ManagerMessage message, Kind kind)
        {
            string line = Serialize(message);
            lock (_state)
            {
                if (_stopped || connection == null || !ReferenceEquals(_connection, connection)) return false;
                if (kind != Kind.Register && !connection.RegisterQueued) return false;
                return connection.Post(line, kind);
            }
        }

        public static string Serialize(ManagerMessage message)
        {
            return JsonConvert.SerializeObject(message, Wire);
        }

        void HandleLine(Connection connection, string line)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(line)) return;
                JObject message = JObject.Parse(line);
                string type = (string)message["type"];
                if (type == ManagerMessageTypes.Error)
                {
                    LastManagerError = (string)message["message"];
                    NexusLogger.Info("Nexus Manager error: " + LastManagerError);
                }
                else if (type == ManagerMessageTypes.Command)
                {
                    var pending = new PendingCommand();
                    try { pending.Command = message.ToObject<CommandMessage>(JsonSerializer.Create(Wire)); }
                    catch (Exception ex)
                    {
                        // Answered in turn, after the commands queued before it.
                        pending.Command = new CommandMessage { Id = SafeString(message["id"]) };
                        pending.Answer = new ResultMessage { Ok = false, Message = "unreadable command (" + ex.Message + ")" };
                    }
                    if (pending.Command == null) pending.Command = new CommandMessage();
                    connection.EnqueueCommand(pending);
                }
            }
            catch (Exception ex) { Note("Nexus Manager sent an unreadable line (" + ex.Message + ")"); }
        }

        static string SafeString(JToken token)
        {
            try { return token == null || token.Type == JTokenType.Null ? null : token.ToString(); }
            catch { return null; }
        }

        // Logs a state change once (not every 10 s while the Manager is absent).
        void Note(string text)
        {
            try
            {
                if (text == Volatile.Read(ref _lastNote)) return;
                Volatile.Write(ref _lastNote, text);
                NexusLogger.Info(text);
            }
            catch { }
        }

        static void Log(Exception ex)
        {
            try { NexusLogger.Error(ex); } catch { }
        }

        static void Dispose(Stream stream)
        {
            try { stream.Dispose(); } catch { }
        }

        sealed class PendingCommand
        {
            public CommandMessage Command;
            public ResultMessage Answer;   // set: answer this without running anything (unreadable command)
        }

        // One pipe connection. Three threads of its own, so no caller ever waits on the pipe:
        // - the writer owns every Stream.Write: Post only queues a line (in order) and returns;
        // - the reader keeps reading the Manager's lines while commands run (a Windows pipe write completes only when
        //   the other side reads, so a reader that stops makes the Manager's next write wait forever);
        // - the command worker runs the commands one at a time, in arrival order.
        // A failed write, a closed pipe or a queue the Manager never drains ends the connection (Disconnected); the
        // client then reconnects and registers again, which sends the whole state.
        sealed class Connection
        {
            readonly ManagerClient _client;
            readonly Stream _stream;
            readonly object _gate = new object();   // guards everything below; never held during I/O
            readonly Queue<string> _out = new Queue<string>();
            readonly Queue<bool> _outIsRegister = new Queue<bool>();
            readonly Queue<PendingCommand> _commands = new Queue<PendingCommand>();
            bool _writing;
            bool _last;     // bye queued: nothing more is accepted
            bool _closed;
            bool _droppedNoted;
            int _commandsPending;   // queued or running
            volatile bool _registerQueued;
            volatile bool _registerWritten;

            public readonly ManualResetEvent Disconnected = new ManualResetEvent(false);

            public Connection(ManagerClient client, Stream stream)
            {
                _client = client;
                _stream = stream;
            }

            public bool RegisterQueued { get { return _registerQueued; } }
            public bool RegisterWritten { get { return _registerWritten; } }
            public bool IsClosed { get { lock (_gate) return _closed; } }
            public int CommandsPending { get { lock (_gate) return _commandsPending; } }

            public void Start()
            {
                new Thread(WriteLoop) { IsBackground = true, Name = "Nexus Manager writer" }.Start();
                new Thread(CommandLoop) { IsBackground = true, Name = "Nexus Manager commands" }.Start();
                StartReader();
            }

            int Limit { get { return Math.Max(1, _client._options.MaxQueued); } }

            // Queues one line; false when the connection is closed (or closes now because the Manager stopped
            // reading). Heartbeats are dropped first once Limit lines wait; past four times Limit the connection ends.
            public bool Post(string line, Kind kind)
            {
                bool noteDrop = false, overflow = false;
                lock (_gate)
                {
                    if (_closed || _last) return false;
                    int queued = _out.Count;
                    if (kind == Kind.Heartbeat && queued >= Limit)
                    {
                        Interlocked.Increment(ref _client._dropped);
                        noteDrop = !_droppedNoted;
                        _droppedNoted = true;
                    }
                    else if (queued >= 4 * Limit)
                    {
                        overflow = true;
                    }
                    else
                    {
                        _out.Enqueue(line);
                        _outIsRegister.Enqueue(kind == Kind.Register);
                        if (kind == Kind.Register) _registerQueued = true;
                        Monitor.PulseAll(_gate);
                        return true;
                    }
                }
                if (noteDrop)
                {
                    _client.Note("Nexus Manager is not reading the pipe: heartbeats are dropped until it does");
                    return true;   // a dropped heartbeat is not a failure: the connection is alive
                }
                if (overflow)
                {
                    Interlocked.Increment(ref _client._dropped);
                    _client.Note("Nexus Manager has not read " + 4 * Limit + " messages; reconnecting");
                    Close();
                    return false;
                }
                return true;
            }

            // The last line (bye): queued after everything else; nothing is accepted after it.
            public bool PostLast(string line)
            {
                lock (_gate)
                {
                    if (_closed || _last) return false;
                    _out.Enqueue(line);
                    _outIsRegister.Enqueue(false);
                    _last = true;
                    Monitor.PulseAll(_gate);
                    return true;
                }
            }

            // Waits at most ms for every queued line to be written. Never holds _gate while waiting.
            public bool WaitFlushed(int ms)
            {
                var clock = Stopwatch.StartNew();
                lock (_gate)
                {
                    while ((_out.Count > 0 || _writing) && !_closed)
                    {
                        int left = ms - (int)clock.ElapsedMilliseconds;
                        if (left <= 0) return false;
                        Monitor.Wait(_gate, left);
                    }
                    return _out.Count == 0 && !_writing;
                }
            }

            public void EnqueueCommand(PendingCommand command)
            {
                lock (_gate)
                {
                    if (_closed) return;
                    _commands.Enqueue(command);
                    _commandsPending++;
                    Monitor.PulseAll(_gate);
                }
            }

            public void CommandDone()
            {
                lock (_gate) { if (_commandsPending > 0) _commandsPending--; }
            }

            public void Close()
            {
                lock (_gate)
                {
                    if (_closed) return;
                    _closed = true;
                    _out.Clear();
                    _outIsRegister.Clear();
                    _commandsPending = 0;
                    _commands.Clear();   // commands not started are not run: the Manager sees the connection lost
                    Monitor.PulseAll(_gate);
                }
                try { Disconnected.Set(); } catch (ObjectDisposedException) { }
            }

            void WriteLoop()
            {
                try
                {
                    while (true)
                    {
                        string line;
                        bool register;
                        lock (_gate)
                        {
                            _writing = false;
                            Monitor.PulseAll(_gate);   // WaitFlushed
                            while (_out.Count == 0 && !_closed) Monitor.Wait(_gate);
                            if (_closed) return;
                            line = _out.Dequeue();
                            register = _outIsRegister.Dequeue();
                            _writing = true;
                        }
                        try
                        {
                            byte[] bytes = Utf8NoBom.GetBytes(line + "\n");
                            _stream.Write(bytes, 0, bytes.Length);
                            _stream.Flush();
                        }
                        catch (Exception ex)
                        {
                            if (!IsClosed)
                                _client.Note("Nexus Manager pipe write failed (" + ex.GetType().Name + ": " + ex.Message + ")");
                            Close();
                            return;
                        }
                        if (register) _registerWritten = true;
                    }
                }
                catch (Exception ex) { Log(ex); Close(); }
                finally
                {
                    lock (_gate) { _writing = false; Monitor.PulseAll(_gate); }
                }
            }

            void CommandLoop()
            {
                try
                {
                    while (true)
                    {
                        PendingCommand next;
                        lock (_gate)
                        {
                            while (_commands.Count == 0 && !_closed) Monitor.Wait(_gate);
                            if (_closed) return;
                            next = _commands.Dequeue();
                        }
                        _client.RunCommand(this, next);
                    }
                }
                catch (Exception ex) { Log(ex); }
            }

            // Reads the Manager's lines (ack, error, command) until the pipe closes, then ends the connection. The pipe
            // is opened for asynchronous I/O (see DefaultConnector), so this pending read does not hold up the writes.
            // A line is only parsed and queued here: nothing on this path waits for a command or for the pipe.
            void StartReader()
            {
                Task.Run(async () =>
                {
                    var buffer = new byte[4096];
                    var line = new MemoryStream();
                    try
                    {
                        while (true)
                        {
                            int read = await _stream.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
                            if (read <= 0) break;
                            for (int i = 0; i < read; i++)
                            {
                                if (buffer[i] == (byte)'\n')
                                {
                                    _client.HandleLine(this, Utf8NoBom.GetString(line.ToArray()));
                                    line.SetLength(0);
                                }
                                else if (line.Length < 1024 * 1024)
                                {
                                    line.WriteByte(buffer[i]);
                                }
                            }
                        }
                    }
                    catch (Exception) { /* closed under us: same as end of stream */ }
                    finally { Close(); }
                });
            }
        }

        // ---- Pure helpers ------------------------------------------------------------------------------------

        public static string PipeNameFrom(Func<string, string> environment)
        {
            string name = environment(ManagerProtocol.PipeNameVariable);
            return string.IsNullOrWhiteSpace(name) ? ManagerProtocol.DefaultPipeName : name.Trim();
        }

        // Whether a Manager is listening on the pipe right now, without connecting to it (a connection would be a
        // client the Manager has to drop) and without blocking.
        public static bool PipeExists(string name)
        {
            try
            {
                if (Environment.OSVersion.Platform == PlatformID.Win32NT)
                {
                    // Listing \\.\pipe\ does not open any pipe (File.Exists may: it queries the pipe itself).
                    foreach (string path in Directory.GetFiles(@"\\.\pipe\"))
                    {
                        if (string.Equals(Path.GetFileName(path), name, StringComparison.OrdinalIgnoreCase)) return true;
                    }
                    return false;
                }
                // .NET on Unix: a domain socket in the temp folder.
                return File.Exists(Path.Combine(Path.GetTempPath(), "CoreFxPipe_" + name));
            }
            catch
            {
                return false;
            }
        }

        public static Func<Stream> DefaultConnector(string pipeName, int timeoutMs)
        {
            return () =>
            {
                // Asynchronous: on Windows a synchronous pipe handle serialises I/O, so the reader's pending read
                // would block every heartbeat written after it.
                var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                try
                {
                    pipe.Connect(timeoutMs);
                    return pipe;
                }
                catch
                {
                    pipe.Dispose();
                    throw;
                }
            };
        }

        // The register message. readInfo is SessionService.Info in production (it goes through AvevaGate); when it
        // fails the session still registers, with project/mdb/module/user/e3dVersion null. prefix: the address the
        // HTTP listener is bound to, or null while it is off (enabled false; port, baseUrl and token null).
        public static RegisterMessage BuildRegister(string sessionId, Func<SessionInfo> readInfo,
            Func<string, string> environment, int pid, string prefix, bool graphical, Func<bool> isWritable,
            string addinVersion)
        {
            SessionInfo info = null;
            try { info = readInfo(); }
            catch (Exception ex) { Log(ex); }

            bool writable = false;
            try { writable = info != null ? !info.ReadOnly : isWritable(); }
            catch (Exception ex) { Log(ex); }

            LocalState listener = ListenerState(prefix, environment, writable);

            return new RegisterMessage
            {
                SessionId = sessionId,
                LaunchId = EmptyToNull(environment(ManagerProtocol.LaunchIdVariable)),
                Pid = pid,
                Enabled = listener.Enabled,
                Port = listener.Port,
                BaseUrl = listener.BaseUrl,
                Token = listener.Token,
                Project = info == null ? null : info.Project,
                Mdb = info == null ? null : info.Mdb,
                Module = info == null ? null : info.Module,
                User = info == null ? null : info.User,
                E3dVersion = info == null ? null : info.E3dVersion,
                Graphical = graphical,
                Writable = writable,
                AddinVersion = addinVersion,
            };
        }

        // Listener fields for a prefix (null: off, every address field null).
        public static LocalState ListenerState(string prefix, Func<string, string> environment, bool writable)
        {
            var state = new LocalState { Writable = writable };
            if (prefix == null) return state;
            state.Enabled = true;
            try { state.Port = RequestGuards.PortOfPrefix(prefix); }
            catch (Exception ex) { Log(ex); }
            state.BaseUrl = PortSelection.BaseUrlOf(prefix);
            try { state.Token = EmptyToNull(environment("NEXUS_TOKEN")); }
            catch (Exception ex) { Log(ex); }
            return state;
        }

        static string EmptyToNull(string value)
        {
            return string.IsNullOrEmpty(value) ? null : value;
        }

        // ---- The process-wide client of this add-in -------------------------------------------------------------
        //
        // One client and one session id per add-in load (protocol v2). StartPresence starts it when E3D loads the
        // add-in; HostConfig.Start / Stop report the listener through ListenerStarted / ListenerStopped, which send an
        // `update`. Without presence (NEXUS_AUTOSTART=0, or a host that never called StartPresence) the listener
        // start creates the client and its stop sends bye, as in phase 1.

        static readonly object CurrentLock = new object();
        static ManagerClient _current;
        static bool _presence;
        static string _processSessionId;
        static string _listenerPrefix;   // null while the HTTP listener is off
        static bool _listenerGraphical;
        static SynchronizationContext _uiContext;

        public static ManagerClient Current { get { return Volatile.Read(ref _current); } }

        // The UI context captured at add-in load (graphical session), or null.
        public static SynchronizationContext UiContext { get { return Volatile.Read(ref _uiContext); } }

        // The prefix reported to the Manager while the listener runs, else null.
        public static string ListenerPrefix { get { return Volatile.Read(ref _listenerPrefix); } }

        public static string ProcessSessionId
        {
            get
            {
                lock (CurrentLock)
                {
                    if (_processSessionId == null) _processSessionId = Guid.NewGuid().ToString();
                    return _processSessionId;
                }
            }
        }

        // Called when E3D loads the add-in (unless NEXUS_AUTOSTART=0). ui: the context captured on E3D's interface
        // thread (null when headless). Never throws.
        public static void StartPresence(SynchronizationContext ui, string addinVersion,
            Func<CommandMessage, ResultMessage> handleCommand)
        {
            try
            {
                Volatile.Write(ref _uiContext, ui);
                lock (CurrentLock)
                {
                    _presence = true;
                    if (_current != null)
                    {
                        _current._options.HandleCommand = handleCommand;
                        return;
                    }
                    StartClient(addinVersion, handleCommand);
                }
            }
            catch (Exception ex) { Log(ex); }
        }

        // Called by HostConfig.Start() once the listener runs (prefix: the address really bound). Sends an
        // `update` (presence) or starts the client (no presence). Never throws.
        public static void ListenerStarted(string prefix, bool graphical, string addinVersion)
        {
            try
            {
                Volatile.Write(ref _listenerGraphical, graphical);
                Volatile.Write(ref _listenerPrefix, prefix);
                ManagerClient client;
                lock (CurrentLock)
                {
                    client = _current;
                    if (client == null)
                    {
                        StartClient(addinVersion, null);
                        return;
                    }
                }
                client.RequestRefresh();
            }
            catch (Exception ex) { Log(ex); }
        }

        // Phase-1 name of ListenerStarted.
        public static void StartForHost(string prefix, bool graphical, string addinVersion)
        {
            ListenerStarted(prefix, graphical, addinVersion);
        }

        // Called by HostConfig.Stop() before the listener stops: without presence, bye now (phase 1). Never throws.
        public static void ListenerStopping()
        {
            try
            {
                bool presence;
                lock (CurrentLock) presence = _presence;
                if (!presence) StopCurrent();
            }
            catch (Exception ex) { Log(ex); }
        }

        // Called by HostConfig.Stop() once the listener stopped: `update` with enabled false. Never throws.
        public static void ListenerStopped()
        {
            try
            {
                Volatile.Write(ref _listenerPrefix, null);
                ManagerClient client = Current;
                if (client != null) client.RequestRefresh();
            }
            catch (Exception ex) { Log(ex); }
        }

        // Caller holds CurrentLock.
        static void StartClient(string addinVersion, Func<CommandMessage, ResultMessage> handleCommand)
        {
            Func<string, string> environment = Environment.GetEnvironmentVariable;
            string sessionId = _processSessionId ?? (_processSessionId = Guid.NewGuid().ToString());
            int pid = Process.GetCurrentProcess().Id;
            var client = new ManagerClient(sessionId, new Options
            {
                Connect = DefaultConnector(PipeNameFrom(environment), 1000),
                BuildRegister = () => BuildRegister(sessionId, () => new SessionService().Info(), environment,
                    pid, ListenerPrefix, IsGraphical(), () => !ReadOnlyMode.IsOn, addinVersion),
                ReadState = ReadHostState,
                ReadLocal = () => ListenerState(ListenerPrefix, environment, !ReadOnlyMode.IsOn),
                HandleCommand = handleCommand,
            });
            Volatile.Write(ref _current, client);
            client.Start();
        }

        static bool IsGraphical()
        {
            return UiContext != null || Volatile.Read(ref _listenerGraphical) || AvevaGate.Mode == "ui-thread";
        }

        // Called when the add-in unloads (and by ListenerStopping without presence): bye, then stop. Never throws.
        public static void StopCurrent()
        {
            try
            {
                ManagerClient client;
                lock (CurrentLock)
                {
                    client = _current;
                    Volatile.Write(ref _current, null);
                    _presence = false;
                }
                if (client != null) client.Stop();
            }
            catch (Exception ex) { Log(ex); }
        }

        // Skips the read while the gate is busy or stuck: a heartbeat-driven read must not queue behind real work.
        static SessionState ReadHostState()
        {
            GateState gate = AvevaGate.State();
            if (gate.Busy || gate.Stuck) return null;
            SessionInfo info = new SessionService().Info();
            return new SessionState { Module = info.Module, Mdb = info.Mdb, Writable = !info.ReadOnly };
        }
    }
}
