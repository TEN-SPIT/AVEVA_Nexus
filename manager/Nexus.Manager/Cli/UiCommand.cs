using System.Diagnostics;
using Nexus.Manager.Control;

namespace Nexus.Manager.Cli;

/// <summary>
/// <c>nexus ui</c>: asks the running Manager for a one-time link to its window and opens it in the default browser.
/// With no Manager running it first starts <c>nexus serve</c> in the background.
/// </summary>
public static class UiCommand
{
    private static readonly TimeSpan StartWait = TimeSpan.FromSeconds(15);

    public static async Task<int> RunAsync(ControlClient control, TextWriter output, TextWriter error,
        Func<bool>? startManager = null, Func<string, bool>? openBrowser = null)
    {
        startManager ??= StartManagerDetached;
        openBrowser ??= OpenBrowser;
        string? link;
        try
        {
            link = await control.UiLinkAsync();
            if (link is null)
            {
                output.WriteLine("No Nexus Manager is running; starting `nexus serve` in the background...");
                if (!startManager())
                {
                    error.WriteLine("Could not start `nexus serve`. Start it by hand and run `nexus ui` again.");
                    return 1;
                }
                link = await WaitForLinkAsync(control);
            }
        }
        catch (InvalidOperationException e)
        {
            error.WriteLine(e.Message);
            return 1;
        }
        if (link is null)
        {
            error.WriteLine("The Nexus Manager did not open its window in time. Check `nexus serve` in a console.");
            return 1;
        }
        if (!openBrowser(link))
        {
            output.WriteLine("Open this link in your browser (valid 60 s, one use):");
            output.WriteLine(link);
            return 0;
        }
        output.WriteLine("Nexus Manager window opened in your browser.");
        return 0;
    }

    /// <summary>The window starts a moment after the pipe: retry until it hands out a link.</summary>
    private static async Task<string?> WaitForLinkAsync(ControlClient control)
    {
        var until = DateTime.UtcNow + StartWait;
        while (DateTime.UtcNow < until)
        {
            await Task.Delay(500);
            try
            {
                if (await control.UiLinkAsync() is { } link)
                    return link;
            }
            catch (InvalidOperationException) when (DateTime.UtcNow + TimeSpan.FromSeconds(1) < until)
            {
                // the owner is up but its window is not listening yet
            }
        }
        return null;
    }

    private static bool StartManagerDetached()
    {
        var path = Environment.ProcessPath;
        if (string.IsNullOrEmpty(path))
            return false;
        var start = new ProcessStartInfo(path) { UseShellExecute = false, CreateNoWindow = true };
        // Run as `dotnet nexus.dll ui` (development): start the same dll.
        if (Path.GetFileNameWithoutExtension(path).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(UiCommand).Assembly.Location);
        start.ArgumentList.Add("serve");
        try
        {
            using var process = Process.Start(start);
            return process is not null;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    private static bool OpenBrowser(string url)
    {
        try
        {
            if (OperatingSystem.IsWindows())
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();
            else
                Process.Start(OperatingSystem.IsMacOS() ? "open" : "xdg-open", url)?.Dispose();
            return true;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }
}
