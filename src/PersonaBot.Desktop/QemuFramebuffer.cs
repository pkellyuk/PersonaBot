using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using SkiaSharp;

namespace PersonaBot;

/// <summary>
/// Reads QEMU's EGL readback through its loopback-only RFB listener. Accelerated scanout has no
/// QMP screendump surface once Linux enables VirGL. Input still goes exclusively through QMP.
/// Only raw, true-colour pixels and desktop-size updates are negotiated.
/// </summary>
internal sealed class QemuFramebuffer : IAsyncDisposable
{
    private readonly TcpClient _client = new();
    private NetworkStream? _stream;
    private byte[] _pixels = [];
    private int _width;
    private int _height;

    public async Task ConnectAsync(int port, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        token = timeout.Token;
        await _client.ConnectAsync(IPAddress.Loopback, port, token);
        _stream = _client.GetStream();
        var version = Encoding.ASCII.GetString(await ReadAsync(12, token));
        if (version != "RFB 003.008\n") throw new IOException("QEMU's framebuffer protocol is unsupported.");
        await _stream.WriteAsync(Encoding.ASCII.GetBytes(version), token);
        var count = (await ReadAsync(1, token))[0];
        if (count == 0) throw new IOException("QEMU refused the framebuffer connection.");
        var security = await ReadAsync(count, token);
        if (!security.Contains((byte)1)) throw new IOException("QEMU's local framebuffer requires unsupported authentication.");
        await _stream.WriteAsync(new byte[] { 1 }, token);
        if (BinaryPrimitives.ReadUInt32BigEndian(await ReadAsync(4, token)) != 0)
            throw new IOException("QEMU refused the framebuffer handshake.");
        await _stream.WriteAsync(new byte[] { 1 }, token); // Shared client; never evict another viewer.
        var init = await ReadAsync(24, token);
        Resize(BinaryPrimitives.ReadUInt16BigEndian(init), BinaryPrimitives.ReadUInt16BigEndian(init.AsSpan(2)));
        var nameLength = BinaryPrimitives.ReadUInt32BigEndian(init.AsSpan(20));
        if (nameLength > 65536) throw new IOException("QEMU's framebuffer name is too long.");
        await ReadAsync((int)nameLength, token);
        // SetPixelFormat: 32 bpp, 24-bit RGB, little endian, true colour, byte order B G R X.
        await _stream.WriteAsync(new byte[] { 0, 0, 0, 0, 32, 24, 0, 1, 0, 255, 0, 255, 0, 255, 16, 8, 0, 0, 0, 0 }, token);
        var encodings = new byte[12];
        encodings[0] = 2;
        BinaryPrimitives.WriteUInt16BigEndian(encodings.AsSpan(2), 2);
        BinaryPrimitives.WriteInt32BigEndian(encodings.AsSpan(4), 0); // Raw.
        BinaryPrimitives.WriteInt32BigEndian(encodings.AsSpan(8), -223); // DesktopSize.
        await _stream.WriteAsync(encodings, token);
    }

    public async Task<byte[]> CaptureAsync(CancellationToken token)
    {
        if (_stream == null) throw new InvalidOperationException("QEMU's framebuffer isn't connected.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        token = timeout.Token;
        // A full update each time also recovers pixels after a guest mode switch.
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var request = new byte[10];
            request[0] = 3;
            BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(6), (ushort)_width);
            BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(8), (ushort)_height);
            await _stream.WriteAsync(request, token);
            var resized = false;
            var updated = false;
            while (true)
            {
                var message = (await ReadAsync(1, token))[0];
                if (message == 2) continue; // Bell.
                if (message == 3)
                {
                    var text = await ReadAsync(7, token);
                    var length = BinaryPrimitives.ReadUInt32BigEndian(text.AsSpan(3));
                    if (length > 1048576) throw new IOException("QEMU sent an oversized framebuffer message.");
                    await ReadAsync((int)length, token); // Never synchronize the clipboard with Windows.
                    continue;
                }
                if (message != 0) throw new IOException($"Unsupported framebuffer message {message}.");
                var update = await ReadAsync(3, token);
                var rectangles = BinaryPrimitives.ReadUInt16BigEndian(update.AsSpan(1));
                for (var i = 0; i < rectangles; i++)
                {
                    var header = await ReadAsync(12, token);
                    var x = BinaryPrimitives.ReadUInt16BigEndian(header);
                    var y = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2));
                    var width = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(4));
                    var height = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(6));
                    var encoding = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(8));
                    if (encoding == -223)
                    {
                        Resize(width, height);
                        resized = true;
                        continue;
                    }
                    if (encoding != 0 || width == 0 || height == 0 || x + width > _width || y + height > _height)
                        throw new IOException("QEMU sent an invalid framebuffer rectangle.");
                    for (var row = 0; row < height; row++)
                        await _stream.ReadExactlyAsync(_pixels.AsMemory(((y + row) * _width + x) * 4, width * 4), token);
                    updated = true;
                }
                break;
            }
            if (resized || !updated) continue;
            using var bitmap = new SKBitmap(new SKImageInfo(_width, _height, SKColorType.Bgra8888, SKAlphaType.Opaque));
            Marshal.Copy(_pixels, 0, bitmap.GetPixels(), _pixels.Length);
            using var image = SKImage.FromBitmap(bitmap);
            using var png = image.Encode(SKEncodedImageFormat.Png, 100);
            return png.ToArray();
        }
        throw new IOException("QEMU's framebuffer did not provide a complete desktop image.");
    }

    private void Resize(int width, int height)
    {
        if (width < 1 || height < 1 || width > 8192 || height > 8192 || (long)width * height > 16777216)
            throw new IOException("QEMU sent an invalid framebuffer size.");
        _width = width;
        _height = height;
        _pixels = new byte[width * height * 4];
    }

    private async Task<byte[]> ReadAsync(int count, CancellationToken token)
    {
        var bytes = new byte[count];
        await _stream!.ReadExactlyAsync(bytes, token);
        return bytes;
    }

    public ValueTask DisposeAsync()
    {
        _client.Dispose();
        return ValueTask.CompletedTask;
    }
}
