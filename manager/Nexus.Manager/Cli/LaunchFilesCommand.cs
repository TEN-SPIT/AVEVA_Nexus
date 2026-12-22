using Nexus.Manager.Config;
using Nexus.Manager.Launch;

namespace Nexus.Manager.Cli;

/// <summary>
/// <c>nexus launchfiles [&lt;project&gt;|icons|for &lt;code&gt;]</c>: how each project starts E3D and whether that can work;
/// the E3D icons of this user, all or those that open a project code. Shows file paths only, never a command line.
/// </summary>
public static class LaunchFilesCommand
{
    public static int Run(string[] args, ConfigStore store, TextWriter output, TextWriter error)
    {
        try
        {
            static string Show(LaunchSettings l) =>
                $"init {l.Init ?? "-"} | mon {l.Mon ?? "-"} | product {l.Product ?? "-"} | module {l.Module3d ?? "-"}";
            switch (args.FirstOrDefault())
            {
                case "icons":
                    foreach (var s in OpenE3dLaunch.Shortcuts()) output.WriteLine($"{s.Name}: {Show(s.Launch)}");
                    return 0;
                case "for":
                {
                    var code = args.ElementAtOrDefault(1) ?? throw new InvalidOperationException("Usage: nexus launchfiles for <project code>");
                    foreach (var s in OpenE3dLaunch.ShortcutsFor(code)) output.WriteLine($"{s.Name}: {Show(s.Launch)}");
                    return 0;
                }
                default:
                {
                    var runtime = RuntimeFolder.Require(store);
                    foreach (var p in RuntimeFolder.Projects(runtime))
                    {
                        if (args.Length > 0 && !p.Name.Equals(args[0], StringComparison.OrdinalIgnoreCase)) continue;
                        var check = LaunchCheck.For(runtime, p);
                        output.WriteLine($"{p.Name}: {check.Word}. {check.Summary}");
                        output.WriteLine($"  {Show(RuntimeFolder.LaunchOf(runtime, p.Name))}");
                    }
                    return 0;
                }
            }
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or FormatException)
        {
            error.WriteLine(e.Message);
            return 1;
        }
    }
}
