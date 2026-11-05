using System.Text;

namespace Automaton.Mcp.Transport;

internal sealed class BoundedMcpLines(TextReader reader, int limit)
{
    private readonly char[] _buffer = new char[4096];
    private int _offset, _count;
    internal async Task<string?> ReadLineAsync(CancellationToken token)
    {
        var result = new StringBuilder();
        while (true)
        {
            if (_offset == _count)
            {
                _count = await reader.ReadAsync(_buffer.AsMemory(), token).ConfigureAwait(false); _offset = 0;
                if (_count == 0) return result.Length == 0 ? null : result.ToString();
            }
            var character = _buffer[_offset++];
            if (character == '\n')
            {
                if (result.Length > 0 && result[^1] == '\r') result.Length--;
                return result.ToString();
            }
            if (result.Length >= limit) throw new IOException("MCP message exceeded the configured character limit.");
            result.Append(character);
        }
    }
}

internal static class BoundedMcpText
{
    internal static async Task<string> ReadBodyAsync(HttpContent content, int? limit, CancellationToken token)
    {
        if (limit == null) return await content.ReadAsStringAsync(token).ConfigureAwait(false);
        await using var stream = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var buffer = new char[4096]; var result = new StringBuilder();
        while (true)
        {
            var count = await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
            if (count == 0) return result.ToString();
            if (count > limit.Value - result.Length) throw new IOException("MCP HTTP body exceeded the configured character limit.");
            result.Append(buffer, 0, count);
        }
    }
}

public sealed class McpHttpException(int statusCode, string message) : InvalidOperationException(message)
{
    public int StatusCode { get; } = statusCode;
}
