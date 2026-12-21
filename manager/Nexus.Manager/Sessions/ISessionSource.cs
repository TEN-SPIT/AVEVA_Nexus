using Nexus.Manager.Registry;

namespace Nexus.Manager.Sessions;

public interface ISessionSource
{
    Task<IReadOnlyList<Session>> ListAsync(CancellationToken ct);
}
