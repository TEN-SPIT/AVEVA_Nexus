using System.IO.Pipes;
using System.Text.Json;
using Nexus.Manager.Commands;
using Nexus.Manager.Launch;
using Nexus.Manager.Pipes;
using Nexus.Manager.Registry;

namespace Nexus.Manager.Control;

/// <summary>Talks to the owner Manager over its control pipe.</summary>
public sealed class ControlClient(PipeNames names)
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(2);

    /// <summary>How long a command may take in the owner: its own timeout plus a margin.</summary>
    private static readonly TimeSpan CommandTimeout = AddInConnections.DefaultTimeout + TimeSpan.FromSeconds(5);

    /// <summary>The owner's live sessions, or null when no Manager answers on the control pipe.</summary>
    public async Task<IReadOnlyList<Session>?> ListAsync(CancellationToken ct = default)
    {
        var response = await AskAsync(new ControlRequest("list"), ConnectTimeout, ct);
        if (response?.Error is { } error)
            throw new InvalidOperationException($"Nexus Manager: {error}");
        return response is null ? null : response.Sessions ?? [];
    }

    /// <summary>Has the owner send a command to a session; null when no Manager answers.</summary>
    public async Task<CommandResult?> CommandAsync(string sessionId, string command, bool? writable, CancellationToken ct = default)
    {
        var response = await AskAsync(new ControlRequest("command", sessionId, command, writable), CommandTimeout, ct);
        if (response is null)
            return null;
        return response.Result ?? CommandResult.Fail(response.Error ?? "The Manager gave no result.");
    }

    /// <summary>A one-time link to the owner's Manager window; null when no Manager answers.</summary>
    public async Task<string?> UiLinkAsync(CancellationToken ct = default)
    {
        var response = await AskAsync(new ControlRequest("uiLink"), ConnectTimeout, ct);
        if (response?.Error is { } error)
            throw new InvalidOperationException($"Nexus Manager: {error}");
        return response?.Url;
    }

    /// <summary>
    /// Has the owner launch a session and wait for it (progress lines are passed to <paramref name="progress"/>); null
    /// when no Manager answers. <paramref name="timeout"/> must cover the owner's launch timeout.
    /// </summary>
    public async Task<LaunchOutcome?> StartAsync(LaunchRequest request, IProgress<LaunchProgress>? progress, TimeSpan timeout,
        CancellationToken ct = default)
    {
        var response = await AskAsync(new ControlRequest("start")
        {
            Project = request.Project, Mdb = request.Mdb, Module = request.Module, Graphical = request.Graphical,
        }, timeout, ct, progress);
        if (response is null)
            return null;
        return response.Launch ?? LaunchOutcome.Fail(response.Error ?? "The Manager gave no result.");
    }

    /// <summary>Has the owner close a session it launched; null when no Manager answers.</summary>
    public async Task<StopOutcome?> StopAsync(string session, CancellationToken ct = default)
    {
        var response = await AskAsync(new ControlRequest("stop") { Session = session }, StopTimeout, ct);
        if (response is null)
            return null;
        return response.Stop ?? new StopOutcome(false, response.Error ?? "The Manager gave no result.");
    }

    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(90);

    private async Task<ControlResponse?> AskAsync(ControlRequest request, TimeSpan answerTimeout, CancellationToken ct,
        IProgress<LaunchProgress>? progress = null)
    {
        await using var pipe = new NamedPipeClientStream(".", names.Control, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await pipe.ConnectAsync(ConnectTimeout, ct);
            await using var connection = new LineConnection(pipe);
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(answerTimeout);
            // The write and the read share the answer timeout: an owner that does not read cannot hold us.
            var written = connection.WriteAsync(request, wait.Token);
            while (true)
            {
                var line = await connection.ReadLineAsync(wait.Token);
                if (line is null)
                    return null;
                var response = JsonSerializer.Deserialize<ControlResponse>(line, Json.Options);
                if (response?.Progress is { } step && response.Launch is null)
                {
                    progress?.Report(step);
                    continue;
                }
                await written;
                return response;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception e) when (e is TimeoutException or IOException or JsonException)
        {
            return null;
        }
    }
}
