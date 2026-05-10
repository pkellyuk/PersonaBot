namespace Automaton.UI.Models;

/// <summary>
/// Represents a microphone device available on the system.
/// </summary>
public class MicrophoneDevice
{
    // Primary identifier for the device
    public string Id { get; set; } = string.Empty;
    
    // Alternative name for backward compatibility
    public string DeviceId { get => Id; set => Id = value; }
    
    public string Name { get; set; } = string.Empty;
    public int Channels { get; set; }
    public int SamplesPerSecond { get; set; }
    public int BitsPerSample { get; set; }
    
    public MicrophoneDevice() { }
    
    public MicrophoneDevice(string deviceId, string name)
    {
        Id = deviceId;
        Name = name;
    }
    
    public override string ToString() => Name;
}
