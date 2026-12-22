using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Nexus.Manager.Pipes;
using Nexus.Manager.Registry;

namespace Nexus.Manager.Launch;

/// <summary>What <see cref="SessionLauncher.StartAsync"/> got to: the registered session, or how far it went.</summary>
public sealed record LaunchResult(string Status, Session? Session, string Message);

/// <summary>
/// Starts a background (TTY) E3D with Nexus through the runtime's Start-Nexus.ps1, always read-only, and waits until
/// its add-in registers. The login comes from the Windows Credential Manager (or Windows authentication) and reaches
/// the script only through its environment: never a command-line argument of this process, never a log.
/// </summary>
public sealed partial class SessionLauncher(string runtime, PipeNames names)
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(3);

    [GeneratedRegex(@"(?im)^.*(invalid (user|password)|incorrect password|password.{0,30}(incorrect|invalid|wrong)|not a valid user|unknown user).*$")]
    private static partial Regex LoginFailure();

    [GeneratedRegex(@"^/?[A-Za-z0-9_\-]+$")]
    private static partial Regex MdbName();

    /// <param name="list">The live sessions, asked again every second.</param>
    /// <param name="progress">Called every few seconds with the seconds waited.</param>
    /// <summary>
    /// What a person reads once the session registered. E3D stays in the Monitor, without a word on the console, when
    /// the module cannot be entered (seen live: PARAGON on an MDB without catalogue databases): say so.
    /// </summary>
    public static string Describe(RuntimeProject project, Session session, string? mdb)
    {
        var where = $"E3D {project.Project} {session.Mdb ?? mdb ?? project.Mdb}";
        return string.Equals(session.Module, "Monitor", StringComparison.OrdinalIgnoreCase)
               && !string.Equals(project.Module, "MONITOR", StringComparison.OrdinalIgnoreCase)
            ? $"{where} is open in the background, read-only, but it stayed in the Monitor: it could not enter {project.Module} " +
              "(that MDB may not have the databases the module needs). Close it with stop_session and try another MDB."
            : $"{where} is open in the background in {session.Module ?? project.Module}, read-only.";
    }

    public async Task<LaunchResult> StartAsync(string name, string? mdb, Func<CancellationToken, Task<IReadOnlyList<Session>?>> list,
        TimeSpan timeout, Action<int>? progress, CancellationToken ct)
    {
        var project = RuntimeFolder.Project(runtime, name);
        if (mdb is not null)
        {
            mdb = mdb.Trim();
            if (!MdbName().IsMatch(mdb))
                throw new InvalidOperationException($"'{mdb}' is not an MDB name.");
            if (!mdb.StartsWith('/'))
                mdb = "/" + mdb;
        }

        var script = Path.Combine(runtime, "Start-Nexus.ps1");
        if (!File.Exists(script))
            throw new InvalidOperationException($"{script} does not exist.");

        // A project whose init does not define it makes E3D quit after a long wait: say so now.
        var check = LaunchCheck.For(runtime, project);
        if (!check.CanStart)
            throw new InvalidOperationException($"No se puede abrir {project.Name}: {check.Summary}");

        var launchId = Guid.NewGuid().ToString("N");
        var start = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = runtime,
        };
        foreach (var arg in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script,
                     "-Project", project.Name, "-Port", FreePort().ToString(), "-NoWait" })
            start.ArgumentList.Add(arg);
        if (mdb is not null)
        {
            start.ArgumentList.Add("-Mdb");
            start.ArgumentList.Add(mdb);
        }
        start.Environment["NEXUS_LAUNCH_ID"] = launchId;
        start.Environment["NEXUS_MANAGER_PIPE"] = names.Registry;
        start.Environment.Remove("NEXUS_READONLY"); // always read-only: the person switches edit on in the program
        if (project.Auth.Equals("windows", StringComparison.OrdinalIgnoreCase))
        {
            start.Environment["NEXUS_E3D_AUTH"] = "windows";
            start.Environment["NEXUS_E3D_USER"] = project.User ?? Environment.UserName;
        }
        else
        {
            var user = project.User ?? throw new InvalidOperationException($"Project '{project.Name}' has no user in projects.json.");
            var password = CredentialStore.Read(project.Project, user) ?? throw new InvalidOperationException(
                $"No E3D password is stored for {project.Project}/{user}: save it in the Nexus program (or run `nexus login {project.Name}`).");
            start.Environment["NEXUS_E3D_USER"] = user;
            start.Environment["NEXUS_E3D_PASSWORD"] = password;
        }

        // E3D cannot start twice at the same moment (both write the same init log and the second one quits), so
        // launches from every Nexus process on this PC go one after the other: the lock is held until this E3D
        // registers, fails or times out.
        progress?.Invoke(0);
        using var turn = await LaunchLock.AcquireAsync(runtime, timeout, ct);
        var launchedAt = DateTime.UtcNow;
        using (var process = Process.Start(start) ?? throw new InvalidOperationException("powershell.exe did not start."))
        {
            var output = process.StandardOutput.ReadToEndAsync(ct);
            var error = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"Start-Nexus.ps1 failed: {Tail(await error + "\n" + await output)}");
        }

        var log = Path.Combine(runtime, "run", project.Name, launchId, "stdout.log");
        var clock = Stopwatch.StartNew();
        var nextProgress = 5;
        while (clock.Elapsed < timeout)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
            var sessions = await list(ct);
            if (sessions?.FirstOrDefault(s => s.LaunchId == launchId) is { } session)
                return new LaunchResult("started", session, Describe(project, session, mdb));
            if (ReadLoginFailure(log, launchedAt) is { } failure)
                throw new InvalidOperationException(
                    $"E3D refused the login: {failure}. Save the password again in the Nexus program (or `nexus login {project.Name}`).");
            if (clock.Elapsed.TotalSeconds >= nextProgress)
            {
                progress?.Invoke((int)clock.Elapsed.TotalSeconds);
                nextProgress += 5;
            }
        }
        return new LaunchResult("starting", null,
            $"E3D was launched but did not register within {timeout.TotalSeconds:0} s. Check list_sessions shortly; log: {log}");
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try { return ((IPEndPoint)listener.LocalEndpoint).Port; }
        finally { listener.Stop(); }
    }

    private static string? ReadLoginFailure(string log, DateTime since)
    {
        try
        {
            if (!File.Exists(log) || File.GetLastWriteTimeUtc(log) < since.AddSeconds(-2))
                return null;
            using var stream = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var match = LoginFailure().Match(reader.ReadToEnd());
            return match.Success ? match.Value.Trim() : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static string Tail(string text, int lines = 8) =>
        string.Join("\n", text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).TakeLast(lines));
}
