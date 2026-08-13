using Automaton.Core.Models;

namespace Automaton.Core.Services;

/// <summary>
/// How the Director host talks to a remote client, without caring whether this device
/// is the master (clients arrive on its listener) or a slave (clients are reached back
/// through the master's routing).
///
/// The host above this is identical in both cases; only the socket differs.
/// </summary>
public interface IDirectorRemoteTransport
{
    /// <summary>This device's id, as the remote client knows it.</summary>
    string LocalDeviceId { get; }

    /// <summary>False when there is nothing to send over, so the host can stop early.</summary>
    bool IsConnected { get; }

    /// <summary>
    /// A director message addressed to this device. The payload is non-null only for
    /// binary frames (director_utterance).
    /// </summary>
    event Action<ConnectionEnvelope, byte[]?>? DirectorMessageReceived;

    Task SendAsync(string type, object body, string targetDeviceId, string? replyTo = null);

    Task SendBinaryAsync(string type, object body, byte[] payload, string targetDeviceId, string? replyTo = null);
}
