using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using PersonaBot;
using SkiaSharp;
using Xunit;

public sealed class QemuFramebufferTests
{
    [Fact]
    public async Task IncrementalUpdatesPreserveUntouchedPixelsAndWaitCancellablyWhenIdle()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = Task.Run(async () =>
        {
            using var peer = await listener.AcceptTcpClientAsync(token);
            var stream = peer.GetStream();
            await HandshakeAsync(stream, 2, 2, token);
            var request = new byte[10];
            await stream.ReadExactlyAsync(request, token);
            Assert.Equal(0, request[1]);
            await RectangleAsync(stream, 2, 2, 0, new byte[] { 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255, 0 }, token);
            await stream.ReadExactlyAsync(request, token);
            Assert.Equal(1, request[1]);
            // Empty updates are legal; don't publish an unchanged image or fail the feed.
            await stream.WriteAsync(new byte[4], token);
            await stream.ReadExactlyAsync(request, token);
            Assert.Equal(1, request[1]);
            await RectangleAsync(stream, 1, 2, 0, new byte[] { 255, 0, 0, 0, 0, 255, 0, 0 }, token, x: 1, y: 0);
            await stream.ReadExactlyAsync(request, token);
            Assert.Equal(1, request[1]);
            await RectangleAsync(stream, 2, 1, -223, [], token);
            await stream.ReadExactlyAsync(request, token);
            Assert.Equal(0, request[1]); // A resize invalidates all pixels; request a complete image.
            await RectangleAsync(stream, 2, 1, 0, new byte[] { 255, 0, 0, 0, 0, 0, 255, 0 }, token);
            await stream.ReadExactlyAsync(request, token);
            Assert.Equal(1, request[1]);
            idle.SetResult();
            await release.Task.WaitAsync(token);
        }, token);
        await using var framebuffer = new QemuFramebuffer();
        await framebuffer.ConnectAsync(((IPEndPoint)listener.LocalEndpoint).Port, token);
        var first = await framebuffer.ReadFrameAsync(false, token);
        Assert.Equal(new byte[] { 0, 0, 255, 0 }, first.Pixels[..4].ToArray());
        var changed = await framebuffer.ReadFrameAsync(true, token);
        Assert.Equal(new byte[] { 0, 0, 255, 0 }, changed.Pixels[..4].ToArray());
        Assert.Equal(new byte[] { 255, 0, 0, 0 }, changed.Pixels.Slice(4, 4).ToArray());
        Assert.Equal(new byte[] { 0, 255, 0, 0 }, changed.Pixels.Slice(12, 4).ToArray());
        var resized = await framebuffer.ReadFrameAsync(true, token);
        Assert.Equal((2, 1), (resized.Width, resized.Height));
        Assert.Equal(new byte[] { 255, 0, 0, 0, 0, 0, 255, 0 }, resized.Pixels.ToArray());
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        var waiting = framebuffer.ReadFrameAsync(true, cancel.Token);
        await idle.Task.WaitAsync(token);
        Assert.False(waiting.IsCompleted);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        release.SetResult();
        await server;
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ReadsRawPixelsAndRecoversAfterAResize(bool resize, bool swapRedAndBlue)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var server = Task.Run(async () =>
        {
            using var peer = await listener.AcceptTcpClientAsync(token);
            var stream = peer.GetStream();
            await HandshakeAsync(stream, 2, 1, token, swapRedAndBlue: swapRedAndBlue);
            await stream.ReadExactlyAsync(new byte[10], token);
            if (resize)
            {
                await RectangleAsync(stream, 1, 2, -223, [], token);
                await stream.ReadExactlyAsync(new byte[10], token);
            }
            await RectangleAsync(stream, resize ? 1 : 2, resize ? 2 : 1, 0,
                new byte[] { 0, 0, 255, 0, 255, 0, 0, 0 }, token);
        }, token);
        await using var framebuffer = new QemuFramebuffer(swapRedAndBlue);
        await framebuffer.ConnectAsync(port, token);
        var png = await framebuffer.CaptureAsync(token);
        using var bitmap = SKBitmap.Decode(png);
        Assert.Equal(resize ? (1, 2) : (2, 1), (bitmap.Width, bitmap.Height));
        Assert.Equal(SKColors.Red, bitmap.GetPixel(0, 0));
        Assert.Equal(SKColors.Blue, bitmap.GetPixel(resize ? 0 : 1, resize ? 1 : 0));
        await server;
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(9000, 1)]
    [InlineData(8192, 8192)]
    public async Task RefusesUnsafeServerDimensions(int width, int height)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var server = Task.Run(async () =>
        {
            using var peer = await listener.AcceptTcpClientAsync(token);
            await HandshakeAsync(peer.GetStream(), width, height, token, readNegotiation: false);
        }, token);
        await using var framebuffer = new QemuFramebuffer();
        await Assert.ThrowsAsync<IOException>(() => framebuffer.ConnectAsync(((IPEndPoint)listener.LocalEndpoint).Port, token));
        await server;
    }

    [Fact]
    public async Task IncompleteFrameFailsInsteadOfReturningStalePixels()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var server = Task.Run(async () =>
        {
            using var peer = await listener.AcceptTcpClientAsync(token);
            var stream = peer.GetStream();
            await HandshakeAsync(stream, 2, 1, token);
            await stream.ReadExactlyAsync(new byte[10], token);
            await RectangleAsync(stream, 2, 1, 0, new byte[] { 0, 0, 255, 0 }, token);
        }, token);
        await using var framebuffer = new QemuFramebuffer();
        await framebuffer.ConnectAsync(((IPEndPoint)listener.LocalEndpoint).Port, token);
        await Assert.ThrowsAnyAsync<IOException>(() => framebuffer.CaptureAsync(token));
        await server;
    }

    [Fact]
    public async Task ChatDisplayKeepsRetryingAfterAFailedConnectionAndRepair()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var server = Task.Run(async () =>
        {
            using (await listener.AcceptTcpClientAsync(token)) { }
            using var peer = await listener.AcceptTcpClientAsync(token);
            var stream = peer.GetStream();
            await HandshakeAsync(stream, 1, 1, token);
            await stream.ReadExactlyAsync(new byte[10], token);
            await RectangleAsync(stream, 1, 1, 0, new byte[] { 0, 0, 255, 0 }, token);
        }, token);
        var persona = DefaultPersonas.All.Single(p => p.Id == "researcher");
        var account = GuestAccount.For(persona, GuestProfile.QemuTinyCore);
        await using var screen = new BotDisplayScreen(account, 1, ((IPEndPoint)listener.LocalEndpoint).Port, GuestResolution.Default)
        {
            Revive = _ => Task.FromException(new IOException("The first forwarding repair failed"))
        };
        await using var frames = screen.StreamDisplayAsync(token).GetAsyncEnumerator(token);
        Assert.True(await frames.MoveNextAsync());
        Assert.Equal(new byte[] { 0, 0, 255, 0 }, frames.Current.Pixels.ToArray());
        await server;
    }

    private static async Task HandshakeAsync(NetworkStream stream, int width, int height, CancellationToken token, bool readNegotiation = true, bool swapRedAndBlue = false)
    {
        // Fragment the greeting to exercise stream reads rather than assuming packet boundaries.
        foreach (var value in Encoding.ASCII.GetBytes("RFB 003.008\n")) await stream.WriteAsync(new byte[] { value }, token);
        await stream.ReadExactlyAsync(new byte[12], token);
        await stream.WriteAsync(new byte[] { 1, 1 }, token);
        await stream.ReadExactlyAsync(new byte[1], token);
        await stream.WriteAsync(new byte[4], token);
        await stream.ReadExactlyAsync(new byte[1], token);
        var init = new byte[24];
        BinaryPrimitives.WriteUInt16BigEndian(init, (ushort)width);
        BinaryPrimitives.WriteUInt16BigEndian(init.AsSpan(2), (ushort)height);
        await stream.WriteAsync(init, token);
        if (readNegotiation)
        {
            var negotiation = new byte[32];
            await stream.ReadExactlyAsync(negotiation, token);
            Assert.Equal((byte)32, negotiation[4]);
            Assert.Equal((byte)0, negotiation[6]); // Little endian.
            Assert.Equal(swapRedAndBlue ? 0 : 16, negotiation[14]);
            Assert.Equal(8, negotiation[15]);
            Assert.Equal(swapRedAndBlue ? 16 : 0, negotiation[16]);
            Assert.Equal(0, BinaryPrimitives.ReadInt32BigEndian(negotiation.AsSpan(24)));
            Assert.Equal(-223, BinaryPrimitives.ReadInt32BigEndian(negotiation.AsSpan(28)));
        }
    }

    private static async Task RectangleAsync(NetworkStream stream, int width, int height, int encoding, byte[] pixels, CancellationToken token, int x = 0, int y = 0)
    {
        var message = new byte[16];
        BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(4), (ushort)x);
        BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(6), (ushort)y);
        BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(8), (ushort)width);
        BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(10), (ushort)height);
        BinaryPrimitives.WriteInt32BigEndian(message.AsSpan(12), encoding);
        await stream.WriteAsync(message, token);
        await stream.WriteAsync(pixels, token);
    }
}
