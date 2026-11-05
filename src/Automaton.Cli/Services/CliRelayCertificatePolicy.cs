using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Automaton.Core.Interfaces;
using Automaton.Core.Services;
using Automaton.Core.Models;
using Microsoft.Data.Sqlite;

namespace Automaton.Cli.Services;

public sealed record CliRelayPinEdit(string Endpoint, string? Original, string? Edited);

/// <summary>
/// CLI-only, endpoint-scoped relay trust. With no pin the CLI accepts the relay's certificate as
/// the desktop and phone do (the RELAY relay is self-signed; <see cref="SlaveConnectionService"/>
/// accepts any certificate when no policy is supplied); the pairing key's HMAC challenge is what
/// authenticates the relay. A saved pin is an opt-in stricter mode: only that exact certificate,
/// within its validity dates, is accepted.
/// </summary>
internal sealed class CliRelayCertificatePolicy : ISlaveCertificatePolicy
{
    public CliRelayCertificatePolicy() { }

    public RemoteCertificateValidationCallback CreateValidator(Uri endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        var authority = Endpoint(endpoint);
        var pin = Normalize(Read(authority));
        AutomatonDebug.Log($"CliRelayCertificatePolicy.CreateValidator: {authority} trust={(pin == null ? "accept relay certificate (unpinned)" : "SHA-256 pin")}");
        // Snapshot trust for this attempt. A reconnect reads current settings.
        return (_, certificate, _, errors) => Validate(certificate, errors, pin, DateTimeOffset.UtcNow);
    }

    internal static bool Validate(X509Certificate? certificate, SslPolicyErrors errors, string? pin, DateTimeOffset now)
    {
        if (pin == null)
        {
            // Unpinned matches the desktop: accept whatever the relay presents.
            if (errors != SslPolicyErrors.None)
            {
                AutomatonDebug.Log($"CliRelayCertificatePolicy.Validate: unpinned relay certificate accepted despite {errors} (subject={certificate?.Subject ?? "none"})");
            }

            return true;
        }

        if (certificate == null || errors.HasFlag(SslPolicyErrors.RemoteCertificateNotAvailable))
        {
            AutomatonDebug.LogWarning("CliRelayCertificatePolicy.Validate: pinned relay presented no certificate; refusing");
            return false;
        }

        using var peer = new X509Certificate2(certificate);
        if (now.UtcDateTime < peer.NotBefore.ToUniversalTime() || now.UtcDateTime > peer.NotAfter.ToUniversalTime())
        {
            AutomatonDebug.LogWarning($"CliRelayCertificatePolicy.Validate: pinned relay certificate is outside its dates ({peer.NotBefore:O} to {peer.NotAfter:O}); refusing");
            return false;
        }

        var matches = CryptographicOperations.FixedTimeEquals(Convert.FromHexString(pin), peer.GetCertHash(HashAlgorithmName.SHA256));
        if (!matches)
        {
            AutomatonDebug.LogWarning($"CliRelayCertificatePolicy.Validate: relay certificate does not match the saved pin (subject={peer.Subject}); refusing");
        }

        return matches;
    }

    internal static string Endpoint(Uri endpoint)
    {
        if (!endpoint.IsAbsoluteUri || endpoint.Scheme != "wss" || endpoint.UserInfo.Length > 0 || string.IsNullOrWhiteSpace(endpoint.IdnHost))
            throw new ArgumentException("Relay trust requires a secure WebSocket server.");
        return new UriBuilder("wss", endpoint.IdnHost.ToLowerInvariant(), endpoint.Port).Uri.GetLeftPart(UriPartial.Authority);
    }

    internal static string? TryEndpoint(string? server, string? port)
    {
        if (!int.TryParse(port, out var number) || number is < 1 or > 65535 || string.IsNullOrWhiteSpace(server) || server != server.Trim()) return null;
        // Match the service's hostname-and-port input; reject paths/userinfo/URLs.
        if (!Uri.TryCreate($"wss://{server.Trim()}:{number}/ws", UriKind.Absolute, out var uri) || uri.AbsolutePath != "/ws" || uri.Query.Length > 0 || uri.Fragment.Length > 0 || uri.Port != number) return null;
        try { return Endpoint(uri); } catch (ArgumentException) { return null; }
    }

    internal static string? Normalize(string? pin)
    {
        if (string.IsNullOrWhiteSpace(pin)) return null;
        var normalized = pin.Trim().Replace(":", "").Replace(" ", "").Replace("-", "");
        if (normalized.Length != 64 || normalized.Any(ch => !Uri.IsHexDigit(ch)))
            throw new ArgumentException("Relay fingerprint must contain exactly 64 SHA-256 hex digits, or be blank to accept the relay certificate.");
        return normalized.ToUpperInvariant();
    }

    private static string Key(string endpoint) => "cli_relay_certificate_pin:" + Endpoint(new Uri(endpoint));
    internal static string? Read(string endpoint) => ConfigDatabase.Instance.Query("SELECT Value FROM Settings WHERE Key=@key", new SqliteParameter("@key", Key(endpoint))).FirstOrDefault()?["Value"] as string;
    internal static CliRelayPinEdit BeginEdit(string endpoint) { var value = Read(endpoint); return new(endpoint, value, value); }

    internal static void SaveConnection(ConnectionConfigService service, ConnectionConfig config, CliRelayPinEdit? edit)
    {
        if (edit != null && (config.Mode != ConnectionMode.Slave ||
            TryEndpoint(config.Slave.Server, config.Slave.Port.ToString()) != Endpoint(new Uri(edit.Endpoint))))
            throw new InvalidOperationException("The certificate fingerprint belongs to a different relay endpoint. Reopen Settings.");
        ConfigDatabase.Instance.ExecuteInTransaction((_, _) =>
        {
            if (edit != null) Save(edit);
            service.Save(config);
        });
    }

    // Caller groups this with the connection configuration write in a transaction.
    internal static void Save(CliRelayPinEdit edit)
    {
        var next = Normalize(edit.Edited);
        // Compare raw original only after validating the new value; a malformed
        // stored pin may be explicitly repaired, but never silently ignored.
        string? original;
        try { original = Normalize(edit.Original); } catch (ArgumentException) { original = edit.Original; }
        if (original == next) return;
        if (Read(edit.Endpoint) != edit.Original) throw new InvalidOperationException("Relay trust changed since Settings opened. Reopen Settings before saving.");
        var key = Key(edit.Endpoint);
        if (next == null) ConfigDatabase.Instance.Execute("DELETE FROM Settings WHERE Key=@key", new SqliteParameter("@key", key));
        else ConfigDatabase.Instance.Execute("INSERT OR REPLACE INTO Settings (Key,Value,UpdatedAt) VALUES (@key,@value,@at)",
            new SqliteParameter("@key", key), new SqliteParameter("@value", next), new SqliteParameter("@at", DateTime.UtcNow.ToString("O")));
    }
}
