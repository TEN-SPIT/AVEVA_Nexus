namespace Nexus.Manager.Credentials;

/// <summary>
/// The E3D passwords the Manager uses to launch sessions. On Windows: the Windows Credential Manager (generic
/// credentials, DPAPI-protected, bound to the current Windows user), with the same target names as the Python server
/// (mcp/credstore.py), so a password stored by either one works for both. Never in the config file or in the code.
/// </summary>
public interface ICredentialStore
{
    /// <summary>False where there is no credential store (not Windows): reading finds nothing, writing fails.</summary>
    bool IsAvailable { get; }

    /// <summary>The stored password, or null when there is none.</summary>
    string? Read(string project, string user);

    void Write(string project, string user, string password);

    /// <summary>True when a credential was deleted, false when there was none.</summary>
    bool Delete(string project, string user);
}

public static class CredentialTarget
{
    /// <summary>"NexusMCP/&lt;PROJECT&gt;/&lt;USER&gt;", e.g. "NexusMCP/DEMO/SYSTEM" (mcp/credstore.py <c>target</c>).</summary>
    public static string For(string project, string user) =>
        $"NexusMCP/{project.Trim().ToUpperInvariant()}/{user.Trim().ToUpperInvariant()}";

    public const string Comment = "E3D login used by the Nexus MCP server";
}

public static class CredentialStores
{
    public static ICredentialStore ForThisMachine() =>
        OperatingSystem.IsWindows() ? new WindowsCredentialStore() : new UnavailableCredentialStore();
}

/// <summary>Not Windows: no password is ever found, and storing one fails with a clear message.</summary>
public sealed class UnavailableCredentialStore : ICredentialStore
{
    public bool IsAvailable => false;

    public string? Read(string project, string user) => null;

    public void Write(string project, string user, string password) =>
        throw new PlatformNotSupportedException("The Windows Credential Manager is only available on Windows.");

    public bool Delete(string project, string user) => false;
}
