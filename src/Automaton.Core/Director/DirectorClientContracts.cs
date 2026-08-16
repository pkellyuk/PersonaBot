using Automaton.Core.Models;

namespace Automaton.Core.Director;

/// <summary>
/// Everything a Director client needs to remember, as the shared transport and session
/// see it.
///
/// Deliberately an interface rather than a class. The phone keeps these in
/// SharedPreferences and a desktop client keeps them in a JSON file; neither wants
/// Core's SQLite-backed <c>ConnectionConfigService</c>, and neither should have to care
/// what the other chose. What the shared code actually needs is only the handful of
/// values below.
/// </summary>
public interface IDirectorClientSettings
{
    /// <summary>Host name or address of the Automaton master.</summary>
    string Server { get; }

    /// <summary>The master's listening port. Zero means "not configured".</summary>
    int Port { get; }

    /// <summary>The shared key both ends sign the challenge with.</summary>
    string SharedKey { get; }

    /// <summary>How this client names itself in the topology.</summary>
    string DeviceName { get; }

    /// <summary>
    /// Stable per-install identity. Created once and never reassigned: the master
    /// rejects a duplicate identity, and a fresh id every launch looks like a new device.
    /// </summary>
    string DeviceId { get; }

    /// <summary>
    /// What this client reports itself to be running on - "android", "windows". Purely
    /// descriptive; the master routes on capability, not platform.
    /// </summary>
    string Platform { get; }

    /// <summary>The device whose Director we are talking to. Empty means "the master".</summary>
    string TargetDeviceId { get; set; }

    /// <summary>True when there is enough here to attempt a connection.</summary>
    bool IsComplete { get; }
}

/// <summary>
/// The socket, as <see cref="DirectorSession"/> uses it.
///
/// <see cref="DirectorSlaveClient"/> is the only real implementation and the session is
/// the only consumer, so this is not an abstraction for its own sake - it exists because
/// a C# event can be raised only by the class that declares it, which makes a session
/// bound to the concrete client impossible to drive without opening a real connection to
/// a real master. The seam is what lets the ordering and reconciliation rules be checked.
/// </summary>
public interface IDirectorTransport
{
    /// <summary>True while the socket is open.</summary>
    bool IsConnected { get; }

    /// <summary>The master's device id, learned from register_ack. Empty until authenticated.</summary>
    string MasterDeviceId { get; }

    /// <summary>The last topology the master sent, master first.</summary>
    IReadOnlyList<ConnectedDeviceInfo> Devices { get; }

    /// <summary>State plus a human-readable line for the status bar. Raised off the UI thread.</summary>
    event Action<DirectorConnectionState, string>? StatusChanged;

    /// <summary>The device list from the master, whenever it changes. Raised off the UI thread.</summary>
    event Action<IReadOnlyList<ConnectedDeviceInfo>>? TopologyChanged;

    /// <summary>Every text envelope the transport does not handle itself.</summary>
    event Action<ConnectionEnvelope>? EnvelopeReceived;

    /// <summary>Every binary frame: the envelope header and its payload.</summary>
    event Action<ConnectionEnvelope, byte[]>? BinaryReceived;

    /// <summary>
    /// Sends an envelope. Returns the envelope id so a caller can correlate the reply
    /// that comes back with replyTo set, or null if the socket is not open.
    /// </summary>
    Task<string?> SendAsync(
        string type,
        object body,
        string? targetDeviceId = null,
        string? replyTo = null,
        CancellationToken cancellationToken = default);

    /// <summary>Sends a binary frame: the envelope header followed by the payload.</summary>
    Task<string?> SendBinaryAsync(
        string type,
        object body,
        byte[] payload,
        string? targetDeviceId = null,
        string? replyTo = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Plays a reply that arrived as audio.
///
/// The session hands over a complete WAV and never waits for it: a reply that has been
/// shown has already done its job, so playback failing must not hold up the conversation.
/// </summary>
public interface IDirectorAudioPlayer
{
    Task PlayAsync(byte[] wav, CancellationToken cancellationToken = default);
}
