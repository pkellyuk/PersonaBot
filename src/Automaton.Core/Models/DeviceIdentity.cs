using System.Text.Json.Serialization;

namespace Automaton.Core.Models;

public enum DevicePlatform
{
    Desktop,
    Android,
    Cli
}

public sealed class DeviceIdentity
{
    [JsonPropertyName("deviceId")]
    public string DeviceId { get; set; } = Guid.NewGuid().ToString();

    [JsonPropertyName("deviceName")]
    public string DeviceName { get; set; } = "Device";

    [JsonPropertyName("platform")]
    public DevicePlatform Platform { get; set; } = DevicePlatform.Desktop;
}
