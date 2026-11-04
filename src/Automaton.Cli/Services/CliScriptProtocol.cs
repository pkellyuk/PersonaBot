using System.Buffers.Binary;
using System.Text.Json;

namespace Automaton.Cli.Services;

internal static class CliScriptProtocol
{
    internal const int MaximumBytes = 8 * 1024 * 1024;
    internal sealed record Frame(string Kind, JsonElement Data, bool Success = true, string? Error = null);
    internal static JsonElement Json<T>(T value)
    {
        using var content = new LimitedStream(); JsonSerializer.Serialize(content, value);
        using var document = JsonDocument.Parse(content.GetBuffer().AsMemory(0, checked((int)content.Length)));
        return document.RootElement.Clone();
    }
    internal static async Task WriteAsync(Stream stream, Frame value, CancellationToken token)
    {
        using var content = new LimitedStream();
        await JsonSerializer.SerializeAsync(content, value, cancellationToken: token).ConfigureAwait(false);
        var prefix = new byte[4]; BinaryPrimitives.WriteInt32BigEndian(prefix, checked((int)content.Length));
        await stream.WriteAsync(prefix, token).ConfigureAwait(false);
        await stream.WriteAsync(content.GetBuffer().AsMemory(0, (int)content.Length), token).ConfigureAwait(false);
        await stream.FlushAsync(token).ConfigureAwait(false);
    }
    internal static async Task<Frame> ReadAsync(Stream stream, CancellationToken token)
    {
        var prefix = new byte[4]; await stream.ReadExactlyAsync(prefix, token).ConfigureAwait(false);
        var count = BinaryPrimitives.ReadInt32BigEndian(prefix);
        if (count is < 1 or > MaximumBytes) throw new IOException("Script bridge frame exceeds its byte limit.");
        var body = new byte[count]; await stream.ReadExactlyAsync(body, token).ConfigureAwait(false);
        return JsonSerializer.Deserialize<Frame>(body) ?? throw new IOException("Script bridge frame is missing.");
    }
    private sealed class LimitedStream : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count) { Check(count); base.Write(buffer, offset, count); }
        public override void Write(ReadOnlySpan<byte> buffer) { Check(buffer.Length); base.Write(buffer); }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default) { Check(buffer.Length); return base.WriteAsync(buffer, token); }
        private void Check(int count) { if (Position + count > MaximumBytes) throw new IOException("Script bridge frame exceeds its byte limit."); }
    }
}
