using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Nexus.Manager.Commands;
using Nexus.Manager.Control;
using Nexus.Manager.Pipes;
using Nexus.Manager.Registry;

namespace Nexus.Manager.Tests;

/// <summary>
/// A connected pair of streams with the semantics of a Windows named pipe without buffers: a write returns only once
/// the other end has read all of it. On Linux .NET pipes are sockets with kernel buffers, so the add-in/Manager
/// deadlock (both sides blocked writing to a peer that does not read) only shows over this.
/// </summary>
internal static class RendezvousPipe
{
    public static (Stream A, Stream B) Create()
    {
        var aToB = new Lane();
        var bToA = new Lane();
        return (new End(bToA, aToB), new End(aToB, bToA));
    }

    private sealed class Lane
    {
        private readonly object gate = new();
        private byte[]? data;
        private int offset;
        private bool closed;

        public void Write(ReadOnlySpan<byte> buffer)
        {
            if (buffer.IsEmpty)
                return;
            var mine = buffer.ToArray();
            lock (gate)
            {
                while (data is not null && !closed)
                    Monitor.Wait(gate);
                if (closed)
                    throw new IOException("pipe closed");
                (data, offset) = (mine, 0);
                Monitor.PulseAll(gate);
                while (ReferenceEquals(data, mine) && !closed)
                    Monitor.Wait(gate);
                if (ReferenceEquals(data, mine))
                    throw new IOException("pipe closed before the write was read");
            }
        }

        public int Read(Span<byte> buffer)
        {
            lock (gate)
            {
                while (data is null && !closed)
                    Monitor.Wait(gate);
                if (data is null)
                    return 0;
                var n = Math.Min(buffer.Length, data.Length - offset);
                data.AsSpan(offset, n).CopyTo(buffer);
                offset += n;
                if (offset == data.Length)
                {
                    data = null;
                    Monitor.PulseAll(gate);
                }
                return n;
            }
        }

        public void Close()
        {
            lock (gate)
            {
                closed = true;
                Monitor.PulseAll(gate);
            }
        }
    }

    private sealed class End(Lane input, Lane output) : Stream
    {
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => input.Read(buffer.AsSpan(offset, count));
        public override void Write(byte[] buffer, int offset, int count) => output.Write(buffer.AsSpan(offset, count));

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            new(Task.Factory.StartNew(() => input.Read(buffer.Span), ct, TaskCreationOptions.LongRunning, TaskScheduler.Default));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) =>
            new(Task.Factory.StartNew(() => output.Write(buffer.Span), ct, TaskCreationOptions.LongRunning, TaskScheduler.Default));

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();

        public override void Flush() { }
        public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            input.Close();
            output.Close();
            base.Dispose(disposing);
        }
    }
}

/// <summary>
/// The Manager never stops reading a pipe while it writes to it, and an add-in that does not read blocks neither the
/// registry nor the other sessions (the Windows pipe deadlock, see the add-in's ManagerPipeDeadlockTests).
/// </summary>
public sealed class PipeDeadlockTests
{
    private static readonly TimeSpan Short = TimeSpan.FromSeconds(1);

    /// <summary>The add-in's end of a rendezvous pipe: writes raw lines with a timeout, reads only when asked.</summary>
    private sealed class SilentAddIn(Stream stream) : IAsyncDisposable
    {
        private readonly StreamReader reader = new(stream, new UTF8Encoding(false));

        /// <summary>True when the Manager read the line within <paramref name="timeout"/>.</summary>
        public async Task<bool> TrySendAsync(object message, TimeSpan timeout)
        {
            var bytes = Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(message) + "\n");
            var write = stream.WriteAsync(bytes).AsTask();
            return await Task.WhenAny(write, Task.Delay(timeout)) == write && write.IsCompletedSuccessfully;
        }

        public async Task<JsonObject?> NextAsync() =>
            await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)) is { } line ? JsonNode.Parse(line) as JsonObject : null;

        public ValueTask DisposeAsync()
        {
            stream.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++)
            await Task.Delay(20);
        Assert.True(condition());
    }

    private static object Register(string id, bool enabled = false) => new
    {
        type = "register", sessionId = id, pid = Environment.ProcessId, enabled, project = "DEMO", module = "DESIGN",
    };

    [Fact]
    public async Task LineConnection_reads_while_a_write_waits_for_the_peer()
    {
        var (mine, peer) = RendezvousPipe.Create();
        var connection = new LineConnection(mine);
        var written = connection.WriteAsync(new { type = "ack" }, CancellationToken.None);   // nobody reads it yet

        var clock = Stopwatch.StartNew();
        connection.Post(new { type = "error" });
        Assert.True(clock.ElapsedMilliseconds < 100, "Post never waits for the pipe");
        var peerWrite = peer.WriteAsync("{\"type\":\"heartbeat\"}\n"u8.ToArray()).AsTask();
        Assert.Equal("""{"type":"heartbeat"}""", await connection.ReadLineAsync(CancellationToken.None).AsTask().WaitAsync(Short));
        await peerWrite.WaitAsync(Short);
        Assert.False(written.IsCompleted);

        using var peerReader = new StreamReader(peer);
        Assert.Equal("""{"type":"ack"}""", await peerReader.ReadLineAsync().WaitAsync(Short));
        await written.WaitAsync(Short);
        Assert.Equal("""{"type":"error"}""", await peerReader.ReadLineAsync().WaitAsync(Short));   // in order
        await connection.DisposeAsync();
    }

    [Fact]
    public async Task A_failed_write_breaks_the_connection_and_the_reader_sees_end_of_stream()
    {
        var (mine, peer) = RendezvousPipe.Create();
        var connection = new LineConnection(mine);
        var reading = connection.ReadLineAsync(CancellationToken.None).AsTask();
        var written = connection.WriteAsync(new { type = "ack" }, CancellationToken.None);
        peer.Dispose();

        await Assert.ThrowsAsync<IOException>(() => written.WaitAsync(Short));
        Assert.Null(await reading.WaitAsync(Short));
        Assert.True(connection.IsBroken);
        await Assert.ThrowsAsync<IOException>(() => connection.WriteAsync(new { type = "late" }, CancellationToken.None));
    }

    [Fact]
    public async Task An_add_in_that_does_not_read_its_ack_is_still_read_and_blocks_no_other_session()
    {
        var registry = new SessionRegistry(TimeProvider.System, new SystemProcessProbe());
        var connections = new AddInConnections(Short);
        var server = new RegistrationServer(registry, connections);
        using var stop = new CancellationTokenSource();

        var (managerEnd, addInEnd) = RendezvousPipe.Create();
        await using var silent = new SilentAddIn(addInEnd);
        var serving = server.ServeAsync(managerEnd, stop.Token);

        // Register, then never read the ack: the Manager must keep reading this add-in's heartbeats and updates.
        Assert.True(await silent.TrySendAsync(Register("silent"), Short), "register read");
        Assert.True(await silent.TrySendAsync(new { type = "heartbeat", sessionId = "silent" }, Short),
            "heartbeat read although the ack was not");
        Assert.True(await silent.TrySendAsync(new { type = "update", sessionId = "silent", module = "DRAW" }, Short),
            "update read");
        await WaitUntil(() => registry.Live().SingleOrDefault(s => s.SessionId == "silent")?.Module == "DRAW");

        // A command to it times out (the write is still pending) instead of hanging; its reader goes on meanwhile.
        var command = connections.SendAsync("silent", CommandNames.Enable, null, CancellationToken.None);
        Assert.True(await silent.TrySendAsync(new { type = "heartbeat", sessionId = "silent" }, Short),
            "read while a command waits to be written");
        var timedOut = await command.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(timedOut.Ok);

        // Another session on its own connection registers and answers commands meanwhile.
        var registration = new PipeNames("nexus-test-" + Guid.NewGuid().ToString("N")[..12]).Registry;
        var listener = new Pipes.PipeListener(registration, server.ServeAsync,
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        var listening = listener.RunAsync(null, stop.Token);
        await using (var other = await FakePipeAddIn.ConnectAsync(registration, "other", enabled: false))
        {
            var result = await connections.SendAsync("other", CommandNames.Enable, null, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(result.Ok);
            Assert.Equal(2, registry.Live().Count);
        }

        // The silent add-in reads again: the ack and the command are there, in order.
        Assert.Equal("ack", (string?)(await silent.NextAsync())?["type"]);
        Assert.Equal("enable", (string?)(await silent.NextAsync())?["command"]);

        await silent.DisposeAsync();
        await serving.WaitAsync(TimeSpan.FromSeconds(5));   // end of stream: the session is gone
        Assert.DoesNotContain(registry.Live(), s => s.SessionId == "silent");
        await stop.CancelAsync();
        await listening.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Control_server_keeps_reading_while_its_answer_is_not_read()
    {
        var registry = new SessionRegistry(TimeProvider.System, new SystemProcessProbe());
        var server = new ControlServer(registry);
        var (managerEnd, clientEnd) = RendezvousPipe.Create();
        await using var client = new SilentAddIn(clientEnd);
        using var stop = new CancellationTokenSource();
        var serving = server.ServeAsync(managerEnd, stop.Token);

        Assert.True(await client.TrySendAsync(new { op = "list" }, Short), "1st request read");
        Assert.True(await client.TrySendAsync(new { op = "nothing" }, Short), "2nd request read before the 1st answer is");
        Assert.NotNull((await client.NextAsync())?["sessions"]);
        Assert.Contains("Unknown op", (string?)(await client.NextAsync())?["error"]);

        await client.DisposeAsync();
        await serving.WaitAsync(TimeSpan.FromSeconds(5));
    }
}
