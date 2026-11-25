using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;

namespace PersonaBot;

// Development-only protocol shared by the Windows preview host and native Android viewer.
internal static class ScreenPreviewProtocol
{
    public const int TokenSize = 16;
    public const int FingerprintSize = 32;
    public const int MaxFrameSize = 8 * 1024 * 1024;

    public static bool IsLocalAddress(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        var bytes = address.GetAddressBytes();
        return bytes[0] is 10 or 127 || bytes[0] == 192 && bytes[1] == 168 ||
            bytes[0] == 172 && bytes[1] is >= 16 and <= 31;
    }

    public static (IPAddress Address, int Port, byte[] Fingerprint, byte[] Token) ParseCode(string code)
    {
        if (!Uri.TryCreate("https://" + code.Trim(), UriKind.Absolute, out var uri) ||
            !IPAddress.TryParse(uri.Host, out var address) || !IsLocalAddress(address) ||
            !code.Trim().StartsWith($"{address}:", StringComparison.Ordinal) || uri.Port == 0 ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            uri.AbsolutePath.Length != 1 + 2 * (FingerprintSize + TokenSize))
            throw new FormatException("Enter the full preview code shown on the PC.");
        var bytes = Convert.FromHexString(uri.AbsolutePath.AsSpan(1));
        return (address, uri.Port, bytes[..FingerprintSize], bytes[FingerprintSize..]);
    }

    public static async Task<SslStream> ConnectAsync(TcpClient client,
        (IPAddress Address, int Port, byte[] Fingerprint, byte[] Token) endpoint, CancellationToken token,
        Func<TcpClient, IPEndPoint, CancellationToken, Task>? dial = null)
    {
        if (dial == null) await client.ConnectAsync(endpoint.Address, endpoint.Port, token);
        else await dial(client, new(endpoint.Address, endpoint.Port), token);
        var secure = new SslStream(client.GetStream(), false, (_, certificate, _, _) =>
            certificate != null && CryptographicOperations.FixedTimeEquals(
                certificate.GetCertHash(HashAlgorithmName.SHA256), endpoint.Fingerprint));
        try
        {
            await secure.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = endpoint.Address.ToString(),
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
            }, token);
            await secure.WriteAsync(endpoint.Token, token);
            if ((await ReadPayloadAsync(secure, MaxFrameSize, token)).Length != 0)
                throw new InvalidDataException("Preview handshake failed.");
            return secure;
        }
        catch
        {
            await secure.DisposeAsync();
            throw;
        }
    }

    public static async Task<byte[]> ReceiveFrameAsync(Stream stream, CancellationToken token)
    {
        var frame = await ReadPayloadAsync(stream, MaxFrameSize, token);
        await stream.WriteAsync(new byte[] { 1 }, token);
        return frame;
    }

    public static async Task RequireFrameAcknowledgmentAsync(Stream stream, CancellationToken token)
    {
        var acknowledgment = new byte[1];
        await stream.ReadExactlyAsync(acknowledgment, token);
        if (acknowledgment[0] != 1) throw new InvalidDataException("Invalid preview acknowledgment.");
    }

    internal static async Task<byte[]> ReadPayloadAsync(Stream stream, int maximum, CancellationToken token)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, token);
        var size = BinaryPrimitives.ReadInt32BigEndian(header);
        if (size < 0 || size > maximum) throw new InvalidDataException("Invalid preview frame size.");
        var frame = new byte[size];
        await stream.ReadExactlyAsync(frame, token);
        return frame;
    }

    public static async Task WriteFrameAsync(Stream stream, byte[] frame, CancellationToken token)
    {
        if (frame.Length > MaxFrameSize) throw new InvalidDataException("Preview frame is too large.");
        var header = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(header, frame.Length);
        await stream.WriteAsync(header, token);
        await stream.WriteAsync(frame, token);
    }
}
