using System.Text;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;

namespace PersonaBot;

public sealed partial class PersonaBotView
{
    private readonly SemaphoreSlim _fileTransferGate = new(1);
    private CancellationTokenSource? _fileTransferCancel;
    private string _fileTransferStatus = Loc.Text("Drop files or folders on the Linux desktop to copy them to Downloads/PersonaBot.");

    private bool CanTransferFiles => !_preview && !_platform.PreferCompactLayout && _displayActive
        && !_closing && !_booting && !_vmChanging && _vm != null && _settings.SharedFiles
        && CurrentProfile.AccountStyle != GuestAccountStyle.Android;

    private void InitializeFileTransfer()
    {
        DragDrop.SetAllowDrop(_screen, true);
        _screen.AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            e.DragEffects = CanTransferFiles && e.DataTransfer.Contains(DataFormat.File) ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        });
        _screen.AddHandler(DragDrop.DropEvent, async (_, e) =>
        {
            e.Handled = true;
            var paths = LocalPaths(e.DataTransfer.TryGetFiles());
            if (CanTransferFiles && paths.Count > 0) await ImportDesktopFilesAsync(paths);
        });
    }

    private async Task<bool> PasteDesktopFilesAsync()
    {
        if (!CanTransferFiles) return false;
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard == null) return false;
        using var data = await clipboard.TryGetDataAsync();
        if (data == null || !data.Contains(DataFormat.File)) return false;
        var paths = LocalPaths(await data.TryGetFilesAsync());
        if (paths.Count == 0) return false;
        // A guest copy already has its original file-manager clipboard. Let Linux paste that normally.
        var cache = Path.GetFullPath(Path.Combine(Settings.Root, "Transfers")) + Path.DirectorySeparatorChar;
        if (paths.All(p => Path.GetFullPath(p).StartsWith(cache, StringComparison.OrdinalIgnoreCase))) return false;
        await ImportDesktopFilesAsync(paths);
        return true;
    }

    private async Task ImportDesktopFilesAsync(IReadOnlyList<string> paths)
    {
        if (!CanTransferFiles || !await _fileTransferGate.WaitAsync(0)) { SetStatus(Loc.Text("A file transfer is already running, or this computer is not ready.")); return; }
        var runtime = _vm!;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _fileTransferCancel = cancel;
        try
        {
            SetStatus(_fileTransferStatus = Loc.Text("Copying files into Linux…"));
            var transfer = new GuestFileTransfer(runtime.Shell, CurrentProfile);
            var destination = await transfer.ImportAsync(paths, cancel.Token);
            SetStatus(_fileTransferStatus = Loc.Format("Files copied to {0}", destination));
            await ShowCopiedFolderAsync(transfer, destination, cancel.Token);
        }
        catch (OperationCanceledException) { SetStatus(_fileTransferStatus = Loc.Text("File transfer cancelled.")); }
        catch (Exception ex) { SetStatus(_fileTransferStatus = Loc.Format("File copy failed: {0}", ex.Message)); }
        finally { _fileTransferCancel = null; _fileTransferGate.Release(); }
    }

    /// <summary>
    /// Opens the folder the files were copied to in the Linux desktop's file manager, so the person sees them land.
    /// Debian and Ubuntu machines only (their console is root, with runuser); a failure only changes the status line.
    /// </summary>
    private async Task ShowCopiedFolderAsync(GuestFileTransfer transfer, string destination, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(transfer);
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        System.Diagnostics.Trace.WriteLine($"PersonaBotView.ShowCopiedFolderAsync enter: {destination}");
        if (CurrentProfile.AccountStyle != GuestAccountStyle.Debian)
        {
            System.Diagnostics.Trace.WriteLine($"PersonaBotView.ShowCopiedFolderAsync exit: not shown on a {CurrentProfile.AccountStyle} machine");
            return;
        }
        string? shown;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(TimeSpan.FromSeconds(20));
            shown = await transfer.OpenFolderAsync(destination, limit.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            System.Diagnostics.Trace.TraceWarning("PersonaBotView.ShowCopiedFolderAsync exit: the guest took too long to open the folder");
            return;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            System.Diagnostics.Trace.TraceWarning($"PersonaBotView.ShowCopiedFolderAsync exit: couldn't open the folder: {ex.Message}");
            return;
        }
        if (shown == "installing")
        {
            SetStatus(_fileTransferStatus = Loc.Format("Files copied to {0}. Installing a file manager (PCManFM) to show them; it opens in a moment.", destination));
        }
        System.Diagnostics.Trace.WriteLine($"PersonaBotView.ShowCopiedFolderAsync exit: {shown ?? "not shown"}");
    }

    private async Task ExportDesktopFilesAsync(IGuestRuntime runtime, GuestFileClipboard files, Func<bool> current, CancellationToken token)
    {
        if (!current() || !await _fileTransferGate.WaitAsync(0, token)) return;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        _fileTransferCancel = cancel;
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
            if (clipboard == null || storage == null) return;
            var before = await ClipboardStampAsync();
            SetStatus(_fileTransferStatus = Loc.Text("Copying Linux files for Windows paste…"));
            var paths = await new GuestFileTransfer(runtime.Shell, CurrentProfile).ExportAsync(files.Paths, cancel.Token);
            if (!current() || before != await ClipboardStampAsync())
            { SetStatus(_fileTransferStatus = Loc.Text("Files received, but the clipboard changed. Copy them again in Linux to paste in Windows.")); return; }
            var data = new DataTransfer();
            foreach (var path in paths)
            {
                IStorageItem? item = Directory.Exists(path) ? await storage.TryGetFolderFromPathAsync(path) : await storage.TryGetFileFromPathAsync(path);
                if (item == null) throw new IOException(Loc.Text("The received files could not be placed on the Windows clipboard."));
                data.Add(DataTransferItem.Create(DataFormat.File, item));
            }
            if (!current()) return;
            await clipboard.SetDataAsync(data); // Clipboard takes ownership, including the folders.
            SetStatus(_fileTransferStatus = Loc.Text("Files copied from Linux. Paste them into a Windows folder with Ctrl+V."));
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        catch (Exception ex) { SetStatus(_fileTransferStatus = Loc.Format("File copy failed: {0}", ex.Message)); }
        finally { _fileTransferCancel = null; _fileTransferGate.Release(); }
    }

    private async Task<string> ClipboardStampAsync()
    {
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        using var data = clipboard == null ? null : await clipboard.TryGetDataAsync();
        if (data == null) return "empty";
        var value = data.Contains(DataFormat.File)
            ? "files:" + string.Join("\n", LocalPaths(await data.TryGetFilesAsync()))
            : "text:" + await data.TryGetTextAsync() + "|" + string.Join(',', data.Formats);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }
}
