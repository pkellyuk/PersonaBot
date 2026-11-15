using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using PersonaBot;
using Xunit;

public sealed class AndroidAdbTests
{
    [Fact]
    public async Task ConcurrentShellsRouteToTheirOwnVmAndAcknowledgeOutput()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var first = new TcpListener(IPAddress.Loopback, 0);
        using var second = new TcpListener(IPAddress.Loopback, 0);
        first.Start(); second.Start();
        var servers = Task.WhenAll(Serve(first, "first", limit.Token), Serve(second, "second", limit.Token));
        var results = await Task.WhenAll(
            new AndroidAdbShell(((IPEndPoint)first.LocalEndpoint).Port).ExecuteAsync("echo first", limit.Token),
            new AndroidAdbShell(((IPEndPoint)second.LocalEndpoint).Port).ExecuteAsync("echo second", limit.Token));
        Assert.Equal(new[] { "first\n", "second\n" }, results);
        await servers;
    }

    [Fact]
    public async Task OversizedGuestPacketIsRejectedBeforeReadingItsPayload()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var server = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(limit.Token);
            var stream = client.GetStream();
            await Read(stream, limit.Token);
            await stream.WriteAsync(Header("CNXN", 0, 0, 1024 * 1024 + 1), limit.Token);
        }, limit.Token);
        await Assert.ThrowsAsync<IOException>(() => new AndroidAdbShell(((IPEndPoint)listener.LocalEndpoint).Port)
            .ExecuteAsync("echo test", limit.Token));
        await server;
    }

    private static async Task Serve(TcpListener listener, string name, CancellationToken token)
    {
        using var client = await listener.AcceptTcpClientAsync(token);
        var stream = client.GetStream();
        Assert.Equal("CNXN", (await Read(stream, token)).Command);
        await stream.WriteAsync(Header("CNXN", 0x01000001, 1024 * 1024, 0), token);
        var open = await Read(stream, token);
        Assert.Equal("OPEN", open.Command);
        Assert.Contains("echo " + name, Encoding.UTF8.GetString(open.Payload));
        await stream.WriteAsync(Header("OKAY", 42, 1, 0), token);
        var bytes = Encoding.UTF8.GetBytes(name + "\r\n");
        await stream.WriteAsync(Header("WRTE", 42, 1, (uint)bytes.Length), token);
        await stream.WriteAsync(bytes, token);
        Assert.Equal("OKAY", (await Read(stream, token)).Command);
        await stream.WriteAsync(Header("CLSE", 42, 1, 0), token);
        Assert.Equal("CLSE", (await Read(stream, token)).Command);
    }

    private static byte[] Header(string command, uint arg0, uint arg1, uint length)
    {
        var header = new byte[24];
        Encoding.ASCII.GetBytes(command).CopyTo(header, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), arg0);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), arg1);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12), length);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(20), BinaryPrimitives.ReadUInt32LittleEndian(header) ^ uint.MaxValue);
        return header;
    }

    private static async Task<(string Command, byte[] Payload)> Read(NetworkStream stream, CancellationToken token)
    {
        var header = new byte[24];
        await stream.ReadExactlyAsync(header, token);
        var payload = new byte[BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(12))];
        await stream.ReadExactlyAsync(payload, token);
        return (Encoding.ASCII.GetString(header, 0, 4), payload);
    }
}
