using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Nexus.Manager.Commands;
using Nexus.Manager.Config;
using Nexus.Manager.Credentials;
using Nexus.Manager.Pipes;
using Nexus.Manager.Registry;
using Nexus.Manager.Sessions;

namespace Nexus.Manager.Launch;

/// <summary>
/// Starts and stops E3D sessions for the owner Manager (the Manager window, start_session / stop_session, and
/// `nexus session start|stop` through the control pipe).
///
/// Start: the project's login comes from the credential store (never from the caller), the session macro and the
/// mon.exe command line are built (<see cref="LaunchCommandBuilder"/>), E3D is launched with NEXUS_LAUNCH_ID and
/// NEXUS_READONLY=1, and the launch is "ready" only once a session registers with that launch id, in the requested
/// module and with Nexus on. A session that registers in another module (E3D left in MONITOR), a tree that exits,
/// a refused login, or the timeout stop the launch (its processes only) and fail with the end of stdout.log.
///
/// Stop: only for sessions launched here (or recorded in launches.json by an earlier owner); Nexus is turned off,
/// then the launch's processes are terminated, then the Manager waits for the port to be free and the session gone.
/// </summary>
public sealed class LaunchService(
    ConfigStore config, ICredentialStore credentials, ISessionLauncher launcher, SessionRegistry registry,
    AddInConnections connections, PipeNames names, TimeProvider time, IPortProbe? ports = null,
    LaunchTimings? timings = null, ILogger<LaunchService>? logger = null)
{
    public const string OpenedByPerson = "This E3D was opened by the person; close it in E3D.";
    public const int LogTailLines = 40;

    private readonly IPortProbe ports = ports ?? new TcpPortProbe();
    private readonly LaunchTimings timings = timings ?? new LaunchTimings();
    private readonly ILogger log = logger ?? NullLogger<LaunchService>.Instance;
    private readonly ConcurrentDictionary<string, Launch> launches = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock persistGate = new();
    private LaunchStore? store;

    private sealed class Launch
    {
        public required string LaunchId { get; init; }
        public required string Name { get; init; }
        public required string Project { get; init; }
        public string? Mdb { get; init; }
        public required string Module { get; init; }
        public bool Graphical { get; init; }
        public required DateTimeOffset StartedAt { get; init; }
        public string? LogPath { get; init; }
        public required ILaunchedProcess Process { get; init; }
        public TimeSpan Timeout { get; init; }
        public readonly TaskCompletionSource<LaunchOutcome> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly HashSet<int> Adopted = [];
        public readonly CancellationTokenSource Cancel = new();
        public event Action<LaunchProgress>? Progress;
        public volatile string State = LaunchStates.Starting;
        public volatile string? Message;
        public volatile string? SessionId;
        public volatile string? LogTail;

        /// <summary>Only while starting, to take the password out of the log tail; dropped once the launch is decided.</summary>
        public volatile string? Secret;

        public void Report(LaunchProgress p) => Progress?.Invoke(p);
    }

    /// <summary>The launches this Manager knows (starting, ready, and the last failed or stopped ones), newest first.</summary>
    public IReadOnlyList<LaunchInfo> List() =>
        launches.Values.OrderByDescending(l => l.StartedAt).Select(Info).ToList();

    /// <summary>Whether <paramref name="session"/> was launched by this Manager (so it may be closed from here).</summary>
    public bool IsLaunched(Session session) =>
        session.LaunchId is { } id && launches.TryGetValue(id, out var l) && l.State is LaunchStates.Ready or LaunchStates.Starting;

    /// <summary>Prepares and launches E3D, then waits in the background; returns at once (the window).</summary>
    public LaunchInfo Begin(LaunchRequest request)
    {
        var launch = Prepare(request);
        _ = Task.Run(() => WaitAsync(launch));
        return Info(launch);
    }

    /// <summary>Launches and waits until the session is ready, failed or timed out. The wait goes on if the caller cancels.</summary>
    public async Task<LaunchOutcome> StartAsync(LaunchRequest request, IProgress<LaunchProgress>? progress, CancellationToken ct)
    {
        Launch launch;
        try
        {
            launch = Prepare(request);
        }
        catch (LaunchException e)
        {
            return LaunchOutcome.Fail(e.Message);
        }
        if (progress is not null)
            launch.Progress += progress.Report;
        _ = Task.Run(() => WaitAsync(launch), CancellationToken.None);
        try
        {
            return await launch.Done.Task.WaitAsync(ct);
        }
        finally
        {
            if (progress is not null)
                launch.Progress -= progress.Report;
        }
    }

    private Launch Prepare(LaunchRequest request)
    {
        var loaded = config.Load();
        if (ProjectLookup.Find(loaded, request.Project) is not { } found)
            throw new LaunchException($"Unknown project '{request.Project}'. Configured projects: " +
                (loaded.Projects.Count == 0 ? "none (add one with `nexus project add`)" : string.Join(", ", loaded.Projects.Keys)) + ".");
        var (name, project) = (found.Key, found.Value);
        var module = string.IsNullOrWhiteSpace(request.Module) ? project.Module : request.Module.Trim().ToUpperInvariant();
        var mdb = string.IsNullOrWhiteSpace(request.Mdb) ? project.Mdb : request.Mdb.Trim();
        var login = Login(name, project);
        var addin = AddinLocator.Resolve(loaded);
        var launchId = Guid.NewGuid().ToString();
        var runRoot = RunRoot(loaded);
        var runDirectory = Path.Combine(runRoot, $"{time.GetUtcNow():yyyyMMdd-HHmmss}-{Safe(name)}-{launchId[..8]}");
        var command = LaunchCommandBuilder.Build(new LaunchSpec
        {
            Project = project, Module = module, Mdb = mdb, Graphical = request.Graphical, LaunchId = launchId,
            PipeName = names.Registry, AddinImportPath = addin, RunDirectory = runDirectory, Login = login,
        });
        try
        {
            Directory.CreateDirectory(runDirectory);
            File.WriteAllText(command.MacroPath, command.MacroText, Encoding.ASCII);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new LaunchException($"Cannot write the session macro in {runDirectory}: {e.Message}");
        }
        log.LogInformation("Launching {Name} ({Mode}, module {Module}, mdb {Mdb}, launch {LaunchId}): {Command}",
            name, request.Graphical ? "graphical" : "tty", module, mdb, launchId, command.Redacted);
        var process = launcher.Start(command);
        var timeout = timings.Timeout ?? TimeSpan.FromSeconds(
            loaded.LaunchTimeoutSeconds is > 0 and int s ? s : ManagerConfig.DefaultLaunchTimeoutSeconds);
        var launch = new Launch
        {
            LaunchId = launchId, Name = name, Project = project.Project, Mdb = mdb, Module = module,
            Graphical = request.Graphical, StartedAt = time.GetUtcNow(), LogPath = command.LogPath, Process = process,
            Timeout = timeout, Secret = login.Password,
        };
        launches[launchId] = launch;
        Persist();
        log.LogInformation("Launch {LaunchId}: root pid {Pid}, tracked by {Mechanism}", launchId, process.RootPid, process.Mechanism);
        return launch;
    }

    private LaunchLogin Login(string name, ProjectConfig project)
    {
        if (string.IsNullOrWhiteSpace(project.User))
            throw new LaunchException($"Project '{name}' has no user: set it with `nexus project add {name} ... --user U`.");
        if (ProjectLookup.UsesWindowsAuth(project))
            return new LaunchLogin(project.User.Trim(), null);
        string? password;
        try
        {
            password = credentials.Read(project.Project, project.User);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or PlatformNotSupportedException)
        {
            throw new LaunchException($"Cannot read the stored E3D password ({e.Message}).");
        }
        if (string.IsNullOrEmpty(password))
            throw new LaunchException($"No E3D password is stored for project '{name}' (user {project.User}). The person " +
                $"stores it once with `nexus login set {name}` or in the Manager window (Proyectos > Credenciales); " +
                "never ask for it in the chat.");
        return new LaunchLogin(project.User.Trim(), password);
    }

    private string RunRoot(ManagerConfig loaded) =>
        !string.IsNullOrWhiteSpace(loaded.RunDir)
            ? loaded.RunDir.Trim()
            : Path.Combine(Path.GetDirectoryName(Path.GetFullPath(config.Path))!, "run");

    private static string Safe(string name) => Regex.Replace(name, "[^A-Za-z0-9_-]", "_");

    private async Task WaitAsync(Launch launch)
    {
        var started = time.GetUtcNow();
        var lastProgress = started;
        var lastLogCheck = started;
        try
        {
            while (launch.State == LaunchStates.Starting)
            {
                var now = time.GetUtcNow();
                var mine = registry.Live().Where(s => string.Equals(s.LaunchId, launch.LaunchId, StringComparison.OrdinalIgnoreCase)).ToList();
                foreach (var s in mine)
                    if (launch.Adopted.Add(s.Pid))
                        launch.Process.Adopt(s.Pid);
                launch.Process.Refresh();

                // Nexus on in another module: the session macro ran HostConfig.Start after its module line, so that line
                // did not take (E3D left in MONITOR). Present but off in another module may be the add-in loaded by E3D
                // itself before the macro switched module: keep waiting (the timeout reports it).
                if (mine.FirstOrDefault(s => s.Enabled && s.Module is not null && !ModuleMatches(s.Module, launch.Module)) is { } wrong)
                {
                    await FailAsync(launch, $"E3D registered in module {wrong.Module}, not {launch.Module}: the module was " +
                        "not entered (wrong module name for this project, or a licence or database problem). The launch was stopped.");
                    return;
                }
                if (mine.FirstOrDefault(s => s.Enabled && s.Module is not null) is { } ready)
                {
                    Succeed(launch, ready);
                    return;
                }
                if (launch.Cancel.IsCancellationRequested)
                {
                    await FailAsync(launch, "The launch was cancelled by the person.");
                    return;
                }
                if (mine.Count == 0 && !launch.Process.IsAlive)
                {
                    await FailAsync(launch, "E3D exited before Nexus registered with the Manager.");
                    return;
                }
                if (now - lastLogCheck >= TimeSpan.FromSeconds(2) || timings.Poll < TimeSpan.FromSeconds(1))
                {
                    lastLogCheck = now;
                    if (LoginFailure(launch) is { } refused)
                    {
                        await FailAsync(launch, $"E3D refused the login: {refused}. The stored password may be outdated: " +
                            "the person updates it with `nexus login set` or in the Manager window.");
                        return;
                    }
                }
                if (now - started >= launch.Timeout)
                {
                    await FailAsync(launch, $"No session registered in module {launch.Module} with Nexus on within " +
                        $"{launch.Timeout.TotalSeconds:0} s ({Stage(mine)}). The launch was stopped.");
                    return;
                }
                if (now - lastProgress >= timings.ProgressEvery)
                {
                    lastProgress = now;
                    launch.Report(new LaunchProgress((int)(now - started).TotalSeconds, (int)launch.Timeout.TotalSeconds,
                        $"Waiting for E3D {launch.Name} ({launch.Module}): {Stage(mine)}"));
                }
                await Task.Delay(timings.Poll, time);
            }
        }
        catch (Exception e)
        {
            log.LogError(e, "Launch {LaunchId} failed", launch.LaunchId);
            await FailAsync(launch, $"The launch failed in the Manager: {e.Message}");
        }
    }

    private static string Stage(IReadOnlyList<Session> mine) => mine.Count == 0
        ? "no registration yet"
        : string.Join("; ", mine.Select(s => $"registered in module {s.Module ?? "(not read yet)"}, Nexus {(s.Enabled ? "on" : "off")}"));

    /// <summary>Module names as E3D reports them (-modulename=...), compared ignoring case; Design is also called Model.</summary>
    public static bool ModuleMatches(string reported, string requested)
    {
        static string Canonical(string m) => m.Trim().ToUpperInvariant() switch
        {
            "MODEL" => "DESIGN",
            var other => other,
        };
        return Canonical(reported) == Canonical(requested);
    }

    private void Succeed(Launch launch, Session session)
    {
        if (launch.State != LaunchStates.Starting)
            return;
        launch.SessionId = session.SessionId;
        launch.State = LaunchStates.Ready;
        launch.Message = $"Session {session.SessionId} is ready: {session.Label}, mdb {session.Mdb ?? "?"}, port {session.Port}, read-only.";
        launch.Secret = null;
        Persist();
        log.LogInformation("Launch {LaunchId}: {Message}", launch.LaunchId, launch.Message);
        launch.Done.TrySetResult(new LaunchOutcome(true, launch.Message, Info(launch), session));
    }

    private async Task FailAsync(Launch launch, string reason)
    {
        if (launch.State != LaunchStates.Starting)
            return; // stopped from the window or stop_session meanwhile
        try
        {
            launch.Process.Kill();
        }
        catch (Exception e)
        {
            log.LogWarning("Launch {LaunchId}: stopping its processes failed: {Error}", launch.LaunchId, e.Message);
        }
        await Task.Yield();
        launch.LogTail = Tail(launch);
        launch.Secret = null;
        launch.State = LaunchStates.Failed;
        launch.Message = reason;
        Persist();
        launch.Process.Dispose();
        log.LogWarning("Launch {LaunchId} ({Name}) failed: {Reason}", launch.LaunchId, launch.Name, reason);
        var message = launch.LogTail is { Length: > 0 } tail
            ? $"{reason}\nLast lines of {launch.LogPath}:\n{tail}"
            : launch.Graphical
                ? $"{reason}\nA graphical E3D's output is not captured: look at its window or messages."
                : reason;
        launch.Done.TrySetResult(LaunchOutcome.Fail(message, Info(launch)));
    }

    /// <summary>Stops a launch that is still starting (the window's Cancelar).</summary>
    public bool Cancel(string launchId)
    {
        if (!launches.TryGetValue(launchId, out var launch) || launch.State != LaunchStates.Starting)
            return false;
        launch.Cancel.Cancel();
        return true;
    }

    /// <summary>
    /// Closes a session this Manager launched: Nexus off, its processes terminated, then waits for the port to be free
    /// and the session gone. Refuses any other session (the person's own E3D is closed in E3D).
    /// </summary>
    public async Task<StopOutcome> StopAsync(string sessionKey, CancellationToken ct)
    {
        Session session;
        try
        {
            session = SessionSelector.Find(registry.Live(), sessionKey.Trim());
        }
        catch (ModelContextProtocol.McpException e)
        {
            return new StopOutcome(false, e.Message);
        }
        if (session.LaunchId is null)
            return new StopOutcome(false, OpenedByPerson);
        if (!launches.TryGetValue(session.LaunchId, out var launch) || launch.State is LaunchStates.Failed or LaunchStates.Stopped)
            return new StopOutcome(false, "This E3D was not launched by this Nexus Manager (no record of its launch is " +
                "left); close it in E3D.");

        log.LogInformation("Stopping launched session {Session} ({Label}, launch {LaunchId})", session.SessionId, session.Label, launch.LaunchId);
        launch.Cancel.Cancel();
        var port = session.Port;
        if (session.Enabled)
        {
            try
            {
                var off = await connections.SendAsync(session.SessionId, CommandNames.Disable, null, ct).WaitAsync(timings.DisableWait, ct);
                if (!off.Ok)
                    log.LogInformation("disable before stop of {Session}: {Message}", session.SessionId, off.Message);
            }
            catch (TimeoutException)
            {
                log.LogInformation("disable before stop of {Session} got no answer; stopping anyway", session.SessionId);
            }
        }
        if (launch.Adopted.Add(session.Pid))
            launch.Process.Adopt(session.Pid);
        launch.Process.Kill();

        var until = time.GetUtcNow() + timings.StopWait;
        bool listed, busy;
        do
        {
            listed = registry.Live().Any(s => s.SessionId == session.SessionId);
            busy = port is { } p && ports.InUse(p);
            if (!listed && !busy)
                break;
            await Task.Delay(timings.Poll, time, ct);
            launch.Process.Kill(); // anything that appeared since (a helper started late)
        }
        while (time.GetUtcNow() < until);

        launch.State = LaunchStates.Stopped;
        launch.Message = "Closed from the Manager.";
        launch.Done.TrySetResult(LaunchOutcome.Fail("The session was closed.", Info(launch)));
        Persist();
        launch.Process.Dispose();
        if (listed || busy)
            return new StopOutcome(false, $"The processes of session {session.SessionId} were terminated, but " +
                (listed ? "the session is still listed" : $"port {port} is still in use") + $" after {timings.StopWait.TotalSeconds:0} s.");
        return new StopOutcome(true, $"Closed session {session.SessionId} ({session.Label}, mdb {session.Mdb ?? "?"}).");
    }

    /// <summary>
    /// Owner only, while it owns the pipe: takes over the launches recorded by an earlier owner, then keeps every
    /// launch's process tree up to date (new helpers, exits) and notices launched E3D that the person closed.
    /// </summary>
    public async Task MaintainAsync(string? storePath, CancellationToken ct)
    {
        try
        {
            storePath ??= Path.Combine(RunRoot(config.Load()), "launches.json");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            log.LogWarning("Cannot read {Config}: launches of earlier Managers are not taken over ({Error})", config.Path, e.Message);
            storePath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(config.Path))!, "run", "launches.json");
        }
        store = new LaunchStore(storePath);
        foreach (var record in store.Load().Where(r => !launches.ContainsKey(r.LaunchId)))
        {
            var process = launcher.Reattach(record.Processes);
            if (!process.IsAlive)
            {
                process.Dispose();
                continue;
            }
            launches[record.LaunchId] = new Launch
            {
                LaunchId = record.LaunchId, Name = record.Name, Project = record.Project, Mdb = record.Mdb,
                Module = record.Module, Graphical = record.Graphical, StartedAt = record.StartedAt,
                LogPath = record.LogPath, Process = process, State = LaunchStates.Ready, SessionId = record.SessionId,
                Message = "Launched by an earlier Nexus Manager.",
            };
            log.LogInformation("Took over launch {LaunchId} ({Name}) from launches.json", record.LaunchId, record.Name);
        }
        Persist();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(timings.Maintain, time, ct);
                var changed = false;
                foreach (var launch in launches.Values.Where(l => l.State == LaunchStates.Ready))
                {
                    var before = launch.Process.Members.Count;
                    launch.Process.Refresh();
                    changed |= launch.Process.Members.Count != before;
                    if (launch.Process.IsAlive || registry.Live().Any(s => s.LaunchId == launch.LaunchId))
                        continue;
                    launch.State = LaunchStates.Stopped;
                    launch.Message = "E3D was closed.";
                    launch.Process.Dispose();
                    changed = true;
                }
                if (changed)
                    Persist();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private void Persist()
    {
        if (store is null)
            return;
        lock (persistGate)
            store.Save(launches.Values
                .Where(l => l.State is LaunchStates.Starting or LaunchStates.Ready)
                .Select(l => new LaunchRecord
                {
                    LaunchId = l.LaunchId, Name = l.Name, Project = l.Project, Mdb = l.Mdb, Module = l.Module,
                    Graphical = l.Graphical, StartedAt = l.StartedAt, LogPath = l.LogPath, SessionId = l.SessionId,
                    Processes = [.. l.Process.Members],
                }));
    }

    private LaunchInfo Info(Launch l) => new()
    {
        LaunchId = l.LaunchId, Name = l.Name, Project = l.Project, Mdb = l.Mdb, Module = l.Module, Graphical = l.Graphical,
        State = l.State, Message = l.Message, SessionId = l.SessionId, StartedAt = l.StartedAt,
        ElapsedSeconds = (int)Math.Max(0, (time.GetUtcNow() - l.StartedAt).TotalSeconds), Mechanism = l.Process.Mechanism,
        LogPath = l.LogPath, LogTail = l.LogTail,
    };

    // What E3D's monitor prints when the login itself is refused (mcp/e3d_launcher.py _LOGIN_FAILURE).
    private static readonly Regex LoginRefused = new(
        @"(?im)^.*(invalid (user|password)|incorrect password|password.{0,30}(incorrect|invalid|wrong)|not a valid user|unknown user).*$");

    private static string? LoginFailure(Launch launch)
    {
        var text = ReadEnd(launch.LogPath, 4000);
        if (text is null)
            return null;
        var match = LoginRefused.Match(text);
        if (!match.Success)
            return null;
        var line = Redact(match.Value.Trim(), launch.Secret);
        return line.Length > 200 ? line[..200] : line;
    }

    private static string? Tail(Launch launch)
    {
        var text = ReadEnd(launch.LogPath, 64 * 1024);
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var lines = text.Replace("\r\n", "\n").TrimEnd().Split('\n');
        return Redact(string.Join('\n', lines.TakeLast(LogTailLines)), launch.Secret);
    }

    /// <summary>The end of a file E3D may still hold open (shared read).</summary>
    private static string? ReadEnd(string? path, int bytes)
    {
        if (path is null)
            return null;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var start = Math.Max(0, stream.Length - bytes);
            stream.Seek(start, SeekOrigin.Begin);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return reader.ReadToEnd();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The password never leaves the Manager, not even if E3D echoed it into its output.</summary>
    public static string Redact(string text, string? secret) =>
        string.IsNullOrEmpty(secret) ? text : text.Replace(secret, "***", StringComparison.Ordinal);
}
