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
}

public sealed class SlaveConnectionSettings
{
    [JsonPropertyName("server")]
    public string? Server { get; set; }

    [JsonPropertyName("port")]
    public int Port { get; set; } = 8443;
}
