using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Automaton.Core.Tests;

/// <summary>Just enough HTTP on a local port, so the real provider sends its real request.</summary>
internal sealed class FakeModelEndpoint : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly Func<string, (int Status, string Body)> _answer;
    private readonly CancellationTokenSource _stop = new();

    public FakeModelEndpoint(Func<string, (int Status, string Body)> answer)
    {
        _answer = answer;
        _listener.Start();
        BaseUrl = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/v1";
        _ = Task.Run(ServeAsync);
    }

    public string BaseUrl { get; }

    public List<string> Requests { get; } = new();

    /// <summary>The path each request went to, in order.</summary>
    public List<string> Paths { get; } = new();

    private async Task ServeAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                var stream = client.GetStream();
                var (path, body) = await ReadRequestAsync(stream);
                Paths.Add(path);
                Requests.Add(body);
                var (status, answer) = _answer(body);
                var bytes = Encoding.UTF8.GetBytes(answer);
                var head = $"HTTP/1.1 {status} {(status == 200 ? "OK" : "Bad Request")}\r\nContent-Type: {(answer.StartsWith("event:") || answer.StartsWith("data:") ? "text/event-stream" : "application/json")}\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
                await stream.WriteAsync(bytes);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private static async Task<(string Path, string Body)> ReadRequestAsync(NetworkStream stream)
    {
        var received = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var read = await stream.ReadAsync(buffer);
            received.Write(buffer, 0, read);
            var text = Encoding.UTF8.GetString(received.ToArray());
            var split = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (split < 0)
            {
                continue;
            }

            var length = text[..split].Split("\r\n")
                .First(line => line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                .Split(':')[1].Trim();
            if (received.Length >= split + 4 + int.Parse(length))
            {
                return (text.Split(' ')[1], text[(split + 4)..]);
            }
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
    }
}
