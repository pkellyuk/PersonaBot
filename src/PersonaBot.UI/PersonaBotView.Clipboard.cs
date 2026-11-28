using System.Text;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;

namespace PersonaBot;

public sealed partial class PersonaBotView
{
    private CancellationTokenSource? _clipboardCancel;
    private Task? _clipboardTask;
    private int _clipboardEpoch;
    private string _clipboardStatus = Loc.Text("Waiting for the computer to start.");

    private void StartClipboard()
    {
        if (_preview || _platform.PreferCompactLayout || _vm == null) return;
        if (CurrentProfile.AccountStyle == GuestAccountStyle.Android)
        { _clipboardStatus = Loc.Text("Android clipboard sharing is not supported yet."); return; }
        _clipboardCancel = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _clipboardTask = RunClipboardAsync(_vm, _clipboardCancel.Token);
    }

    private async Task StopClipboardAsync()
    {
        _clipboardEpoch++;
        _fileTransferCancel?.Cancel();
        await _fileTransferGate.WaitAsync();
        _fileTransferGate.Release();
        if (_clipboardCancel == null) return;
        _clipboardCancel.Cancel();
        if (_clipboardTask != null) await _clipboardTask;
        _clipboardCancel.Dispose(); _clipboardCancel = null; _clipboardTask = null;
    }

    private async Task RunClipboardAsync(IGuestRuntime runtime, CancellationToken token)
    {
        var guest = new X11Clipboard(runtime.Shell, CurrentProfile);
        var ready = false;
        var epoch = -1;
        var filesInitialized = false;
        string? fileSignature = null;
        ClipboardSync? sync = null;
        try
        {
            while (!token.IsCancellationRequested)
            {
                bool Active() => _displayActive && !_closing && !_vmChanging && (_settings.SharedClipboard || _settings.SharedFiles)
                    && ReferenceEquals(_vm, runtime) && !token.IsCancellationRequested;
                if (!Active()) { sync = null; filesInitialized = false; await Task.Delay(500, token); continue; }
                try
                {
                    if (!ready)
                    {
                        _clipboardStatus = Loc.Text("Preparing the Linux clipboard helper…");
                        await guest.EnsureAsync(token); ready = true;
                    }
                    if (epoch != _clipboardEpoch) { epoch = _clipboardEpoch; sync = null; filesInitialized = false; }
                    var generation = epoch;
                    bool Current() => Active() && _clipboardEpoch == generation;
                    var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
                    if (clipboard != null && Current())
                    {
                        var files = _settings.SharedFiles ? await guest.ReadFilesAsync(token) : null;
                        if (!Current()) continue;
                        if (filesInitialized && files != null && files.Signature != fileSignature)
                        {
                            fileSignature = files.Signature;
                            await ExportDesktopFilesAsync(runtime, files, Current, token);
                            sync = null;
                        }
                        filesInitialized = true; fileSignature = files?.Signature;
                        if (!_settings.SharedClipboard) { await Task.Delay(500, token); continue; }
                        sync ??= new ClipboardSync();
                        async Task<string?> ReadHost()
                        {
                            using var data = await clipboard.TryGetDataAsync();
                            if (data?.Contains(DataFormat.File) == true) return null;
                            var text = data == null ? null : await data.TryGetTextAsync();
                            return text != null && Encoding.UTF8.GetByteCount(text) <= X11Clipboard.MaximumBytes ? text : null;
                        }
                        await sync.TickAsync(ReadHost, () => files != null ? Task.FromResult<string?>(null) : guest.ReadAsync(token),
                            async text => { if (Current()) await clipboard.SetTextAsync(text); },
                            async text => { if (Current()) await guest.WriteAsync(text, token); }, Current);
                        _clipboardStatus = Loc.Text("Sharing text with the selected Linux computer (both directions).");
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    // Never log clipboard contents, helper output, or exception messages carrying data.
                    System.Diagnostics.Trace.TraceWarning("Clipboard sharing failed: " + ex.GetType().Name);
                    _clipboardStatus = Loc.Text("Clipboard unavailable. Check the guest's X11 desktop and internet access for xclip installation.");
                    ready = false; sync = null;
                    await Task.Delay(15000, token);
                }
                await Task.Delay(500, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }
}
