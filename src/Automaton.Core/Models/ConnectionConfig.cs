using System.Text.Json.Serialization;

namespace Automaton.Core.Models;

public enum ConnectionMode
{
    None,
    Master,
    Slave
}

public sealed class ConnectionConfig
{
    [JsonPropertyName("mode")]
    public ConnectionMode Mode { get; set; } = ConnectionMode.None;

    [JsonPropertyName("auth")]
    public SharedAuthSettings Auth { get; set; } = new();

    [JsonPropertyName("master")]
    public MasterConnectionSettings Master { get; set; } = new();

    [JsonPropertyName("slave")]
    public SlaveConnectionSettings Slave { get; set; } = new();
}

public sealed class SharedAuthSettings
{
    [JsonPropertyName("sharedKey")]
    public string? SharedKey { get; set; }
}

public sealed class MasterConnectionSettings
{
    [JsonPropertyName("listenPort")]
    public int ListenPort { get; set; } = 8443;

    [JsonPropertyName("certificateThumbprint")]
    public string? CertificateThumbprint { get; set; }

    [JsonPropertyName("certificatePath")]
    public string? CertificatePath { get; set; }

    /// <summary>
    /// Serves the browser WebUI from the same listener as the slave socket.
    /// Off by default: turning it on exposes the master's conversation to any
    /// browser on the LAN that an operator approves at the desktop prompt.
    /// </summary>
    [JsonPropertyName("webUiEnabled")]
    public bool WebUiEnabled { get; set; }

    /// <summary>
    /// The public address guest invite links start with, e.g. <c>https://relay.example.net</c>
    /// (GUESTS.md). Empty means this machine's own name and listen port, which only works
    /// for a guest who can reach this machine directly.
    /// </summary>
    [JsonPropertyName("guestLinkBase")]
    public string? GuestLinkBase { get; set; }
}

public sealed class SlaveConnectionSettings
{
    [JsonPropertyName("server")]
    public string? Server { get; set; }

    [JsonPropertyName("port")]
    public int Port { get; set; } = 8443;
}
