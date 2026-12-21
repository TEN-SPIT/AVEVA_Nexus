using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace Nexus.Manager.Pipes;

/// <summary>
/// Newline-delimited UTF-8 JSON over a stream: one object per line. Writes may come from several threads.
/// </summary>
/// <remarks>
/// Reading and writing are independent. Writes are queued, in order, and written by one writer task, so a reader
/// never waits for a write. That matters on Windows: a pipe write may complete only when the peer reads it, and a
/// reader that stops to write to a peer that is itself blocked writing to us is the add-in/Manager deadlock. A
/// failed write breaks the connection: <see cref="ReadLineAsync"/> then returns null (end of stream) and every
/// queued or later write fails with <see cref="IOException"/>.
/// </remarks>
public sealed class LineConnection : IAsyncDisposable
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);
    private readonly StreamReader reader;
    private readonly StreamWriter writer;
    private readonly Channel<(string Line, TaskCompletionSource Written)> outgoing =
        Channel.CreateUnbounded<(string, TaskCompletionSource)>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource broken = new();
    private readonly Task writing;
    private Exception? failure;

    public LineConnection(Stream stream)
    {
        reader = new StreamReader(stream, Utf8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        writer = new StreamWriter(stream, Utf8, leaveOpen: true) { NewLine = "\n", AutoFlush = true };
        writing = Task.Run(WriteLoopAsync);
    }

    /// <summary>True once a write failed: the connection is no longer usable.</summary>
    public bool IsBroken => broken.IsCancellationRequested;

    /// <summary>The next line, or null at end of stream (or once a write broke the connection).</summary>
    public async ValueTask<string?> ReadLineAsync(CancellationToken ct)
    {
        if (IsBroken)
            return null;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, broken.Token);
        try
        {
            return await reader.ReadLineAsync(linked.Token);
        }
        catch (OperationCanceledException) when (IsBroken && !ct.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception e) when (IsBroken && e is IOException or ObjectDisposedException)
        {
            return null;
        }
    }

    /// <summary>
    /// Queues the message and returns a task that completes once it is written (or fails with
    /// <see cref="IOException"/> when the connection broke). A reader must not await it: use <see cref="Post"/>.
    /// Cancelling <paramref name="ct"/> stops the wait, not the write.
    /// </summary>
    public Task WriteAsync<T>(T message, CancellationToken ct)
    {
        var line = JsonSerializer.Serialize(message, Json.Options);
        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (IsBroken || !outgoing.Writer.TryWrite((line, written)))
            written.TrySetException(Broken());
        return ct.CanBeCanceled ? written.Task.WaitAsync(ct) : written.Task;
    }

    /// <summary>Queues the message without waiting for it to be written (a failure breaks the connection).</summary>
    public void Post<T>(T message) => Observe(WriteAsync(message, CancellationToken.None));

    /// <summary>Accepts no more writes and waits at most <paramref name="flush"/> for the queued ones.</summary>
    public async Task CompleteAsync(TimeSpan flush)
    {
        outgoing.Writer.TryComplete();
        try
        {
            await writing.WaitAsync(flush);
        }
        catch (TimeoutException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        await CompleteAsync(TimeSpan.FromSeconds(1));
        Break(new ObjectDisposedException(nameof(LineConnection)));
    }

    private async Task WriteLoopAsync()
    {
        await foreach (var (line, written) in outgoing.Reader.ReadAllAsync())
        {
            if (IsBroken)
            {
                written.TrySetException(Broken());
                continue;
            }
            try
            {
                await writer.WriteLineAsync(line.AsMemory(), broken.Token);
                written.TrySetResult();
            }
            catch (Exception e)
            {
                Break(e);
                written.TrySetException(Broken());
            }
        }
    }

    private void Break(Exception cause)
    {
        Interlocked.CompareExchange(ref failure, cause, null);
        outgoing.Writer.TryComplete();
        try
        {
            broken.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private IOException Broken() => failure as IOException
        ?? new IOException("The pipe connection is closed" + (failure is null ? "." : $": {failure.Message}"), failure);

    private static void Observe(Task task) =>
        task.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);
}
