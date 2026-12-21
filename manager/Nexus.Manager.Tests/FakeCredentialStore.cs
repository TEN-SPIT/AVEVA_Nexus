using Nexus.Manager.Credentials;

namespace Nexus.Manager.Tests;

/// <summary>An in-memory credential store keyed by the same target names as the Windows one.</summary>
public sealed class FakeCredentialStore : ICredentialStore
{
    public Dictionary<string, string> Stored { get; } = new(StringComparer.Ordinal);

    public bool IsAvailable => true;

    public string? Read(string project, string user) => Stored.GetValueOrDefault(CredentialTarget.For(project, user));

    public void Write(string project, string user, string password) => Stored[CredentialTarget.For(project, user)] = password;

    public bool Delete(string project, string user) => Stored.Remove(CredentialTarget.For(project, user));
}
