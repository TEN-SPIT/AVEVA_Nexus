using Microsoft.Extensions.Hosting;
using Nexus.Manager.Sessions;

namespace Nexus.Manager.Ui;

/// <summary>Serves the Manager window once (and only while) this process owns the registration pipe.</summary>
public sealed class ManagerWindowService(ManagerHost host, ManagerWindow window) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        try
        {
            await host.Owned.WaitAsync(ct);
            await window.RunAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }
}
