#if !WINDOWS
using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Automaton.Core.Interfaces;

namespace Automaton.Desktop.Services;

public sealed class LinuxWebViewService : IRuntimeWebViewService, IDisposable
{
    private NativeWebDialog? _dialog;
    private bool _isLoading;
    private string _readyState = "complete";
    private bool _isOpen;

    public async Task<RuntimeWebViewState> OpenAsync(RuntimeWebViewOpenRequest request, CancellationToken cancellationToken = default)
    {
        return await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var dialog = EnsureDialog();

            if (!string.IsNullOrWhiteSpace(request.Title))
                dialog.Title = request.Title;

            if (!string.IsNullOrWhiteSpace(request.Url))
                dialog.Navigate(new Uri(request.Url));
            else if (!string.IsNullOrWhiteSpace(request.Html))
                dialog.NavigateToString(request.Html, new Uri("about:blank"));

            EnsureShown(dialog);
            return CreateState(isOpen: true);
        });
    }

    public async Task<RuntimeWebViewState> NavigateAsync(string url, CancellationToken cancellationToken = default)
    {
        return await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var dialog = EnsureDialog();
            dialog.Navigate(new Uri(url));
            EnsureShown(dialog);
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
            var dialog = EnsureDialog();
            var rawJson = await dialog.InvokeScript(script);
            return new RuntimeWebViewEvalResult
            {
                Url = dialog.Source?.ToString() ?? "about:blank",
                Title = dialog.Title ?? string.Empty,
                JsonResult = rawJson ?? "null"
            };
        });
    }

    public async Task<RuntimeWebViewSnapshot> SnapshotAsync(RuntimeWebViewSnapshotOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new RuntimeWebViewSnapshotOptions();
        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var dialog = EnsureDialog();
            const string script = """
                (() => JSON.stringify({
                    url: location.href,
                    title: document.title || "",
                    readyState: document.readyState || "",
                    html: document.documentElement ? document.documentElement.outerHTML : "",
                    text: document.body ? (document.body.innerText || "") : ""
                }))()
                """;

            var raw = await dialog.InvokeScript(script);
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
            if (_dialog != null && _isOpen)
            {
                _dialog.Close();
                _isOpen = false;
            }
            return CreateState(isOpen: false);
        });
    }

    private NativeWebDialog EnsureDialog()
    {
        if (_dialog != null)
            return _dialog;

        _dialog = new NativeWebDialog
        {
            Title = "Automaton WebView",
            CanUserResize = true
        };
        _dialog.Resize(1200, 820);

        _dialog.NavigationStarted += (_, _) =>
        {
            _isLoading = true;
            _readyState = "loading";
        };
        _dialog.NavigationCompleted += (_, _) =>
        {
            _isLoading = false;
            _readyState = "complete";
        };
        _dialog.Closing += (_, _) => _isOpen = false;

        return _dialog;
    }

    private void EnsureShown(NativeWebDialog dialog)
    {
        if (_isOpen)
            return;

        var owner = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (owner != null)
            dialog.Show(owner);
        else
            dialog.Show();

        _isOpen = true;
    }

    private RuntimeWebViewState CreateState(bool isOpen) => new()
    {
        IsOpen = isOpen,
        IsLoading = _isLoading,
        ReadyState = _readyState,
        Url = _dialog?.Source?.ToString() ?? "about:blank",
        Title = _dialog?.Title ?? string.Empty
    };

    private static string Trim(string? value, int maxChars)
    {
        var text = value ?? string.Empty;
        return text.Length <= maxChars ? text : text[..maxChars];
    }

    public void Dispose()
    {
        _dialog?.Dispose();
        _dialog = null;
    }
}
#endif
