#if !WINDOWS
using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using Automaton.Core.Services;
using Automaton.UI.Surfaces;

namespace Automaton.Desktop.Controls;

/// <summary>
/// Linux/GTK implementation of <see cref="IEmbeddedWebChatHost"/>, backed by
/// Avalonia's <see cref="NativeWebView"/> (the same WebKitGTK control used by
/// <see cref="Services.LinuxWebViewService"/>). Unlike the Windows
/// <c>EmbeddedWebView2Host</c> this needs no <c>NativeControlHost</c> or manual
/// HWND/DPI bounds math — <see cref="NativeWebView"/> is itself an Avalonia
/// control that Avalonia lays out.
///
/// The host↔web bridge is wire-compatible with the WebView2 host: Avalonia's GTK
/// backend injects the same <c>window.chrome.webview.postMessage</c> shim, which
/// surfaces here via <see cref="NativeWebView.WebMessageReceived"/>, and pushes
/// run through <see cref="NativeWebView.InvokeScript"/>. The bundled
/// WebChatShell.html therefore needs no platform changes.
/// </summary>
public sealed class LinuxEmbeddedWebChatHost : IEmbeddedWebChatHost
{
    private readonly NativeWebView _webView;
    // Completes after the first navigation finishes, by which point the shell's
    // synchronous <script> has defined window.automaton. Push/Reset await this.
    private readonly TaskCompletionSource<bool> _ready =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _shellRequested;

    public Control Control => _webView;
    public event Action<string>? MessageReceived;

    static LinuxEmbeddedWebChatHost()
    {
        // WebKitGTK's default DMABUF renderer fails to allocate GBM buffers on
        // some drivers / VMs ("Failed to create GBM buffer ... Invalid argument"),
        // which leaves the embedded view blank or spamming errors. Force the SHM
        // fallback. Must be set before WebKit initializes (i.e. before any
        // NativeWebView is created), so do it in the static ctor.
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WEBKIT_DISABLE_DMABUF_RENDERER")))
        {
            Environment.SetEnvironmentVariable("WEBKIT_DISABLE_DMABUF_RENDERER", "1");
        }
    }

    public LinuxEmbeddedWebChatHost()
    {
        _webView = new NativeWebView();

        // In-tree embedding on WebKitGTK uses Avalonia's offscreen renderer (the
        // NativeControlHost scenario isn't available on GTK). Drag-to-select is
        // unavailable in that mode, but the shell's per-message Copy buttons route
        // text through the host clipboard instead, so offscreen is the right
        // choice — it's the render path that embeds reliably in the pane.
        _webView.EnvironmentRequested += (_, args) =>
        {
            if (args is Avalonia.Platform.GtkWebViewEnvironmentRequestedEventArgs gtkArgs)
            {
                gtkArgs.ExperimentalOffscreen = true;
            }
        };

        _webView.WebMessageReceived += (_, e) =>
        {
            MessageReceived?.Invoke(e.Body ?? string.Empty);
        };

        _webView.NavigationCompleted += (_, _) => _ready.TrySetResult(true);

        // The webview adapter is created lazily once the control is in the visual
        // tree, so defer the auto-load until then.
        _webView.AttachedToVisualTree += (_, _) => _ = AutoLoadEmbeddedShellAsync();
    }

    private async Task AutoLoadEmbeddedShellAsync()
    {
        if (_shellRequested)
        {
            return;
        }
        _shellRequested = true;

        try
        {
            await using var stream = typeof(LinuxEmbeddedWebChatHost).Assembly
                .GetManifestResourceStream("WebChatShell.html");
            if (stream is null)
            {
                AutomatonDebug.Log("[LinuxEmbeddedWebChatHost] WebChatShell.html resource not found");
                return;
            }

            using var reader = new StreamReader(stream);
            var html = await reader.ReadToEndAsync();
            await Dispatcher.UIThread.InvokeAsync(() =>
                _webView.NavigateToString(MarkHosted(html), new Uri("about:blank")));
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[LinuxEmbeddedWebChatHost] embedded shell auto-load failed: {ex.Message}");
        }
    }

    public async Task LoadShellAsync(string html)
    {
        _shellRequested = true;
        await Dispatcher.UIThread.InvokeAsync(() =>
            _webView.NavigateToString(MarkHosted(html), new Uri("about:blank")));
    }

    // The shell decides whether to show its own composer / run the canned demo by
    // checking for the host bridge. On WebView2 that bridge (window.chrome.webview)
    // exists synchronously; on GTK/WebKit it is injected only after the page's
    // scripts run, so we instead inject an explicit flag the shell reads at load.
    private static string MarkHosted(string html)
    {
        const string flag = "<script>window.__AUTOMATON_HOSTED__=true;</script>";
        var idx = html.IndexOf("<head>", StringComparison.OrdinalIgnoreCase);
        return idx >= 0
            ? html.Insert(idx + "<head>".Length, flag)
            : flag + html;
    }

    public async Task PushAsync(string bridgeJson)
    {
        await _ready.Task;
        await Dispatcher.UIThread.InvokeAsync(async () =>
            await _webView.InvokeScript($"window.automaton.applyEvent({bridgeJson});"));
    }

    public async Task ResetAsync()
    {
        await _ready.Task;
        await Dispatcher.UIThread.InvokeAsync(async () =>
            await _webView.InvokeScript("window.automaton.reset();"));
    }
}
#endif
