#if !WINDOWS
using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using Automaton.Core.Interfaces;

namespace Automaton.Desktop.Services;

public sealed class LinuxWebViewService : IRuntimeWebViewService, IDisposable
{
    private Window? _window;
    private NativeWebView? _webView;
    private bool _isLoading;
    private string _readyState = "complete";
    private bool _isOpen;
    private bool _awaitingFirstPaint;

    public async Task<RuntimeWebViewState> OpenAsync(RuntimeWebViewOpenRequest request, CancellationToken cancellationToken = default)
    {
        return await Dispatcher.UIThread.InvokeAsync(() =>
        {
            EnsureWindow();

            if (!string.IsNullOrWhiteSpace(request.Title))
                _window!.Title = request.Title;

            if (!string.IsNullOrWhiteSpace(request.Url))
                _webView!.Navigate(new Uri(request.Url));
            else if (!string.IsNullOrWhiteSpace(request.Html))
                _webView!.NavigateToString(request.Html, new Uri("about:blank"));

            EnsureShown();
            return CreateState(isOpen: true);
        });
    }

    public async Task<RuntimeWebViewState> NavigateAsync(string url, CancellationToken cancellationToken = default)
    {
        return await Dispatcher.UIThread.InvokeAsync(() =>
        {
            EnsureWindow();
            _webView!.Navigate(new Uri(url));
            EnsureShown();
            return CreateState(isOpen: true);
        });
    }

    public async Task<RuntimeWebViewState> GetStateAsync(CancellationToken cancellationToken = default)
    {
        return await Dispatcher.UIThread.InvokeAsync(() => CreateState(isOpen: _isOpen));
    }

    public async Task<RuntimeWebViewEvalResult> ExecuteScriptAsync(string script, CancellationToken cancellationToken = default)
    {
        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            EnsureWindow();
            var rawJson = await _webView!.InvokeScript(script);
            return new RuntimeWebViewEvalResult
            {
                Url = _webView.Source?.ToString() ?? "about:blank",
                Title = _window!.Title ?? string.Empty,
                JsonResult = rawJson ?? "null"
            };
        });
    }

    public async Task<RuntimeWebViewSnapshot> SnapshotAsync(RuntimeWebViewSnapshotOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new RuntimeWebViewSnapshotOptions();
        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            EnsureWindow();
            const string script = """
                (() => JSON.stringify({
                    url: location.href,
                    title: document.title || "",
                    readyState: document.readyState || "",
                    html: document.documentElement ? document.documentElement.outerHTML : "",
                    text: document.body ? (document.body.innerText || "") : ""
                }))()
                """;

            var raw = await _webView!.InvokeScript(script);
            using var doc = JsonDocument.Parse(raw ?? "{}");
            var root = doc.RootElement;

            return new RuntimeWebViewSnapshot
            {
                Url = root.TryGetProperty("url", out var u) ? u.GetString() ?? "about:blank" : "about:blank",
                Title = root.TryGetProperty("title", out var t) ? t.GetString() ?? string.Empty : string.Empty,
                ReadyState = root.TryGetProperty("readyState", out var rs) ? rs.GetString() ?? string.Empty : string.Empty,
                Html = options.IncludeHtml && root.TryGetProperty("html", out var h) ? Trim(h.GetString(), options.MaxChars) : string.Empty,
                Text = options.IncludeText && root.TryGetProperty("text", out var tx) ? Trim(tx.GetString(), options.MaxChars) : string.Empty
            };
        });
    }

    public async Task<RuntimeWebViewState> CloseAsync(CancellationToken cancellationToken = default)
    {
        return await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_window != null && _isOpen)
            {
                _window.Hide();
                _isOpen = false;
            }
            return CreateState(isOpen: false);
        });
    }

    private void EnsureWindow()
    {
        if (_window != null)
            return;

        _webView = new NativeWebView();
        _webView.EnvironmentRequested += (_, args) =>
        {
            if (args is Avalonia.Platform.GtkWebViewEnvironmentRequestedEventArgs gtkArgs)
            {
                gtkArgs.ExperimentalOffscreen = true;
            }
        };
        _webView.NavigationStarted += (_, _) =>
        {
            _isLoading = true;
            _readyState = "loading";
        };
        _webView.NavigationCompleted += (_, _) =>
        {
            _isLoading = false;
            _readyState = "complete";

            // Show() usually runs before the page has loaded, so the frame that
            // comes up black is this one. Nudge once more now there is something
            // to paint - once per open, so navigating on does not jiggle the
            // window every time.
            if (_isOpen && _awaitingFirstPaint)
            {
                _awaitingFirstPaint = false;
                NudgeOffscreenSurface();
            }
        };

        _window = new Window
        {
            Title = "Automaton WebView",
            Width = 1200,
            Height = 820,
            Content = _webView,
            CanResize = true
        };
        _window.Closing += (_, e) =>
        {
            // Hide instead of close so the WebView can be reused
            e.Cancel = true;
            _window.Hide();
            _isOpen = false;
        };
    }

    private void EnsureShown()
    {
        if (_isOpen)
            return;

        _window!.Show();
        _isOpen = true;
        _awaitingFirstPaint = true;
        NudgeOffscreenSurface();
    }

    /// <summary>
    /// WebKitGTK's offscreen surface paints its first frame only once it is told
    /// its size changed. Until then the window is black - which is why resizing
    /// it by hand has always fixed it.
    /// </summary>
    /// <remarks>
    /// The previous version of this set Width to w + 1 and straight back to w
    /// inside a single callback. Width is a styled property applied at the next
    /// layout pass, so layout only ever saw w: the size never actually changed
    /// and no resize reached GTK, making the whole nudge a no-op. The two halves
    /// have to land in separate dispatcher turns for a real resize to happen.
    /// </remarks>
    private void NudgeOffscreenSurface()
    {
        var width = _window!.Width;
        if (double.IsNaN(width) || width <= 0)
        {
            width = _window.Bounds.Width;
        }

        if (double.IsNaN(width) || width <= 0)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (_window == null || !_isOpen) return;
            _window.Width = width + 1;

            Dispatcher.UIThread.Post(() =>
            {
                if (_window == null || !_isOpen) return;
                _window.Width = width;
            }, DispatcherPriority.Background);
        }, DispatcherPriority.Loaded);
    }

    private RuntimeWebViewState CreateState(bool isOpen) => new()
    {
        IsOpen = isOpen,
        IsLoading = _isLoading,
        ReadyState = _readyState,
        Url = _webView?.Source?.ToString() ?? "about:blank",
        Title = _window?.Title ?? string.Empty
    };

    private static string Trim(string? value, int maxChars)
    {
        var text = value ?? string.Empty;
        return text.Length <= maxChars ? text : text[..maxChars];
    }

    public void Dispose()
    {
        if (_window != null)
        {
            _window.Closing -= null;
            _window.Close();
            _window = null;
        }
        _webView = null;
    }
}
#endif
