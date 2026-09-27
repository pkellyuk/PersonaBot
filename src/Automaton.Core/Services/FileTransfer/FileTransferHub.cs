using Automaton.Core.Models;

namespace Automaton.Core.Services.FileTransfer;

/// <summary>
/// The one thing the rest of the app talks to about sending files.
///
/// A device is either the master, with the others connected to it, or a slave, reaching
/// them back through the master. Both transports exist either way — a service is built on
/// each so an arriving transfer is handled whichever socket it came down — but a send has
/// to pick, and the mode decides: a master reaches every device directly, a slave reaches
/// all of them through the one connection it has.
/// </summary>
public sealed class FileTransferHub
{
    private readonly FileTransferService _master;
    private readonly FileTransferService _slave;
    private readonly Func<ConnectionMode> _mode;

    public FileTransferHub(IFileTransferTransport masterTransport, IFileTransferTransport slaveTransport, Func<ConnectionMode> mode)
    {
        ArgumentNullException.ThrowIfNull(masterTransport);
        ArgumentNullException.ThrowIfNull(slaveTransport);

        _mode = mode ?? throw new ArgumentNullException(nameof(mode));
        _master = new FileTransferService(masterTransport);
        _slave = new FileTransferService(slaveTransport);

        foreach (var service in new[] { _master, _slave })
        {
            service.SendProgress += progress => SendProgress?.Invoke(progress);
            service.ReceiveProgress += progress => ReceiveProgress?.Invoke(progress);
            service.TransferCompleted += result => TransferCompleted?.Invoke(result);
        }
    }

    /// <summary>
    /// Asked before anything is written, on whichever socket the offer arrived over. Set
    /// once here and both services use it; unset means this device refuses files.
    /// </summary>
    public Func<FileTransferOfferBody, string, Task<bool>>? AcceptOffer
    {
        get => _master.AcceptOffer;
        set
        {
            _master.AcceptOffer = value;
            _slave.AcceptOffer = value;
        }
    }

    public event Action<FileTransferProgress>? SendProgress;

    public event Action<FileTransferProgress>? ReceiveProgress;

    public event Action<FileTransferResultBody>? TransferCompleted;

    /// <summary>Offers a manifest to another device and sends whatever it accepts.</summary>
    public Task<FileTransferResultBody> SendAsync(FileTransferOfferBody offer, string targetDeviceId, CancellationToken cancellationToken = default)
    {
        var sender = _mode() == ConnectionMode.Master ? _master : _slave;
        AutomatonDebug.Log($"FileTransferHub.SendAsync: using the {(_mode() == ConnectionMode.Master ? "master" : "slave")} transport for {targetDeviceId}");
        return sender.SendAsync(offer, targetDeviceId, cancellationToken);
    }
}
