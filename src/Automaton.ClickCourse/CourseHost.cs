using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Automaton.ClickCourse;

/// <summary>
/// A twenty-line HTTP server over a raw socket. HttpListener would need a URL
/// reservation and therefore an elevated prompt; a loopback TcpListener needs
/// nothing, and the course only ever serves one file and three POSTs.
/// </summary>
public sealed class CourseHost : IDisposable
{
    private readonly TcpListener _listener;
    private readonly Func<string, string, string, (int Status, string ContentType, byte[] Body)> _handle;
    private CancellationTokenSource? _stopping;

    public CourseHost(int port, Func<string, string, string, (int, string, byte[])> handle)
    {
        _listener = new TcpListener(IPAddress.Loopback, port);
        _handle = handle;
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public void Start()
    {
        _listener.Start();
        _stopping = new CancellationTokenSource();
        _ = AcceptAsync(_stopping.Token);
    }

    private async Task AcceptAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(token);
            }
            catch (Exception)
            {
                return;
            }

            _ = ServeAsync(client);
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                using var stream = client.GetStream();
                var buffer = new byte[16 * 1024];
                var read = 0;
                var headerEnd = -1;

                // Headers first: read until the blank line, growing the buffer if a
                // fat Cookie header turns up.
                while (headerEnd < 0)
                {
                    var got = await stream.ReadAsync(buffer.AsMemory(read, buffer.Length - read));
                    if (got == 0)
                    {
                        return;
                    }

                    read += got;
                    headerEnd = Find(buffer, read);
                    if (headerEnd < 0 && read == buffer.Length)
                    {
                        Array.Resize(ref buffer, buffer.Length * 2);
                    }
                }

                var head = Encoding.UTF8.GetString(buffer, 0, headerEnd);
                var lines = head.Split("\r\n");
                var parts = lines[0].Split(' ');
                if (parts.Length < 2)
                {
                    return;
                }

                var length = lines.Skip(1)
                    .Select(l => l.Split(':', 2))
                    .Where(kv => kv.Length == 2 && kv[0].Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                    .Select(kv => int.TryParse(kv[1].Trim(), out var n) ? n : 0)
                    .FirstOrDefault();

                var bodyStart = headerEnd + 4;
                var body = new byte[length];
                var have = Math.Min(length, read - bodyStart);
                Array.Copy(buffer, bodyStart, body, 0, have);

                while (have < length)
                {
                    var got = await stream.ReadAsync(body.AsMemory(have, length - have));
                    if (got == 0)
                    {
                        break;
                    }

                    have += got;
                }

                var (status, contentType, payload) = _handle(parts[0], parts[1], Encoding.UTF8.GetString(body, 0, have));

                var header = Encoding.UTF8.GetBytes(
                    $"HTTP/1.1 {status} {(status == 200 ? "OK" : status == 404 ? "Not Found" : "No Content")}\r\n"
                    + $"Content-Type: {contentType}\r\n"
                    + $"Content-Length: {payload.Length}\r\n"
                    + "Cache-Control: no-store\r\n"
                    + "Connection: close\r\n\r\n");

                await stream.WriteAsync(header);
                await stream.WriteAsync(payload);
                await stream.FlushAsync();
            }
            catch (Exception)
            {
                // A browser that hangs up mid-request is not an error worth printing
                // over the top of a run in progress.
            }
        }
    }

    private static int Find(byte[] buffer, int length)
    {
        for (var i = 0; i + 3 < length; i++)
        {
            if (buffer[i] == '\r' && buffer[i + 1] == '\n' && buffer[i + 2] == '\r' && buffer[i + 3] == '\n')
            {
                return i;
            }
        }

        return -1;
    }

    public void Dispose()
    {
        _stopping?.Cancel();
        _listener.Stop();
    }
}
