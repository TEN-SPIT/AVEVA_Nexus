using System.Text;
using System.Text.Json;

namespace Nexus.Manager.Pipes;

/// <summary>Newline-delimited UTF-8 JSON over a stream: one object per line. Writes may come from several threads.</summary>
public sealed class LineConnection(Stream stream)
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);
    private readonly StreamReader reader = new(stream, Utf8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
    private readonly StreamWriter writer = new(stream, Utf8, leaveOpen: true) { NewLine = "\n", AutoFlush = true };

    /// <summary>The next line, or null at end of stream.</summary>
    public ValueTask<string?> ReadLineAsync(CancellationToken ct) => reader.ReadLineAsync(ct);

    private readonly SemaphoreSlim writeLock = new(1, 1);

    public async Task WriteAsync<T>(T message, CancellationToken ct)
    {
        var line = JsonSerializer.Serialize(message, Json.Options);
        await writeLock.WaitAsync(ct);
        try
        {
            await writer.WriteLineAsync(line.AsMemory(), ct);
        }
        finally
        {
            writeLock.Release();
        }
    }
}
