using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Nexus.Manager.Commands;
using Nexus.Manager.Control;
using Nexus.Manager.Launch;
using Nexus.Manager.Pipes;
using Nexus.Manager.Registry;
using Nexus.Manager.Ui;

namespace Nexus.Manager.Sessions;

/// <summary>
/// Decides the role of this process. The first Manager process to create the registration pipe is the owner:
/// it serves the add-ins and the control pipe. Any later one is a client that reads the owner's sessions over
/// the control pipe, and retries to become the owner every few seconds in case the owner exits.
/// </summary>
public sealed class ManagerHost(
    PipeNames names, SessionRegistry registry, ControlClient control, TimeProvider time, ILogger<ManagerHost> logger,
    AddInConnections? connections = null, AutoEnabler? autoEnabler = null, ManagerWindow? window = null,
    LaunchService? launches = null)
    : BackgroundService, ISessionSource
{
    private readonly AddInConnections connections = connections ?? new AddInConnections();
    private readonly TaskCompletionSource ownership = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public static readonly TimeSpan ClaimRetry = TimeSpan.FromSeconds(10);

    private readonly TaskCompletionSource<bool> firstClaim = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool owner;

    /// <summary>Whether the first attempt to own the pipe succeeded.</summary>
    public Task<bool> FirstClaim => firstClaim.Task;

    public bool IsOwner => owner;

    /// <summary>Completes when this process becomes the owner (at the first claim or a later retry).</summary>
    public Task Owned => ownership.Task;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                var first = PipeListener.TryCreateFirst(names.Registry);
                firstClaim.TrySetResult(first is not null);
                if (first is not null)
                {
                    owner = true;
                    ownership.TrySetResult();
                    logger.LogInformation("Nexus Manager owns pipe {Pipe}", names.Registry);
                    await ServeAsync(first, ct);
                    return;
                }
                await Task.Delay(ClaimRetry, time, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private Task ServeAsync(System.IO.Pipes.NamedPipeServerStream first, CancellationToken ct)
    {
        var registration = new RegistrationServer(registry, connections, autoEnabler);
        var controlServer = new ControlServer(registry, connections, window is null ? null : window.IssueLink, launches);
        return Task.WhenAll(
            new PipeListener(names.Registry, registration.ServeAsync, logger).RunAsync(first, ct),
            new PipeListener(names.Control, controlServer.ServeAsync, logger).RunAsync(null, ct),
            launches?.MaintainAsync(null, ct) ?? Task.CompletedTask);
    }

    public async Task<IReadOnlyList<Session>> ListAsync(CancellationToken ct)
    {
        if (owner)
            return registry.Live();
        return await control.ListAsync(ct)
            ?? throw new ManagerUnavailableException(
                $"No Nexus Manager answers on pipe '{names.Control}'. This process takes over the registry " +
                $"within {ClaimRetry.TotalSeconds:0} s; the E3D sessions register again within 10 s after that.");
    }
}

public sealed class ManagerUnavailableException(string message) : ModelContextProtocol.McpException(message);
