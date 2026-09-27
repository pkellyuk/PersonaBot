using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Services.FileTransfer;
using Automaton.UI.Models;
using Microsoft.Extensions.DependencyInjection;

namespace Automaton.UI.ViewModels;

public partial class MainWindowViewModel
{
    // ============================================================================
    // SEND TO ANOTHER MACHINE
    //
    // Right-click a project, pick a device, and its files go there over the same
    // connection everything else uses. Files land at the same absolute path they
    // occupy here, so two machines laid out alike stay laid out alike.
    // ============================================================================

    /// <summary>
    /// How long the receiving machine's prompt waits before granting itself, matching the
    /// desktop-control prompt. An unattended machine still receives; anyone watching has
    /// time to refuse.
    /// </summary>
    private static readonly TimeSpan FileTransferAutoAcceptDelay = TimeSpan.FromSeconds(5);

    private FileTransferHub? _fileTransferHub;

    /// <summary>
    /// Wires this device up to receive files, and to report what it sends. Called once
    /// the service provider is available; a device that never calls it refuses transfers,
    /// which is the safe default rather than an accident.
    /// </summary>
    private void AttachFileTransfer()
    {
        if (_fileTransferHub is not null || _serviceProvider is null)
        {
            return;
        }

        _fileTransferHub = _serviceProvider.GetService<FileTransferHub>();
        if (_fileTransferHub is null)
        {
            AutomatonDebug.Log("[MainWindowViewModel] AttachFileTransfer: no transfer hub on this head; files cannot be sent or received");
            return;
        }

        _fileTransferHub.AcceptOffer = ConfirmIncomingFilesAsync;

        _fileTransferHub.ReceiveProgress += progress => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            StatusText = $"Receiving {progress.Label}: {progress.FilesDone}/{progress.FilesTotal} files ({progress.Fraction:P0})");

        _fileTransferHub.SendProgress += progress => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            StatusText = $"Sending {progress.Label}: {progress.FilesDone}/{progress.FilesTotal} files ({progress.Fraction:P0})");

        AutomatonDebug.Log("[MainWindowViewModel] AttachFileTransfer: ready to send and receive files");
    }

    /// <summary>
    /// Devices this project could be sent to: everything the topology knows about except
    /// this machine, which would be a copy onto itself.
    /// </summary>
    public IReadOnlyList<ConnectedDeviceInfo> SendToTargets()
    {
        var topology = _serviceProvider?.GetService<DeviceTopologyService>();
        var localId = _serviceProvider?.GetService<DeviceIdentityService>()?.LoadOrCreate().DeviceId;

        return topology?.Devices
            .Where(device => !string.IsNullOrWhiteSpace(device.DeviceId) && device.DeviceId != localId)
            .OrderBy(device => device.DeviceName, StringComparer.OrdinalIgnoreCase)
            .ToList() ?? [];
    }

    /// <summary>Sends every file in a project's folder to another device.</summary>
    public async Task SendProjectToDeviceAsync(MenuItemModel? node, string deviceId, string deviceName)
    {
        var folder = node?.FolderPath;
        var label = node?.Project?.Name ?? "project";

        AutomatonDebug.Log($"[MainWindowViewModel] SendProjectToDeviceAsync: Entry - project={label}, folder={folder}, target={deviceName}");

        if (string.IsNullOrWhiteSpace(folder) || !System.IO.Directory.Exists(folder))
        {
            StatusText = $"{label} has no folder on this machine to send.";
            return;
        }

        AttachFileTransfer();
        if (_fileTransferHub is null)
        {
            StatusText = "This device cannot send files.";
            return;
        }

        var localName = _serviceProvider?.GetService<DeviceIdentityService>()?.LoadOrCreate().DeviceName ?? "this device";
        var offer = FileTransferService.BuildOfferForDirectory(folder, label, localName);

        if (offer.Files.Count == 0)
        {
            StatusText = $"{label} has nothing to send.";
            return;
        }

        await SendWithProgressAsync(offer, deviceId, deviceName, $"Sending {label}");
    }

    /// <summary>
    /// Sends a hand-picked set of files rather than a whole project.
    ///
    /// The picker starts in the project's folder and takes as many files as you like. The
    /// manifest is rooted at their common directory, so picking two files from different
    /// folders of the same project keeps that structure on the other machine rather than
    /// flattening them together.
    /// </summary>
    public async Task SendFilesToDeviceAsync(MenuItemModel? node, string deviceId, string deviceName)
    {
        var startAt = node?.FolderPath;
        AutomatonDebug.Log($"[MainWindowViewModel] SendFilesToDeviceAsync: Entry - startAt={startAt}, target={deviceName}");

        var picked = await Services.StoragePickers.PickFilesAsync($"Send files to {deviceName}", startAt);
        if (picked.Count == 0)
        {
            AutomatonDebug.Log("[MainWindowViewModel] SendFilesToDeviceAsync: Exit - nothing chosen");
            return;
        }

        // A common root is what the mirrored paths hang off; files from two drives have
        // none, and the manifest would be meaningless.
        var roots = picked
            .Select(file => System.IO.Path.GetPathRoot(System.IO.Path.GetFullPath(file)) ?? string.Empty)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (roots.Count > 1)
        {
            StatusText = "Those files are on different drives — send them in separate batches.";
            return;
        }

        AttachFileTransfer();
        if (_fileTransferHub is null)
        {
            StatusText = "This device cannot send files.";
            return;
        }

        var localName = _serviceProvider?.GetService<DeviceIdentityService>()?.LoadOrCreate().DeviceName ?? "this device";
        var offer = FileTransferService.BuildOfferForFiles(picked, localName);

        if (offer.Files.Count == 0)
        {
            StatusText = "None of those files could be read.";
            return;
        }

        await SendWithProgressAsync(offer, deviceId, deviceName, $"Sending {offer.Label}");
    }

    /// <summary>
    /// Runs a send in front of a progress window.
    ///
    /// A transfer is otherwise several seconds of silence followed by either files on
    /// another machine or nothing at all, and the two look identical from here. The
    /// window names the step it is on, so a refusal or a timeout reads as itself.
    /// </summary>
    private async Task SendWithProgressAsync(FileTransferOfferBody offer, string deviceId, string deviceName, string title)
    {
        var megabytes = offer.TotalBytes / 1024d / 1024d;
        var progress = new FileTransferProgressViewModel(
            offer.TransferId,
            title,
            $"to {deviceName} · {offer.Files.Count} file(s), {megabytes:0.#} MB");

        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            Views.FileTransferProgressWindow.Show(MainWindowForDialogs(), progress));

        void OnProgress(FileTransferProgress update) => progress.Apply(update);
        _fileTransferHub!.SendProgress += OnProgress;

        try
        {
            progress.Waiting($"Waiting for {deviceName} to accept…");
            StatusText = $"Offering {offer.Files.Count} file(s) to {deviceName}…";

            var result = await _fileTransferHub.SendAsync(offer, deviceId);

            progress.Finish(result);
            StatusText = result.Succeeded
                ? $"Sent {offer.Label} to {deviceName}: {result.FilesWritten} written, {result.FilesSkipped} already there."
                : $"Could not send to {deviceName}: {result.Error}";
        }
        finally
        {
            _fileTransferHub.SendProgress -= OnProgress;
        }

        AutomatonDebug.Log($"[MainWindowViewModel] SendWithProgressAsync: Exit - {StatusText}");
    }

    private static Avalonia.Controls.Window? MainWindowForDialogs() =>
        Avalonia.Application.Current?.ApplicationLifetime
            is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop
            ? desktop.MainWindow
            : null;

    /// <summary>
    /// The receiving machine's prompt. Shares the permission dialog rather than adding a
    /// second modal: the question has the same shape — another device wants to do
    /// something here, say yes or no — and the same countdown so an unattended machine is
    /// not a machine that cannot be sent to.
    /// </summary>
    private async Task<bool> ConfirmIncomingFilesAsync(FileTransferOfferBody offer, string sourceDeviceId)
    {
        AutomatonDebug.Log($"[MainWindowViewModel] ConfirmIncomingFilesAsync: {offer.Files.Count} file(s) from {offer.SourceDeviceName} into {offer.Root}");

        var megabytes = offer.TotalBytes / 1024d / 1024d;

        // The same decision the tool prompts make: the global override from Settings sits
        // above the Perm button, and only desktop control is exempt from it. An incoming
        // transfer is no more dangerous than the file writes FULL mode already allows
        // without asking, so it is not a second exception.
        var permissionOverride = CurrentPermissionOverride();
        if (PermissionOverride.AllowsWithoutAsking(permissionOverride, _fullPermissionMode))
        {
            AutomatonDebug.Log(
                $"[MainWindowViewModel] ConfirmIncomingFilesAsync: accepting {offer.TransferId} without asking - override={permissionOverride ?? "none"}, fullMode={_fullPermissionMode}");
            ShowIncomingProgress(offer);
            return true;
        }

        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
        {
            _pendingPermissionRequest = completion;
            PermissionDialogTitle = $"Incoming files from {offer.SourceDeviceName}";
            PermissionDialogMessage = $"{offer.Label}: {offer.Files.Count} file(s), {megabytes:0.#} MB";
            PermissionDialogDetails =
                $"They will be written under:{Environment.NewLine}{offer.Root}{Environment.NewLine}{Environment.NewLine}" +
                $"Files already there are kept, not overwritten.{Environment.NewLine}" +
                $"Accepting automatically in {FileTransferAutoAcceptDelay.TotalSeconds:0} seconds — deny now to stop it.";
            ShowPermissionDialog = true;
        });

        if (!completion.Task.IsCompleted)
        {
            var answered = await Task.WhenAny(completion.Task, Task.Delay(FileTransferAutoAcceptDelay)).ConfigureAwait(false);
            if (!ReferenceEquals(answered, completion.Task))
            {
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (ReferenceEquals(_pendingPermissionRequest, completion))
                    {
                        ResolvePendingPermission(granted: true, fullPermission: false);
                    }
                    else
                    {
                        completion.TrySetResult(true);
                    }
                });
            }
        }

        var accepted = await completion.Task.ConfigureAwait(false);
        AutomatonDebug.Log($"[MainWindowViewModel] ConfirmIncomingFilesAsync: {(accepted ? "accepted" : "declined")} {offer.TransferId}");

        if (accepted)
        {
            ShowIncomingProgress(offer);
        }

        return accepted;
    }

    /// <summary>
    /// The same window the sender gets, on the receiving machine. Worth having: the
    /// receiver is the one that actually has to trust what arrived, and a list of the
    /// files is the plainest statement of what that was.
    /// </summary>
    private void ShowIncomingProgress(FileTransferOfferBody offer)
    {
        var megabytes = offer.TotalBytes / 1024d / 1024d;
        var progress = new FileTransferProgressViewModel(
            offer.TransferId,
            $"Receiving {offer.Label}",
            $"from {offer.SourceDeviceName} · {offer.Files.Count} file(s), {megabytes:0.#} MB into {offer.Root}");

        void OnProgress(FileTransferProgress update) => progress.Apply(update);

        void OnCompleted(FileTransferResultBody result)
        {
            if (result.TransferId != offer.TransferId)
            {
                return;
            }

            progress.Finish(result);
            _fileTransferHub!.ReceiveProgress -= OnProgress;
            _fileTransferHub.TransferCompleted -= OnCompleted;
        }

        _fileTransferHub!.ReceiveProgress += OnProgress;
        _fileTransferHub.TransferCompleted += OnCompleted;

        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            Views.FileTransferProgressWindow.Show(MainWindowForDialogs(), progress));
    }
}
