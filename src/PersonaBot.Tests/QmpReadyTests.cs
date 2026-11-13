using System.Net;
using System.Net.Sockets;
using System.Text;
using PersonaBot;
using Xunit;

/// <summary>
/// QMP's first command after a -loadvm start only gets an answer once QEMU has loaded the saved RAM
/// image. These use a fake QEMU that greets at once but answers qmp_capabilities late.
/// </summary>
public sealed class QmpReadyTests
{
    private static async Task FakeSlowQemuAsync(TcpListener listener, TimeSpan answerDelay)
    {
        using var client = await listener.AcceptTcpClientAsync();
        var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.UTF8, false, leaveOpen: true);
        using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
        await writer.WriteLineAsync("{\"QMP\": {\"version\": {}, \"capabilities\": []}}");
        var request = await reader.ReadLineAsync();
        var id = System.Text.Json.JsonDocument.Parse(request!).RootElement.GetProperty("id").GetString();
        await Task.Delay(answerDelay);
        await writer.WriteLineAsync("{\"return\": {}, \"id\": \"" + id + "\"}");
        await Task.Delay(200);
    }

    private static TcpListener Listen()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return listener;
    }

    [Fact]
    public async Task ALongerReadyTimeoutWaitsForASlowRestore()
    {
        var listener = Listen();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var server = FakeSlowQemuAsync(listener, TimeSpan.FromSeconds(1.5));
            await using var qmp = new QmpClient();
            await qmp.ConnectAsync(port, CancellationToken.None, TimeSpan.FromSeconds(10));
            await server;
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task AShortReadyTimeoutGivesUpOnASlowRestore()
    {
        var listener = Listen();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var server = FakeSlowQemuAsync(listener, TimeSpan.FromSeconds(3));
            await using var qmp = new QmpClient();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => qmp.ConnectAsync(port, CancellationToken.None, TimeSpan.FromMilliseconds(500)));
            try { await server; } catch (IOException) { }
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task InvalidArgumentsAreRefused()
    {
        await using var qmp = new QmpClient();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => qmp.ConnectAsync(0, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => qmp.ConnectAsync(4444, CancellationToken.None, TimeSpan.Zero));
    }
}
