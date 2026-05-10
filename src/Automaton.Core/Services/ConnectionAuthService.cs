using System.Security.Cryptography;
using System.Text;

namespace Automaton.Core.Services;

public static class ConnectionAuthService
{
    public static string CreateNonce()
    {
        AutomatonDebug.Log("ConnectionAuthService.CreateNonce: Entry");
        var bytes = RandomNumberGenerator.GetBytes(32);
        var result = Convert.ToBase64String(bytes);
        AutomatonDebug.Log($"ConnectionAuthService.CreateNonce: Exiting - nonce length={result.Length}");
        return result;
    }

    public static string ComputeSignature(string sharedKey, string nonce, string deviceId, DateTime timestampUtc)
    {
        if (nonce == null)
        {
            throw new ArgumentNullException(nameof(nonce));
        }
        
        AutomatonDebug.Log($"ConnectionAuthService.ComputeSignature: Entry - nonce={nonce.Substring(0, Math.Min(8, nonce.Length))}..., deviceId={deviceId}");
        Assertions.AssertNotNullOrEmpty(sharedKey, "sharedKey");
        Assertions.AssertNotNullOrEmpty(nonce, "nonce");
        Assertions.AssertNotNullOrEmpty(deviceId, "deviceId");
        var payload = BuildPayload(nonce, deviceId, timestampUtc);
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(sharedKey));
        var result = Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(payload)));
        AutomatonDebug.Log($"ConnectionAuthService.ComputeSignature: Exiting");
        return result;
    }

    public static bool VerifySignature(string sharedKey, string nonce, string deviceId, DateTime timestampUtc, string providedSignature)
    {
        AutomatonDebug.Log($"ConnectionAuthService.VerifySignature: Entry - deviceId={deviceId}");
        Assertions.AssertNotNullOrEmpty(sharedKey, "sharedKey");
        Assertions.AssertNotNullOrEmpty(nonce, "nonce");
        Assertions.AssertNotNullOrEmpty(deviceId, "deviceId");
        var expected = ComputeSignature(sharedKey, nonce, deviceId, timestampUtc);
        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        var providedBytes = Encoding.UTF8.GetBytes(providedSignature ?? string.Empty);
        var result = CryptographicOperations.FixedTimeEquals(expectedBytes, providedBytes);
        AutomatonDebug.Log($"ConnectionAuthService.VerifySignature: Exiting - result={result}");
        return result;
    }

    private static string BuildPayload(string nonce, string deviceId, DateTime timestampUtc)
    {
        return $"v1|{nonce}|{deviceId}|{timestampUtc.ToUniversalTime():O}";
    }
}
