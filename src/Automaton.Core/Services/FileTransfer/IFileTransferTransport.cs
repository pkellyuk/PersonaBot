using Automaton.Core.Models;

namespace Automaton.Core.Services.FileTransfer;

/// <summary>
/// How a file transfer reaches another device, without caring whether this machine is
/// the master (clients arrive on its listener) or a slave (the master routes for it).
///
/// Deliberately the same shape as <see cref="IDirectorRemoteTransport"/>, which already
/// carries addressed binary frames for Director audio and screen views over exactly this
/// connection. Kept separate so a file transfer cannot be mistaken for a Director message
/// at either end, and so the two can be wired to different filters.
/// </summary>
public interface IFileTransferTransport
{
    /// <summary>This device's id, as the other end knows it.</summary>
    string LocalDeviceId { get; }

    /// <summary>This device's name, for the prompt the receiver shows.</summary>
    string LocalDeviceName { get; }

    /// <summary>False when there is no connection to send over, so a send can fail early.</summary>
    bool IsConnected { get; }

    /// <summary>
    /// A file-transfer message addressed to this device. The payload is non-null only for
    /// chunk frames.
    /// </summary>
    event Action<ConnectionEnvelope, byte[]?>? FileTransferMessageReceived;

    Task SendAsync(string type, object body, string targetDeviceId, CancellationToken cancellationToken = default);

    Task SendBinaryAsync(string type, object body, byte[] payload, string targetDeviceId, CancellationToken cancellationToken = default);
}
