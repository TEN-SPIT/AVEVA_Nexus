using System.Text;
using System.Text.RegularExpressions;
using Nexus.Manager.Config;

namespace Nexus.Manager.Launch;

/// <summary>What to launch, after the config and the request were combined (mdb and module overrides applied).</summary>
public sealed record LaunchSpec
{
    public required ProjectConfig Project { get; init; }
    public required string Module { get; init; }
    public required string? Mdb { get; init; }
    public required bool Graphical { get; init; }
    public required string LaunchId { get; init; }
    public required string PipeName { get; init; }

    /// <summary>The add-in DLL path without extension, as PML <c>import</c> takes it.</summary>
    public required string AddinImportPath { get; init; }

    /// <summary>This launch's own folder (macro, stdout.log).</summary>
    public required string RunDirectory { get; init; }

    public required LaunchLogin Login { get; init; }
}

/// <summary>
/// Builds the mon.exe command line of launcher/Start-Nexus.ps1 (TTY) and launcher/Start-E3D-GUI-Writable.ps1
/// (graphical), for Win32_Process.Create. A WMI-created process does not inherit the caller's environment, so the
/// variables are set by <c>cmd /c set NAME=value&amp;&amp; ...</c> on the same line, as the scripts do. Every value
/// that goes on the line is checked and refused when cmd or PML would interpret it; nothing is escaped.
/// </summary>
public static class LaunchCommandBuilder
{
    public const string MacroName = "session.pmlmac";
    public const string LogName = "stdout.log";

    private static readonly Regex Word = new("^[A-Za-z0-9_-]+$");
    private static readonly Regex Mdb = new("^/?[A-Za-z0-9_./-]+$");
    private static readonly Regex Pipe = new("^[A-Za-z0-9_.-]+$");
    private static readonly Regex Guid = new("^[A-Fa-f0-9-]{32,36}$");

    /// <summary>Characters refused in a path on the command line (quoted there: only these would still be interpreted).</summary>
    private const string PathForbidden = "\"%\r\n\t";

    public static LaunchCommand Build(LaunchSpec spec)
    {
        var p = spec.Project;
        var product = CheckWord(p.Product, "product");
        var module3d = string.IsNullOrWhiteSpace(p.Module3d) ? null : CheckWord(p.Module3d, "module3d");
        var module = CheckWord(spec.Module, "module");
        var project = CheckWord(p.Project, "project");
        var mdb = string.IsNullOrWhiteSpace(spec.Mdb) ? null : Check(Mdb, spec.Mdb.Trim(), "mdb");
        var mon = CheckPath(p.Mon, "mon", "set it with `nexus project add ... --mon <path to mon.exe>`");
        var init = CheckPath(p.Init, "init", "set it with `nexus project add ... --init <path to the project init file>`");
        var runDirectory = CheckPath(spec.RunDirectory, "run directory");
        if (runDirectory.Contains(' '))
            throw new LaunchException($"The run folder '{runDirectory}' has a space: E3D takes the macro path on its " +
                "command line. Choose another with `nexus config set rundir <folder without spaces>`.");
        var addin = CheckPath(spec.AddinImportPath, "add-in");
        if (addin.Contains('\''))
            throw new LaunchException($"The add-in path '{addin}' has a ' (it goes into a PML string).");
        Check(Pipe, spec.PipeName, "pipe name");
        Check(Guid, spec.LaunchId, "launch id");
        if (LaunchLogin.Problem(spec.Login.User, spec.Login.Password) is { } problem)
            throw new LaunchException(problem + " E3D was not started.");

        var macroPath = Join(runDirectory, MacroName);
        var logPath = spec.Graphical ? null : Join(runDirectory, LogName);

        // Variables for the E3D process. NEXUS_READONLY=1: every launched session starts read-only; only the person
        // switches it to edit, in the Manager window.
        var env = new StringBuilder();
        if (!spec.Graphical)
            env.Append($"set PDMS_CONSOLE_IDENTIFIER=nx{spec.LaunchId.Replace("-", "")[..8]}.&& ");
        env.Append($"set NEXUS_LAUNCH_ID={spec.LaunchId}&& ");
        env.Append($"set NEXUS_MANAGER_PIPE={spec.PipeName}&& ");
        env.Append("set NEXUS_READONLY=1&& ");

        string Line(string login)
        {
            var args = new List<string?> { product, module3d, "init", Quote(init) };
            if (!spec.Graphical)
                args.Add("TTY");
            args.AddRange([project, login, mdb, "$M/" + macroPath]);
            var monArgs = string.Join(' ', args.Where(a => !string.IsNullOrEmpty(a)));
            return spec.Graphical
                ? $"cmd /c {env}{Quote(mon)} {monArgs}"
                : $"cmd /c cd /d {Quote(runDirectory)} && {env}{Quote(mon)} {monArgs} > {Quote(logPath!)} 2>&1";
        }

        return new LaunchCommand
        {
            CommandLine = Line(spec.Login.Argument),
            Redacted = Line(spec.Login.RedactedArgument),
            WorkingDirectory = spec.Graphical ? DirectoryOf(mon) : runDirectory,
            RunDirectory = runDirectory,
            MacroPath = macroPath,
            MacroText = Macro(module, addin),
            LogPath = logPath,
            Graphical = spec.Graphical,
        };
    }

    /// <summary>
    /// The session macro: enter the module, import the add-in and turn Nexus on (HostConfig.Start with no prefix: the
    /// add-in takes a free port and registers with the Manager, with NEXUS_LAUNCH_ID). Same lines as the scripts.
    /// </summary>
    public static string Macro(string module, string addinImportPath) => string.Join("\r\n",
        module,
        $"import '{addinImportPath}'",
        "handle any",
        "endhandle",
        "using namespace 'AVEVA_Nexus.Config'",
        "!!nexusHost = object HostConfig()",
        "!!nexusHost.Start()",
        "handle any",
        "  $P NEXUS ERROR: Nexus did not start. $!!error.text",
        "endhandle",
        "");

    private static string Quote(string value) => "\"" + value + "\"";

    /// <summary>Joins with the separator the folder already uses (the Manager runs on Windows; tests on Linux).</summary>
    private static string Join(string directory, string name)
    {
        var separator = directory.Contains('\\') ? '\\' : '/';
        return directory.TrimEnd('\\', '/') + separator + name;
    }

    private static string DirectoryOf(string file)
    {
        var cut = file.LastIndexOfAny(['\\', '/']);
        return cut > 0 ? file[..cut] : file;
    }

    private static string CheckWord(string? value, string what) =>
        Check(Word, value?.Trim() ?? throw new LaunchException($"The project has no {what}."), what);

    private static string Check(Regex rule, string value, string what) =>
        rule.IsMatch(value) ? value : throw new LaunchException($"The {what} '{value}' has characters that cannot go on the E3D command line.");

    private static string CheckPath(string? value, string what, string? hint = null)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new LaunchException($"The project has no {what} path" + (hint is null ? "." : $": {hint}."));
        value = value.Trim();
        if (value.IndexOfAny(PathForbidden.ToCharArray()) >= 0)
            throw new LaunchException($"The {what} path '{value}' has a character that cannot go on the command line (\" or %).");
        return value;
    }
}
