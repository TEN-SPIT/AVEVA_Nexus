using System.Diagnostics;
using System.Text.Json;

namespace Nexus.Manager.Launch;

/// <summary>
/// The launch files of the person's own E3D icons (<c>mon.exe PRODUCT MODULE init "file" ...</c> in a .lnk), so a
/// project can be started the way they start it. Only the product, module words, init file and mon.exe path are taken
/// from a command line, and nothing else of it is shown or logged.
/// </summary>
public static class OpenE3dLaunch
{
    /// <summary>The launch settings in one mon.exe command line, or null when it names no init file.</summary>
    public static LaunchSettings? Parse(string commandLine, string monPath)
    {
        var tokens = Split(commandLine);
        var at = tokens.FindIndex(t => t.Equals("init", StringComparison.OrdinalIgnoreCase));
        if (at < 0 || at + 1 >= tokens.Count) return null;
        // tokens[0] is the program itself; the words between it and "init" are product and module.
        var words = tokens.Skip(1).Take(at - 1).ToList();
        return new LaunchSettings(tokens[at + 1], monPath,
            words.Count >= 1 ? words[0] : null, words.Count >= 2 ? words[1] : null);
    }

    /// <summary>Windows command-line splitting: spaces separate, double quotes group.</summary>
    public static List<string> Split(string commandLine)
    {
        var list = new List<string>();
        var current = new System.Text.StringBuilder();
        bool quoted = false, any = false;
        foreach (var c in commandLine)
        {
            if (c == '"') { quoted = !quoted; any = true; continue; }
            if (char.IsWhiteSpace(c) && !quoted)
            {
                if (any) { list.Add(current.ToString()); current.Clear(); any = false; }
                continue;
            }
            current.Append(c);
            any = true;
        }
        if (any) list.Add(current.ToString());
        return list;
    }

    /// <summary>
    /// The icons whose init file defines the project (&lt;CODE&gt;000), best first. An open E3D cannot tell its init file:
    /// once E3D enters a module, mon.exe has left and des.exe runs with "-modswitch" only, so the icon the person
    /// starts that project with is where the init file is read from.
    /// </summary>
    public static IReadOnlyList<Shortcut> ShortcutsFor(string project, IReadOnlyList<Shortcut>? shortcuts = null,
        IReadOnlyDictionary<string, string>? seed = null, Func<string, string?>? read = null)
    {
        var code = project.Trim().ToUpperInvariant();
        return (shortcuts ?? Shortcuts())
            .Where(s => s.Launch.Init is { } init
                        && LaunchCheck.Of(code, s.Launch, seed, read, _ => true).CanStart)
            .OrderByDescending(s => s.Name.Contains(code, StringComparison.OrdinalIgnoreCase))
            .ThenBy(s => s.Name.Contains("copy", StringComparison.OrdinalIgnoreCase) || s.Name.Contains("copia", StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    /// <summary>An E3D icon (.lnk) on the desktop or in the Start menu that runs mon.exe with an init file.</summary>
    public sealed record Shortcut(string Name, LaunchSettings Launch);

    /// <summary>The E3D icons of this user (Windows only), read from the .lnk files.</summary>
    public static IReadOnlyList<Shortcut> Shortcuts()
    {
        if (!OperatingSystem.IsWindows()) return [];
        var output = PowerShell(
            "$sh = New-Object -ComObject WScript.Shell; " +
            "$dirs = [Environment]::GetFolderPath('Desktop'), [Environment]::GetFolderPath('CommonDesktopDirectory'), " +
            "[Environment]::GetFolderPath('Programs'), [Environment]::GetFolderPath('CommonPrograms'); " +
            "@(foreach ($d in $dirs) { if ($d -and (Test-Path $d)) { Get-ChildItem $d -Filter *.lnk -Recurse -Depth 2 -ErrorAction SilentlyContinue | " +
            "ForEach-Object { $l = $sh.CreateShortcut($_.FullName); if ($l.TargetPath -match 'mon\\.exe$') { " +
            "[pscustomobject]@{ Name = $_.BaseName; Target = $l.TargetPath; Arguments = $l.Arguments } } } } }) | ConvertTo-Json -Compress");
        var list = new List<Shortcut>();
        foreach (var item in Items(output))
        {
            if (item.TryGetProperty("Target", out var t) && t.ValueKind == JsonValueKind.String
                && item.TryGetProperty("Name", out var n) && n.ValueKind == JsonValueKind.String)
            {
                var args = item.TryGetProperty("Arguments", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString()! : "";
                if (Parse("\"" + t.GetString() + "\" " + args, t.GetString()!) is { } launch)
                    list.Add(new Shortcut(n.GetString()!, launch));
            }
        }
        return list.DistinctBy(s => (s.Name, s.Launch)).OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string PowerShell(string script)
    {
        var start = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-Command", script }) start.ArgumentList.Add(a);
        using var process = Process.Start(start);
        if (process is null) return "";
        var output = process.StandardOutput.ReadToEndAsync();
        _ = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(60000)) { try { process.Kill(); } catch (InvalidOperationException) { } return ""; }
        return output.Result;
    }

    private static List<JsonElement> Items(string output)
    {
        if (string.IsNullOrWhiteSpace(output)) return [];
        try
        {
            using var json = JsonDocument.Parse(output);
            var root = json.RootElement.Clone();
            return root.ValueKind == JsonValueKind.Array ? root.EnumerateArray().ToList() : [root];
        }
        catch (JsonException) { return []; }
    }
}
