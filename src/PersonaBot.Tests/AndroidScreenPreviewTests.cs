using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using PersonaBot;
using Xunit;

public sealed class AndroidScreenPreviewTests
{
    [Fact]
    public async Task AuthenticatedViewerReceivesFramesAndCanReconnect()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        byte[] jpeg = [0xff, 0xd8, 0xff, 0xd9];
        var streamsOpened = 0;
        async IAsyncEnumerable<byte[]> Frames(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
        {
            Interlocked.Increment(ref streamsOpened);
            yield return jpeg;
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }

        await using var host = new AndroidScreenPreview(IPAddress.Loopback, Frames);
        var endpoint = ScreenPreviewProtocol.ParseCode(host.Code);
        using (var wrongPin = new TcpClient())
        {
            await Assert.ThrowsAsync<AuthenticationException>(() => ScreenPreviewProtocol.ConnectAsync(wrongPin,
                (endpoint.Address, endpoint.Port, new byte[ScreenPreviewProtocol.FingerprintSize], endpoint.Token), deadline.Token));
        }
        using (var wrongToken = new TcpClient())
        {
            await Assert.ThrowsAsync<EndOfStreamException>(() => ScreenPreviewProtocol.ConnectAsync(wrongToken,
                (endpoint.Address, endpoint.Port, endpoint.Fingerprint, new byte[ScreenPreviewProtocol.TokenSize]), deadline.Token));
        }
        Assert.Equal(0, Volatile.Read(ref streamsOpened));

        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var client = new TcpClient();
            using var stream = await ScreenPreviewProtocol.ConnectAsync(client, endpoint, deadline.Token);
            Assert.Equal(jpeg, await ScreenPreviewProtocol.ReceiveFrameAsync(stream, deadline.Token));
            if (attempt == 0) Assert.Empty(await ScreenPreviewProtocol.ReceiveFrameAsync(stream, deadline.Token));
        }
        Assert.Equal(2, Volatile.Read(ref streamsOpened));
    }
}
