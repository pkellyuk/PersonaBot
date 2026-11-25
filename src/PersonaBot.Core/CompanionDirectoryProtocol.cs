using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace PersonaBot;

public sealed record CompanionDirectoryAccess(string Url, string Id, string ReadKey);
public sealed record CompanionDirectoryRecord(string Address, int Port, DateTimeOffset Expires);
public sealed record CompanionDirectoryUpdate(int Port, string ReadKeyHash, string? Address = null);

internal static class CompanionDirectoryProtocol
{
    public const int KeySize = 32;
    public const int MaxBodyBytes = 1024;

    public static string NewKey() => Convert.ToHexString(RandomNumberGenerator.GetBytes(KeySize));

    public static bool TryKey(string? value, out byte[] bytes)
    {
        bytes = [];
        if (value?.Length != KeySize * 2) return false;
        try { bytes = Convert.FromHexString(value); return true; }
        catch (FormatException) { return false; }
    }

    public static string HashKey(string value) => Convert.ToHexString(SHA256.HashData(Convert.FromHexString(value)));

    public static Uri? Normalize(string? value)
    {
        if (!Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0) return null;
        return new Uri(uri.AbsoluteUri.TrimEnd('/') + "/");
    }

    public static Uri RecordUri(Uri root, string id)
    {
        if (!TryKey(id, out _)) throw new ArgumentException("Invalid directory record ID.");
        return new Uri(root, "v1/endpoints/" + id);
    }

    public static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        var octets = address.GetAddressBytes();
        var (a, b, c) = (octets[0], octets[1], octets[2]);
        return a is > 0 and < 224 and not (10 or 127) &&
            !(a == 100 && b is >= 64 and <= 127 || a == 169 && b == 254 ||
              a == 172 && b is >= 16 and <= 31 || a == 192 && b == 168 ||
              a == 192 && (b == 0 && c is 0 or 2 || b == 88 && c == 99) ||
              a == 198 && (b is 18 or 19 || b == 51 && c == 100) || a == 203 && b == 0 && c == 113);
    }
}
