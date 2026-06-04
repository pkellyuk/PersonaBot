#if WINDOWS
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json;
using Automaton.Core.Interfaces;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using WinForms = System.Windows.Forms;

namespace Automaton.Desktop.Services;

public sealed class DesktopRuntimeWebViewService : IRuntimeWebViewService
{
    private readonly object _syncRoot = new();
    private Task<BrowserHost>? _hostTask;

    public event Action<string>? WebMessageReceived;

    private void RaiseWebMessage(string m) => WebMessageReceived?.Invoke(m);

    public async Task<RuntimeWebViewState> OpenAsync(RuntimeWebViewOpenRequest request, CancellationToken cancellationToken = default)
    {
        var host = await EnsureHostAsync(cancellationToken);
        return await host.InvokeAsync(window => window.OpenAsync(request), cancellationToken);
    }

    public async Task<RuntimeWebViewState> NavigateAsync(string url, CancellationToken cancellationToken = default)
    {
        var host = await EnsureHostAsync(cancellationToken);
        return await host.InvokeAsync(window => window.NavigateAsync(url), cancellationToken);
    }

    public async Task<RuntimeWebViewEvalResult> ExecuteScriptAsync(string script, CancellationToken cancellationToken = default)
    {
        var host = await EnsureHostAsync(cancellationToken);
        return await host.InvokeAsync(window => window.ExecuteScriptAsync(script), cancellationToken);
    }

    public async Task<RuntimeWebViewState> GetStateAsync(CancellationToken cancellationToken = default)
    {
        var host = await EnsureHostAsync(cancellationToken);
        return await host.InvokeAsync(window => window.GetStateAsync(), cancellationToken);
    }

    public async Task<RuntimeWebViewSnapshot> SnapshotAsync(RuntimeWebViewSnapshotOptions? options = null, CancellationToken cancellationToken = default)
    {
        var host = await EnsureHostAsync(cancellationToken);
        return await host.InvokeAsync(window => window.SnapshotAsync(options ?? new RuntimeWebViewSnapshotOptions()), cancellationToken);
    }

    public async Task<RuntimeWebViewState> CloseAsync(CancellationToken cancellationToken = default)
    {
        var host = await EnsureHostAsync(cancellationToken);
        return await host.InvokeAsync(window => window.HideAsync(), cancellationToken);
    }

    private Task<BrowserHost> EnsureHostAsync(CancellationToken cancellationToken)
    {
        lock (_syncRoot)
        {
            _hostTask ??= BrowserHost.CreateAsync(RaiseWebMessage, cancellationToken);
            return _hostTask;
        }
    }

    private sealed class BrowserHost
    {
        private readonly BrowserWindow _window;

        private BrowserHost(BrowserWindow window)
        {
            _window = window;
        }

        public static Task<BrowserHost> CreateAsync(Action<string> onWebMessage, CancellationToken cancellationToken)
        {
            var ready = new TaskCompletionSource<BrowserHost>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try
                {
                    var window = new BrowserWindow(onWebMessage);
                    _ = window.Handle;
                    ready.TrySetResult(new BrowserHost(window));
                    WinForms.Application.Run(window);
                }
                catch (Exception ex)
                {
                    ready.TrySetException(ex);
                }
            })
            {
                IsBackground = true,
                Name = "AutomatonWebViewThread"
            };

            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();

            cancellationToken.Register(() => ready.TrySetCanceled(cancellationToken));
            return ready.Task;
        }

        public async Task<T> InvokeAsync<T>(Func<BrowserWindow, Task<T>> action, CancellationToken cancellationToken)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken));

            _window.BeginInvoke(new Action(async () =>
            {
                try
                {
                    var result = await action(_window);
                    tcs.TrySetResult(result);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            }));

            return await tcs.Task;
        }
    }

    private sealed class BrowserWindow : WinForms.Form
    {
        private readonly WebView2 _webView;
        private readonly Action<string>? _onWebMessage;
        private readonly TaskCompletionSource<bool> _initialized = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _initializationStarted;
        private bool _isLoading;
        private string _readyState = "complete";
        public BrowserWindow(Action<string>? onWebMessage)
        {
            _onWebMessage = onWebMessage;
            Text = "Automaton WebView";
            Width = 1200;
            Height = 820;
            StartPosition = WinForms.FormStartPosition.CenterScreen;

            _webView = new WebView2
            {
                Dock = WinForms.DockStyle.Fill
            };

            Controls.Add(_webView);
            FormClosing += OnFormClosing;
        }

        public async Task<RuntimeWebViewState> OpenAsync(RuntimeWebViewOpenRequest request)
        {
            await EnsureInitializedAsync();

            if (!Visible)
            {
                Show();
            }

            Activate();

            if (!string.IsNullOrWhiteSpace(request.Title))
            {
                Text = request.Title;
            }

            if (!string.IsNullOrWhiteSpace(request.Html))
            {
                NavigateToHtml(request.Html);
            }
            else if (!string.IsNullOrWhiteSpace(request.Url))
            {
                NavigateCore(request.Url);
            }
            else if (_webView.Source == null)
            {
                NavigateCore("about:blank");
            }

            return CreateState(isOpen: true);
        }

        public async Task<RuntimeWebViewState> NavigateAsync(string url)
        {
            await EnsureInitializedAsync();

            if (!Visible)
            {
                Show();
            }

            Activate();
            NavigateCore(url);
            return CreateState(isOpen: true);
        }

        public Task<RuntimeWebViewState> GetStateAsync()
        {
            return Task.FromResult(CreateState(isOpen: Visible));
        }

        public async Task<RuntimeWebViewEvalResult> ExecuteScriptAsync(string script)
        {
            await EnsureInitializedAsync();

            if (!Visible)
            {
                Show();
            }

            Activate();
            var rawJson = await _webView.CoreWebView2.ExecuteScriptAsync(script);

            return new RuntimeWebViewEvalResult
            {
                Url = _webView.Source?.ToString() ?? "about:blank",
                Title = string.IsNullOrWhiteSpace(Text) ? "Automaton WebView" : Text,
                JsonResult = rawJson
            };
        }

        public async Task<RuntimeWebViewSnapshot> SnapshotAsync(RuntimeWebViewSnapshotOptions options)
        {
            await EnsureInitializedAsync();

            var script = """
                (() => {
                    const root = document.documentElement;
                    const body = document.body;
                    return {
                        url: location.href,
                        title: document.title || "",
                        readyState: document.readyState || "",
                        html: root ? root.outerHTML : "",
                        text: body ? (body.innerText || "") : ""
                    };
                })();
                """;

            var raw = await _webView.CoreWebView2.ExecuteScriptAsync(script);
            using var document = JsonDocument.Parse(raw);
            var root = document.RootElement;

            var snapshot = new RuntimeWebViewSnapshot
            {
                Url = root.TryGetProperty("url", out var url) ? url.GetString() ?? "about:blank" : "about:blank",
                Title = root.TryGetProperty("title", out var title) ? title.GetString() ?? string.Empty : string.Empty,
                ReadyState = root.TryGetProperty("readyState", out var readyState) ? readyState.GetString() ?? string.Empty : string.Empty,
                Html = options.IncludeHtml && root.TryGetProperty("html", out var html)
                    ? TrimToLength(html.GetString(), options.MaxChars)
                    : string.Empty,
                Text = options.IncludeText && root.TryGetProperty("text", out var text)
                    ? TrimToLength(text.GetString(), options.MaxChars)
                    : string.Empty
            };

            if (!string.IsNullOrWhiteSpace(snapshot.Title))
            {
                Text = snapshot.Title;
            }

            return snapshot;
        }

        public Task<RuntimeWebViewState> HideAsync()
        {
            Hide();
            return Task.FromResult(CreateState(isOpen: false));
        }

        private async Task EnsureInitializedAsync()
        {
            if (_initialized.Task.IsCompletedSuccessfully)
            {
                return;
            }

            if (!_initialized.Task.IsCompleted && !_initializationStarted)
            {
                _initializationStarted = true;

                try
                {
                    EnsureWindowAndControlHandles();

                    var userDataFolder = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "Automaton",
                        "WebView2");

                    Directory.CreateDirectory(userDataFolder);

                    var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: userDataFolder);
                    await _webView.EnsureCoreWebView2Async(environment);
                    _webView.CoreWebView2.WebMessageReceived += (_, e) =>
                    {
                        string msg;
                        try { msg = e.TryGetWebMessageAsString() ?? string.Empty; }
                        catch { msg = e.WebMessageAsJson ?? string.Empty; }
                        _onWebMessage?.Invoke(msg);
                    };
                    _webView.CoreWebView2.NavigationStarting += (_, _) =>
                    {
                        _isLoading = true;
                        _readyState = "loading";
                    };
                    _webView.CoreWebView2.NavigationCompleted += (_, args) =>
                    {
                        _isLoading = false;
                        _readyState = args.IsSuccess ? "complete" : "error";
                    };
                    _webView.CoreWebView2.DocumentTitleChanged += (_, _) =>
                    {
                        if (!string.IsNullOrWhiteSpace(_webView.CoreWebView2.DocumentTitle))
                        {
                            Text = _webView.CoreWebView2.DocumentTitle;
                        }
                    };
                    _initialized.TrySetResult(true);
                }
                catch (Exception ex)
                {
                    _initialized.TrySetException(ex);
                    throw;
                }
            }

            await _initialized.Task;
        }

        private void EnsureWindowAndControlHandles()
        {
            if (!IsHandleCreated)
            {
                _ = Handle;
            }

            if (!_webView.IsHandleCreated)
            {
                _webView.CreateControl();
                if (!_webView.IsHandleCreated)
                {
                    throw new InvalidOperationException("The desktop webview control handle could not be created.");
                }
            }
        }

        private void NavigateCore(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                throw new ArgumentException("url must be an absolute URI");
            }

            _webView.CoreWebView2.Navigate(uri.ToString());
        }

        private void NavigateToHtml(string html)
        {
            _isLoading = true;
            _readyState = "loading";
            _webView.NavigateToString(html);
        }

        private RuntimeWebViewState CreateState(bool isOpen)
        {
            return new RuntimeWebViewState
            {
                IsOpen = isOpen,
                IsLoading = _isLoading,
                ReadyState = _readyState,
                Url = _webView.Source?.ToString() ?? "about:blank",
                Title = string.IsNullOrWhiteSpace(Text) ? "Automaton WebView" : Text
            };
        }

        private void OnFormClosing(object? sender, WinForms.FormClosingEventArgs e)
        {
            e.Cancel = true;
            Hide();
        }

        private static string TrimToLength(string? value, int maxChars)
        {
            var text = value ?? string.Empty;
            if (text.Length <= maxChars)
            {
                return text;
            }

            return text[..maxChars];
        }
    }
}
#else
using System;
using System.Threading;
using System.Threading.Tasks;
using Automaton.Core.Interfaces;

namespace Automaton.Desktop.Services;

public sealed class DesktopRuntimeWebViewService : IRuntimeWebViewService
{
    public Task<RuntimeWebViewState> OpenAsync(RuntimeWebViewOpenRequest request, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("WebView is not supported on this platform");

    public Task<RuntimeWebViewState> NavigateAsync(string url, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("WebView is not supported on this platform");

    public Task<RuntimeWebViewEvalResult> ExecuteScriptAsync(string script, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("WebView is not supported on this platform");

    public Task<RuntimeWebViewState> GetStateAsync(CancellationToken cancellationToken = default)
        => throw new NotSupportedException("WebView is not supported on this platform");

    public Task<RuntimeWebViewSnapshot> SnapshotAsync(RuntimeWebViewSnapshotOptions? options = null, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("WebView is not supported on this platform");

    public Task<RuntimeWebViewState> CloseAsync(CancellationToken cancellationToken = default)
        => throw new NotSupportedException("WebView is not supported on this platform");
}
#endif
