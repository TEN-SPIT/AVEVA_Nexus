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
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AVEVA_Nexus.Integration
{
    // Registers this E3D session with the Nexus Manager over its named pipe (docs/manager/protocol.md): register when
    // connected, heartbeat every 5 s, update when the module, MDB or read-only mode changed, bye on stop. Everything
    // runs on a background thread and nothing here can block or throw into E3D: with no Manager the add-in works as
    // before (HTTP only) and the client retries every 10 s, so a Manager started later still learns about the session.
    //
    // E3D is only read through Options.BuildRegister / Options.ReadState, which production wires to SessionService
    // (so to the provider and AvevaGate, like any request), always from this client's threads, never from E3D's.
    // Heartbeats never wait for E3D: the state is re-read on a separate worker, at most one at a time.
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
            public bool Enabled = true;
            public int Port;
            public string BaseUrl;

            public bool SameAs(SessionState other)
            {
                return other != null && Module == other.Module && Mdb == other.Mdb && Writable == other.Writable
                    && Enabled == other.Enabled && Port == other.Port && BaseUrl == other.BaseUrl;
            }
        }

        public sealed class Options
        {
            // Opens a connection to the Manager; throws (or returns null) when it is not there. Required.
            public Func<Stream> Connect;
            // The register message, built again at each connection, on the client's thread. Required.
            public Func<RegisterMessage> BuildRegister;
            // Current state, read after each heartbeat; null (or a null result) means "skip this time". A null
            // Module or Mdb means "not read now": the last known value stands.
            public Func<SessionState> ReadState;
            // Starts (true) or stops (false) the HTTP listener when the Manager asks; throws when it cannot.
            // Called on a thread-pool thread, one request at a time. Null: such requests are refused.
            public Action<bool> SetEnabled;
            // Read-only (false) or edit (true), when the Manager asks; throws when it cannot. Same threading as
            // SetEnabled. Null: such requests are refused.
            public Action<bool> SetWritable;
            // The part of the state that is known without asking E3D (listener on/off, port, read-only mode). When
            // set, it is reported at once after every switch and heartbeat, even while a slow ReadState is running.
            public Func<SessionState> ReadListener;
            public int HeartbeatMs = ManagerProtocol.HeartbeatSeconds * 1000;
            public int ReconnectMs = ManagerProtocol.ReconnectSeconds * 1000;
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
        readonly object _enabling = new object();
        // Guards _stream, _registered, _last and _thread, and every write. A write to the pipe blocks until the Manager
        // reads it, so _write can be held for as long as the Manager does not read: what must never wait for a stuck
        // pipe (Stop, IsRegistered) reads the volatile fields without taking it.
        readonly object _write = new object();
        volatile Stream _stream;
        volatile bool _registered;
        int _stopped;   // 1 once Stop was called; read with Volatile, set once with Interlocked
        bool Stopped { get { return Volatile.Read(ref _stopped) != 0; } }
        SessionState _last;
        Thread _thread;
        int _refreshing;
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
        public bool IsRegistered { get { return _stream != null && _registered; } }
        public int ConnectAttempts { get { return Volatile.Read(ref _connectAttempts); } }
        public int Registrations { get { return Volatile.Read(ref _registrations); } }
        // Text of the last `error` the Manager sent, for diagnostics.
        public string LastManagerError { get; private set; }

        public void Start()
        {
            try
            {
                lock (_write)
                {
                    if (_thread != null || Stopped) return;
                    _thread = new Thread(Loop) { IsBackground = true, Name = "Nexus Manager client" };
                    _thread.Start();
                }
                ReadOnlyMode.Changed += OnReadOnlyModeChanged;
            }
            catch (Exception ex) { Log(ex); }
        }

        // Sends bye (when registered) and stops. Waits at most waitMs for the bye, so a stuck pipe never holds the
        // caller (E3D's interface thread when PML calls HostConfig.Stop) for longer.
        public void Stop(int waitMs = 1000)
        {
            try
            {
                // Not under _write: a write stuck on a Manager that stopped reading would hold the caller (seen as a
                // hang in the tests). From here no register, heartbeat or update is written (Send checks it).
                if (Interlocked.Exchange(ref _stopped, 1) != 0) return;
                ReadOnlyMode.Changed -= OnReadOnlyModeChanged;
                Task bye = Task.Run(() => SendBye());
                try { bye.Wait(waitMs); } catch (Exception ex) { Log(ex); }
                _stopEvent.Set();   // the loop closes the pipe and ends
            }
            catch (Exception ex) { Log(ex); }
        }

        // Asks for the session state to be re-read now (an `update` follows if it changed).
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

        void RunConnection(Stream stream)
        {
            lock (_write)
            {
                if (Stopped) { Dispose(stream); return; }
                _stream = stream;
                _registered = false;
            }
            var disconnected = new ManualResetEvent(false);
            try
            {
                StartReader(stream, disconnected);

                RegisterMessage register = BuildRegister();
                if (!Send(register, true)) return;
                Interlocked.Increment(ref _registrations);
                lock (_write) _last = new SessionState
                {
                    Module = register.Module, Mdb = register.Mdb, Writable = register.Writable,
                    Enabled = register.Enabled, Port = register.Port, BaseUrl = register.BaseUrl,
                };
                Note("Registered with the Nexus Manager: session " + _sessionId + ", port " + register.Port);

                var waits = new WaitHandle[] { _stopEvent, disconnected, _refreshNow };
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
                        if (!Send(new HeartbeatMessage { SessionId = _sessionId }, false)) break;
                    }
                    StartRefresh();
                }
            }
            catch (Exception ex) { Log(ex); }
            finally
            {
                bool stopped;
                lock (_write)
                {
                    if (ReferenceEquals(_stream, stream)) { _stream = null; _registered = false; }
                    stopped = Stopped;
                }
                Dispose(stream);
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
            ReportListener();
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
                        lock (_write)
                        {
                            if (_last != null)
                            {
                                state.Module = state.Module ?? _last.Module;
                                state.Mdb = state.Mdb ?? _last.Mdb;
                            }
                            if (state.SameAs(_last)) return;
                            if (Send(UpdateOf(state, null), false)) _last = state;
                        }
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

        // Sends the listener's state now if it changed. Module and MDB are the last known ones.
        void ReportListener()
        {
            Func<SessionState> quick = _options.ReadListener;
            if (quick == null) return;
            try
            {
                SessionState state = quick();
                if (state == null) return;
                lock (_write)
                {
                    if (_last == null) return;
                    state.Module = _last.Module;
                    state.Mdb = _last.Mdb;
                    if (state.SameAs(_last)) return;
                    if (Send(UpdateOf(state, null), false)) _last = state;
                }
            }
            catch (Exception ex) { Log(ex); }
        }

        UpdateMessage UpdateOf(SessionState state, string error)
        {
            return new UpdateMessage
            {
                SessionId = _sessionId,
                Module = state.Module,
                Mdb = state.Mdb,
                Writable = state.Writable,
                Enabled = state.Enabled,
                Port = state.Port,
                BaseUrl = state.BaseUrl,
                Error = error,
            };
        }

        // Off the reader thread: starting the listener waits for E3D, and the pipe must keep being read meanwhile.
        void OnSetEnabled(bool enabled)
        {
            OnRequest(_options.SetEnabled, enabled, "this add-in cannot switch Nexus on or off");
        }

        void OnSetWritable(bool writable)
        {
            OnRequest(_options.SetWritable, writable, "this add-in cannot change the edit permission");
        }

        // One request at a time; a failure is reported in an update with its reason.
        void OnRequest(Action<bool> action, bool value, string unsupported)
        {
            Task.Run(() =>
            {
                lock (_enabling)
                {
                    try
                    {
                        if (action == null) throw new InvalidOperationException(unsupported);
                        action(value);
                    }
                    catch (Exception ex)
                    {
                        Log(ex);
                        lock (_write)
                        {
                            if (_last != null) Send(UpdateOf(_last, ex.Message), false);
                        }
                    }
                    RequestRefresh();
                }
            });
        }

        void SendBye()
        {
            lock (_write)
            {
                if (_stream == null || !_registered) return;
                WriteLine(new ByeMessage { SessionId = _sessionId });
                _registered = false;
            }
        }

        // register: allowed before registration (and marks it done); everything else needs a registered pipe.
        bool Send(ManagerMessage message, bool register)
        {
            lock (_write)
            {
                if (Stopped || _stream == null) return false;
                if (!register && !_registered) return false;
                if (!WriteLine(message)) return false;
                if (register) _registered = true;
                return true;
            }
        }

        // Caller holds _write.
        bool WriteLine(ManagerMessage message)
        {
            try
            {
                byte[] bytes = Utf8NoBom.GetBytes(Serialize(message) + "\n");
                _stream.Write(bytes, 0, bytes.Length);
                _stream.Flush();
                return true;
            }
            catch (Exception ex)
            {
                Note("Nexus Manager pipe write failed (" + ex.GetType().Name + ": " + ex.Message + ")");
                return false;
            }
        }

        public static string Serialize(ManagerMessage message)
        {
            return JsonConvert.SerializeObject(message, Wire);
        }

        // Reads the Manager's lines (ack, error) until the pipe closes, then signals `disconnected`. The pipe is
        // opened for asynchronous I/O (see DefaultConnector), so this pending read does not hold up the writes.
        void StartReader(Stream stream, ManualResetEvent disconnected)
        {
            Task.Run(async () =>
            {
                var buffer = new byte[4096];
                var line = new MemoryStream();
                try
                {
                    while (true)
                    {
                        int read = await stream.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
                        if (read <= 0) break;
                        for (int i = 0; i < read; i++)
                        {
                            if (buffer[i] == (byte)'\n')
                            {
                                HandleLine(Utf8NoBom.GetString(line.ToArray()));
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
                finally
                {
                    try { disconnected.Set(); } catch (ObjectDisposedException) { }
                }
            });
        }

        void HandleLine(string line)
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
                else if (type == ManagerMessageTypes.Enable || type == ManagerMessageTypes.Disable)
                {
                    if ((string)message["sessionId"] == _sessionId) OnSetEnabled(type == ManagerMessageTypes.Enable);
                }
                else if (type == ManagerMessageTypes.Access)
                {
                    if ((string)message["sessionId"] == _sessionId) OnSetWritable((bool?)message["writable"] == true);
                }
            }
            catch (Exception ex) { Note("Nexus Manager sent an unreadable line (" + ex.Message + ")"); }
        }

        // Logs a state change once (not every 10 s while the Manager is absent).
        void Note(string text)
        {
            try
            {
                if (text == _lastNote) return;
                _lastNote = text;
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
        // fails the session still registers, with project/mdb/module/user/e3dVersion null.
        public static RegisterMessage BuildRegister(string sessionId, Func<SessionInfo> readInfo,
            Func<string, string> environment, int pid, string prefix, bool graphical, Func<bool> isWritable,
            string addinVersion, bool enabled = true)
        {
            SessionInfo info = null;
            try { info = readInfo(); }
            catch (Exception ex) { Log(ex); }

            bool writable = false;
            try { writable = info != null ? !info.ReadOnly : isWritable(); }
            catch (Exception ex) { Log(ex); }

            int port = 0;
            try { if (enabled) port = RequestGuards.PortOfPrefix(prefix); }
            catch (Exception ex) { Log(ex); }

            return new RegisterMessage
            {
                SessionId = sessionId,
                LaunchId = EmptyToNull(environment(ManagerProtocol.LaunchIdVariable)),
                Pid = pid,
                Port = port,
                BaseUrl = enabled ? PortSelection.BaseUrlOf(prefix) : null,
                Token = EmptyToNull(environment("NEXUS_TOKEN")),
                Project = info == null ? null : info.Project,
                Mdb = info == null ? null : info.Mdb,
                Module = info == null ? null : info.Module,
                User = info == null ? null : info.User,
                E3dVersion = info == null ? null : info.E3dVersion,
                Graphical = graphical,
                Writable = writable,
                AddinVersion = addinVersion,
                Enabled = enabled,
            };
        }

        static string EmptyToNull(string value)
        {
            return string.IsNullOrEmpty(value) ? null : value;
        }

        // ---- The process-wide client ---------------------------------------------------------------------------
        //
        // Resident (the add-in was loaded by E3D, see AVEVA_Nexux_Addin): one client for the life of the process. The
        // session stays registered while the HTTP listener is off, so the Manager can list it and switch Nexus on and
        // off. Not resident (the DLL was only imported by a PML macro): the client lives as long as the listener.

        static readonly object CurrentLock = new object();
        static ManagerClient _current;
        static bool _resident;

        // Address of the running listener, or null when it is off.
        static Func<string> _runningPrefix = () => null;
        static Action<bool> _setEnabled;
        static Action<bool> _setWritable;

        public static ManagerClient Current { get { return Volatile.Read(ref _current); } }

        // Called by HostConfig.Start() once the listener runs, and by the add-in when E3D loads it (resident). A
        // second call only reports the new state (listener on, address). Never throws.
        public static void StartForHost(Func<string> runningPrefix, Action<bool> setEnabled, bool graphical,
            string addinVersion, bool resident = false, Action<bool> setWritable = null)
        {
            try
            {
                lock (CurrentLock)
                {
                    _runningPrefix = runningPrefix;
                    _setEnabled = setEnabled;
                    if (setWritable != null) _setWritable = setWritable;
                    if (resident) _resident = true;
                    if (_current != null) { _current.RequestRefresh(); return; }
                    Func<string, string> environment = Environment.GetEnvironmentVariable;
                    string sessionId = Guid.NewGuid().ToString();
                    int pid = Process.GetCurrentProcess().Id;
                    var client = new ManagerClient(sessionId, new Options
                    {
                        Connect = DefaultConnector(PipeNameFrom(environment), 1000),
                        BuildRegister = () =>
                        {
                            string prefix = _runningPrefix();
                            return BuildRegister(sessionId, () => new SessionService().Info(), environment,
                                pid, prefix, graphical, () => !ReadOnlyMode.IsOn, addinVersion, prefix != null);
                        },
                        ReadState = ReadHostState,
                        ReadListener = ListenerState,
                        SetEnabled = on => _setEnabled(on),
                        SetWritable = w =>
                        {
                            Action<bool> set = _setWritable;
                            if (set == null) throw new InvalidOperationException("this add-in cannot change the edit permission");
                            set(w);
                        },
                    });
                    Volatile.Write(ref _current, client);
                    client.Start();
                }
            }
            catch (Exception ex) { Log(ex); }
        }

        // Called by HostConfig.Stop() after the listener stopped: a resident session stays registered, as off.
        public static void HostStopped()
        {
            bool resident;
            lock (CurrentLock) resident = _resident;
            if (!resident) { StopCurrent(); return; }
            ManagerClient client = Current;
            if (client != null) client.RequestRefresh();
        }

        // The add-in unloads: bye, then stop. Never throws.
        public static void StopCurrent()
        {
            try
            {
                ManagerClient client;
                lock (CurrentLock)
                {
                    client = _current;
                    Volatile.Write(ref _current, null);
                }
                if (client != null) client.Stop();
            }
            catch (Exception ex) { Log(ex); }
        }

        // Does not ask E3D while the gate is busy or stuck (a heartbeat-driven read must not queue behind real work);
        // the listener's state is known without E3D and is always reported.
        // The listener's state is read after E3D, so a slow read never reports a switch made meanwhile as undone.
        static SessionState ReadHostState()
        {
            string module = null, mdb = null;
            GateState gate = AvevaGate.State();
            if (!gate.Busy && !gate.Stuck)
            {
                try
                {
                    SessionInfo info = new SessionService().Info();
                    module = info.Module;
                    mdb = info.Mdb;
                }
                catch (Exception) { /* E3D did not answer now: keep the last module and MDB */ }
            }
            SessionState state = ListenerState();
            state.Module = module;
            state.Mdb = mdb;
            return state;
        }

        // Known without E3D.
        static SessionState ListenerState()
        {
            string prefix = _runningPrefix();
            return new SessionState
            {
                Writable = !ReadOnlyMode.IsOn,
                Enabled = prefix != null,
                Port = prefix == null ? 0 : RequestGuards.PortOfPrefix(prefix),
                BaseUrl = prefix == null ? null : PortSelection.BaseUrlOf(prefix),
            };
        }
    }
}
