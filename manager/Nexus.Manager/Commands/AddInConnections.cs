using System.Collections.Concurrent;
using Nexus.Manager.Pipes;
using Nexus.Manager.Registry;

namespace Nexus.Manager.Commands;

/// <summary>
/// The writing side of one add-in pipe connection: sends <c>command</c> lines and matches each <c>result</c> by id.
/// The command is queued on the connection (never written by the caller), so the timeout covers the write too: an
/// add-in that stops reading fails the command at the timeout, and the connection's reader keeps reading meanwhile.
/// </summary>
public sealed class AddInConnection(LineConnection connection)
{
    private readonly ConcurrentDictionary<string, TaskCompletionSource<CommandResult>> pending = new();
    private volatile bool closed;

    public async Task<CommandResult> SendAsync(string command, bool? writable, TimeSpan timeout, CancellationToken ct)
    {
        if (closed)
            return CommandResult.Fail("The E3D session closed its connection to the Manager.");
        var id = Guid.NewGuid().ToString();
        var answer = new TaskCompletionSource<CommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[id] = answer;
        try
        {
            var written = connection.WriteAsync(new PipeMessage
            {
                Type = "command", Id = id, Command = command,
                Writable = command == CommandNames.SetWritable ? writable : null,
            }, CancellationToken.None);
            _ = written.ContinueWith(
                t => answer.TrySetResult(CommandResult.Fail(
                    $"The connection to the E3D session was lost: {t.Exception?.GetBaseException().Message}")),
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            return await answer.Task.WaitAsync(timeout, ct);
        }
        catch (TimeoutException)
        {
            return CommandResult.Fail($"E3D did not answer '{command}' within {timeout.TotalSeconds:0} s (it may be busy).");
        }
        catch (IOException e)
        {
            return CommandResult.Fail($"The connection to the E3D session was lost: {e.Message}");
        }
        catch (ObjectDisposedException)
        {
            return CommandResult.Fail("The E3D session closed its connection to the Manager.");
        }
        finally
        {
            pending.TryRemove(id, out _);
        }
    }

    /// <summary>A <c>result</c> line arrived; an unknown or late id is ignored.</summary>
    public void Complete(PipeMessage result)
    {
        if (result.Id is { } id && pending.TryRemove(id, out var answer))
            answer.TrySetResult(new CommandResult(result.Ok ?? false, result.Message, result.Url));
    }

    /// <summary>The pipe closed: every waiting command fails now instead of at its timeout.</summary>
    public void Close()
    {
        closed = true;
        foreach (var id in pending.Keys)
            if (pending.TryRemove(id, out var answer))
                answer.TrySetResult(CommandResult.Fail("The E3D session closed its connection to the Manager."));
    }
}

/// <summary>Which pipe connection each registered session lives on, in the owner Manager. Thread-safe.</summary>
public sealed class AddInConnections(TimeSpan? timeout = null)
{
    /// <summary>The add-in answers within 30 s (protocol.md); the Manager waits a little longer.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(35);

    private readonly ConcurrentDictionary<string, AddInConnection> bySession = new(StringComparer.OrdinalIgnoreCase);

    public TimeSpan Timeout { get; } = timeout ?? DefaultTimeout;

    public void Attach(string sessionId, AddInConnection connection) => bySession[sessionId] = connection;

    public void Detach(string sessionId, AddInConnection connection) =>
        bySession.TryRemove(new KeyValuePair<string, AddInConnection>(sessionId, connection));

    public Task<CommandResult> SendAsync(string sessionId, string command, bool? writable, CancellationToken ct)
    {
        if (CommandNames.Normalize(command) is not { } name)
            return Task.FromResult(CommandResult.Fail($"Unknown command '{command}'. Commands: {string.Join(", ", CommandNames.All)}."));
        if (name == CommandNames.SetWritable && writable is null)
            return Task.FromResult(CommandResult.Fail("setWritable needs writable (true or false)."));
        if (!bySession.TryGetValue(sessionId, out var connection))
            return Task.FromResult(CommandResult.Fail($"No E3D session '{sessionId}' is connected to this Manager."));
        return connection.SendAsync(name, writable, Timeout, ct);
    }
}
