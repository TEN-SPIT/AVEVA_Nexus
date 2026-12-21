using System.IO.Pipes;
using Microsoft.Extensions.Logging;

namespace Nexus.Manager.Pipes;

/// <summary>Accepts any number of concurrent clients on a named pipe and serves each one on its own task.</summary>
public sealed class PipeListener(string name, Func<Stream, CancellationToken, Task> serve, ILogger logger)
{
    /// <summary>
    /// Creates the first instance of the pipe, or returns null when another process already owns the name.
    /// That is how a Manager process learns whether it is the owner.
    /// </summary>
    public static NamedPipeServerStream? TryCreateFirst(string name)
    {
        try
        {
            return Create(name, PipeOptions.FirstPipeInstance);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }

    // CurrentUserOnly: only processes of the same Windows user can connect (and, on Windows, create instances).
    private static NamedPipeServerStream Create(string name, PipeOptions extra = PipeOptions.None) =>
        new(name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | extra);

    public async Task RunAsync(NamedPipeServerStream? first, CancellationToken ct)
    {
        var pending = first ?? Create(name);
        var clients = new List<Task>();
        try
        {
            while (true)
            {
                await pending.WaitForConnectionAsync(ct);
                var connected = pending;
                pending = Create(name);
                clients.RemoveAll(t => t.IsCompleted);
                clients.Add(ServeAsync(connected, ct));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        finally
        {
            await pending.DisposeAsync();
            await Task.WhenAll(clients);
        }
    }

    private async Task ServeAsync(NamedPipeServerStream stream, CancellationToken ct)
    {
        await using (stream)
        {
            try
            {
                await serve(stream, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
            }
            catch (IOException e)
            {
                logger.LogDebug("Pipe {Pipe} client gone: {Error}", name, e.Message);
            }
            catch (Exception e)
            {
                logger.LogError(e, "Pipe {Pipe} client failed", name);
            }
        }
    }
}
