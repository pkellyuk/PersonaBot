using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using PersonaBot;
using Xunit;

public sealed class GuestShellHandshakeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConsoleHandshakeToleratesInitialInputFlushAndTerminalControls(bool flushFirstCommand)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var server = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(timeout.Token);
            using var reader = new StreamReader(socket.GetStream(), Encoding.UTF8, leaveOpen: true);
            using var writer = new StreamWriter(socket.GetStream(), new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            var attempts = 0;
            while (await reader.ReadLineAsync(timeout.Token) is { } line)
            {
                var handshake = Regex.Match(line, "PERSONABOT_CONSOLE_[a-f0-9]{32}");
                if (handshake.Success)
                {
                    if (flushFirstCommand && attempts++ == 0) continue;
                    await writer.WriteLineAsync("\u001b[?2004l\r" + handshake.Value);
                }
                var ack = Regex.Match(line, "ACK_[a-f0-9]{32}");
                if (ack.Success) await writer.WriteLineAsync("\n" + ack.Value);
                var start = Regex.Match(line, "START_([a-f0-9]{32})");
                if (start.Success)
                {
                    await writer.WriteLineAsync("\n" + start.Value + "\nPERSONABOT_GUEST_READY\nEND_" + start.Groups[1].Value + ":0");
                    return;
                }
            }
        }, timeout.Token);
        await using var shell = new GuestShell();
        await shell.ConnectAsync(((IPEndPoint)listener.LocalEndpoint).Port, timeout.Token);
        await server;
    }

    [Fact]
    public async Task AnUnresponsiveConsoleCanBeCancelled()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
        var accepted = listener.AcceptTcpClientAsync();
        await using var shell = new GuestShell();
        var connect = shell.ConnectAsync(((IPEndPoint)listener.LocalEndpoint).Port, timeout.Token);
        using var socket = await accepted;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connect);
    }
}
