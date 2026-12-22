using Nexus.Manager.Config;
using Nexus.Manager.Launch;

namespace Nexus.Manager.Cli;

/// <summary>
/// <c>nexus addin [status] [project]</c>, <c>nexus addin install &lt;project&gt;</c>, <c>nexus addin remove</c>,
/// <c>nexus addin pml</c>: whether E3D loads the Nexus add-in for each project, registering it, undoing that, and the
/// PML that loads it in an E3D that is already open.
/// </summary>
public static class AddinCommand
{
    public static int Run(string[] args, ConfigStore store, TextWriter output, TextWriter error)
    {
        try
        {
            var verb = args.FirstOrDefault() ?? "status";
            var setup = AddinSetup.ForUser();
            switch (verb)
            {
                case "remove":
                    foreach (var line in setup.Remove()) output.WriteLine(line);
                    return 0;
                case "pml":
                {
                    var package = ProjectAddin.Package(RuntimeFolder.Find(store))
                                  ?? throw new InvalidOperationException("No add-in found next to the program or in the runtime.");
                    output.Write(AddinSetup.PmlToLoad(setup.HasInstalled ? setup.InstalledFolder(package) : package.Folder));
                    return 0;
                }
                case "install":
                {
                    var runtime = RuntimeFolder.Require(store);
                    var name = args.ElementAtOrDefault(1) ?? throw new InvalidOperationException("Usage: nexus addin install <project>");
                    var project = RuntimeFolder.Project(runtime, name);
                    var package = ProjectAddin.Package(runtime) ?? throw new InvalidOperationException("No add-in to install.");
                    var status = ProjectAddin.Check(runtime, project.Name, setup);
                    foreach (var line in setup.Install(status, package)) output.WriteLine(line);
                    return 0;
                }
                default:
                {
                    var runtime = RuntimeFolder.Require(store);
                    var only = verb == "status" ? args.ElementAtOrDefault(1) : verb;
                    foreach (var p in RuntimeFolder.Projects(runtime))
                    {
                        if (only is not null && !p.Name.Equals(only, StringComparison.OrdinalIgnoreCase)) continue;
                        var s = ProjectAddin.Check(runtime, p.Name, setup);
                        output.WriteLine($"{p.Name}: {s.Word}. {s.Detail}");
                        output.WriteLine($"  add-ins folders: {string.Join("; ", s.Folders)}");
                        output.WriteLine(s.CanInstall ? $"  Nexus writes its lists in: {s.InstallFolder}" : $"  cannot register: {s.WhyNoInstall}");
                    }
                    return 0;
                }
            }
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            error.WriteLine(e.Message);
            return 1;
        }
    }
}
