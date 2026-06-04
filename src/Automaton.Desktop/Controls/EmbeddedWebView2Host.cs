#if WINDOWS
using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;
using Automaton.Core.Services;
using Automaton.UI.Surfaces;

namespace Automaton.Desktop.Controls;

public sealed class EmbeddedWebView2Host : NativeControlHost, IEmbeddedWebChatHost
{
    private CoreWebView2Controller? _controller;
    private readonly TaskCompletionSource<bool> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Control Control => this;
    public event Action<string>? MessageReceived;

    public EmbeddedWebView2Host()
    {
        this.PropertyChanged += (s, e) => { if (e.Property == BoundsProperty) UpdateBounds(); };
    }

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        var handle = base.CreateNativeControlCore(parent);
        _ = InitAsync(handle.Handle);
        return handle;
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        try { _controller?.Close(); } catch { }
        _controller = null;
        base.DestroyNativeControlCore(control);
    }

    private async Task InitAsync(IntPtr hwnd)
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Automaton", "WebView2");
            Directory.CreateDirectory(dir);
            var env = await CoreWebView2Environment.CreateAsync(userDataFolder: dir);
            var controller = await env.CreateCoreWebView2ControllerAsync(hwnd);
            controller.IsVisible = true;
            controller.CoreWebView2.WebMessageReceived += (_, e) =>
            {
                string msg;
                try { msg = e.TryGetWebMessageAsString() ?? string.Empty; }
                catch { msg = e.WebMessageAsJson ?? string.Empty; }
                MessageReceived?.Invoke(msg);
            };
            _controller = controller;
            UpdateBounds();
            _ready.TrySetResult(true);

            // Auto-load the bundled WebChatShell so the embedded view is
            // useful as soon as it becomes ready. Explicit callers can still
            // call LoadShellAsync to override this default content.
            try
            {
                await LoadEmbeddedShellAsync();
            }
            catch (Exception shellEx)
            {
                AutomatonDebug.Log($"[EmbeddedWebView2Host] embedded shell auto-load failed: {shellEx.Message}");
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[EmbeddedWebView2Host] init failed: {ex.Message}");
            _ready.TrySetException(ex);
        }
    }

    private async Task LoadEmbeddedShellAsync()
    {
        await _ready.Task;
        string html;
        await using (var stream = typeof(EmbeddedWebView2Host).Assembly
            .GetManifestResourceStream("WebChatShell.html"))
        {
            if (stream is null)
            {
                AutomatonDebug.Log("[EmbeddedWebView2Host] WebChatShell.html resource not found");
                return;
            }

            using var reader = new StreamReader(stream);
            html = await reader.ReadToEndAsync();
        }

        await Dispatcher.UIThread.InvokeAsync(() => _controller!.CoreWebView2.NavigateToString(html));
    }

    private void UpdateBounds()
    {
        if (_controller is null) return;
        // this.Bounds is in device-independent pixels; the WebView2 controller's
        // Bounds (and the underlying child HWND) are in PHYSICAL pixels. On a
        // scaled display (e.g. 4K @ 150%) using DIPs would size the view to
        // width/scale and leave the pane partly uncovered, so multiply by the
        // top-level render scaling.
        var scale = Avalonia.Controls.TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
        var b = this.Bounds;
        var w = Math.Max(0, (int)(b.Width * scale));
        var h = Math.Max(0, (int)(b.Height * scale));
        _controller.Bounds = new System.Drawing.Rectangle(0, 0, w, h);
    }

    public async Task LoadShellAsync(string html)
    {
        await _ready.Task;
        await Dispatcher.UIThread.InvokeAsync(() => _controller!.CoreWebView2.NavigateToString(html));
    }

    public async Task PushAsync(string bridgeJson)
    {
        await _ready.Task;
        await Dispatcher.UIThread.InvokeAsync(async () =>
            await _controller!.CoreWebView2.ExecuteScriptAsync($"window.automaton.applyEvent({bridgeJson});"));
    }

    public async Task ResetAsync()
    {
        await _ready.Task;
        await Dispatcher.UIThread.InvokeAsync(async () =>
            await _controller!.CoreWebView2.ExecuteScriptAsync("window.automaton.reset();"));
    }
}
#endif
