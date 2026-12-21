using Nexus.Manager.Config;

namespace Nexus.Manager.Launch;

/// <summary>
/// Which add-in DLL a launched E3D imports: <c>addinPath</c> from config.json, else the runtime folder
/// (<c>runtimeDir</c>) the way launcher/NexusRuntime.ps1 resolves it: versions\&lt;first line of current.txt&gt;\, or
/// bin\ when current.txt is missing or empty. Returned without extension, as PML <c>import</c> takes it.
/// </summary>
public static class AddinLocator
{
    public const string DllName = "AVEVA_Nexux_Addin.dll";

    public static string Resolve(ManagerConfig config)
    {
        if (!string.IsNullOrWhiteSpace(config.AddinPath))
        {
            var explicitPath = config.AddinPath.Trim();
            var dll = explicitPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? explicitPath : explicitPath + ".dll";
            if (!File.Exists(dll))
                throw new LaunchException($"addinPath '{explicitPath}' in the Manager config: {dll} does not exist.");
            return WithoutExtension(dll);
        }
        if (string.IsNullOrWhiteSpace(config.RuntimeDir))
            throw new LaunchException("The Manager does not know where the Nexus add-in is: set it with " +
                "`nexus config set runtime <runtime folder with current.txt>` (or `nexus config set addin <path to " +
                DllName + ">`).");
        var root = config.RuntimeDir.Trim();
        var current = Path.Combine(root, "current.txt");
        if (File.Exists(current) && File.ReadLines(current).FirstOrDefault()?.Trim() is { Length: > 0 } version)
        {
            var dll = Path.Combine(root, "versions", version, DllName);
            if (!File.Exists(dll))
                throw new LaunchException($"current.txt points to '{version}' but {Path.GetDirectoryName(dll)} has no {DllName}.");
            return WithoutExtension(dll);
        }
        var bin = Path.Combine(root, "bin", DllName);
        if (!File.Exists(bin))
            throw new LaunchException($"The runtime folder '{root}' has no current.txt and no bin\\{DllName}.");
        return WithoutExtension(bin);
    }

    private static string WithoutExtension(string dll) => dll[..^".dll".Length];
}
