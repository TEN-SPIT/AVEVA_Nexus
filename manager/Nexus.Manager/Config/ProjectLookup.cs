namespace Nexus.Manager.Config;

/// <summary>Finds a configured project by its name in the config file, else by its unique E3D project code.</summary>
public static class ProjectLookup
{
    public static KeyValuePair<string, ProjectConfig>? Find(ManagerConfig config, string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
            return null;
        key = key.Trim();
        if (config.Projects.TryGetValue(key, out var byName))
            return new(config.Projects.Keys.First(k => k.Equals(key, StringComparison.OrdinalIgnoreCase)), byName);
        var byCode = config.Projects.Where(p => p.Value.Project.Equals(key, StringComparison.OrdinalIgnoreCase)).ToList();
        return byCode.Count == 1 ? byCode[0] : null;
    }

    /// <summary>Windows (AD) authentication: E3D takes the user only, no password is stored.</summary>
    public static bool UsesWindowsAuth(ProjectConfig project) =>
        string.Equals(project.Auth?.Trim(), "windows", StringComparison.OrdinalIgnoreCase);

    /// <summary>"windows", "stored" or "missing": how a launch of this project would log in (never the password).</summary>
    public static string LoginState(ProjectConfig project, Credentials.ICredentialStore store)
    {
        if (UsesWindowsAuth(project))
            return "windows";
        if (string.IsNullOrWhiteSpace(project.User))
            return "missing";
        try
        {
            return store.Read(project.Project, project.User) is { Length: > 0 } ? "stored" : "missing";
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or PlatformNotSupportedException)
        {
            return "missing";
        }
    }
}
