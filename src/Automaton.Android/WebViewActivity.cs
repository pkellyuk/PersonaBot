using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Views;
using Android.Webkit;
using Automaton.Core.Interfaces;

namespace Automaton.Android;

[Activity(
    Label = "Automaton Browser",
    Theme = "@style/MyTheme.NoActionBar",
    LaunchMode = LaunchMode.SingleTask,
    Exported = false,
    WindowSoftInputMode = SoftInput.AdjustResize | SoftInput.StateHidden,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode | ConfigChanges.SmallestScreenSize)]
public class WebViewActivity : Activity
{
    private WebView? _webView;
    private string _title = "Automaton WebView";

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);

        _webView = new WebView(this);
        _webView.LayoutParameters = new ViewGroup.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.MatchParent);

        var settings = _webView.Settings;
        settings.JavaScriptEnabled = true;
        settings.DomStorageEnabled = true;
        settings.AllowContentAccess = true;
        settings.AllowFileAccess = true;
        settings.LoadWithOverviewMode = true;
        settings.UseWideViewPort = true;
        settings.BuiltInZoomControls = false;
        settings.DisplayZoomControls = false;

        _webView.SetWebViewClient(new AutomatonWebViewClient(this));
        _webView.SetWebChromeClient(new AutomatonWebChromeClient(this));

        SetContentView(_webView);
        AndroidWebViewCoordinator.RegisterActivity(this);

        var pending = AndroidWebViewCoordinator.ConsumePendingCommand();
        if (pending != null)
        {
            _ = ApplyPendingCommandAsync(pending);
        }
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        var pending = AndroidWebViewCoordinator.ConsumePendingCommand();
        if (pending != null)
        {
            _ = ApplyPendingCommandAsync(pending);
        }
    }

    protected override void OnDestroy()
    {
        AndroidWebViewCoordinator.UnregisterActivity(this);

        if (_webView != null)
        {
            _webView.StopLoading();
            _webView.SetWebViewClient(null!);
            _webView.SetWebChromeClient(null!);
            _webView.Destroy();
            _webView = null;
        }

        base.OnDestroy();
    }

    public Task<T> InvokeOnUiAsync<T>(Func<WebViewActivity, Task<T>> action, CancellationToken cancellationToken = default)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken));

        RunOnUiThread(async () =>
        {
            try
            {
                var result = await action(this);
                tcs.TrySetResult(result);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });

        return tcs.Task;
    }

    public async Task<RuntimeWebViewEvalResult> ExecuteScriptAsync(string script)
    {
        EnsureWebView();
        var raw = await EvaluateJavascriptAsync(script);
        return new RuntimeWebViewEvalResult
        {
            Url = _webView!.Url ?? "about:blank",
            Title = _title,
            JsonResult = raw ?? "null"
        };
    }

    public async Task<RuntimeWebViewSnapshot> SnapshotAsync(RuntimeWebViewSnapshotOptions options)
    {
        EnsureWebView();
        var script = """
            (() => JSON.stringify({
                url: location.href,
                title: document.title || "",
                readyState: document.readyState || "",
                html: document.documentElement ? document.documentElement.outerHTML : "",
                text: document.body ? (document.body.innerText || "") : ""
            }))();
            """;

        var raw = await EvaluateJavascriptAsync(script);
        var json = DecodeJavascriptResult(raw);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        return new RuntimeWebViewSnapshot
        {
            Url = root.TryGetProperty("url", out var url) ? url.GetString() ?? "about:blank" : "about:blank",
            Title = root.TryGetProperty("title", out var title) ? title.GetString() ?? _title : _title,
            ReadyState = root.TryGetProperty("readyState", out var readyState) ? readyState.GetString() ?? "complete" : "complete",
            Html = options.IncludeHtml && root.TryGetProperty("html", out var html) ? TrimToLength(html.GetString(), options.MaxChars) : string.Empty,
            Text = options.IncludeText && root.TryGetProperty("text", out var text) ? TrimToLength(text.GetString(), options.MaxChars) : string.Empty
        };
    }

    public void CloseWebView()
    {
        Finish();
    }

    internal void UpdateNavigationState(bool isLoading, string readyState)
    {
        AndroidWebViewCoordinator.UpdateState(state =>
        {
            state.IsOpen = true;
            state.IsLoading = isLoading;
            state.ReadyState = readyState;
            state.Url = _webView?.Url ?? state.Url;
            state.Title = _title;
            return state;
        });
    }

    internal void UpdateTitle(string? title)
    {
        if (!string.IsNullOrWhiteSpace(title))
        {
            _title = title!;
            Title = _title;
        }

        AndroidWebViewCoordinator.UpdateState(state =>
        {
            state.Title = _title;
            state.Url = _webView?.Url ?? state.Url;
            return state;
        });
    }

    private async Task ApplyPendingCommandAsync(AndroidWebViewCoordinator.PendingCommand command)
    {
        EnsureWebView();

        if (command.OpenRequest != null)
        {
            var request = command.OpenRequest;
            if (!string.IsNullOrWhiteSpace(request.Title))
            {
                UpdateTitle(request.Title);
            }

            if (!string.IsNullOrWhiteSpace(request.Html))
            {
                UpdateNavigationState(isLoading: true, readyState: "loading");
                _webView!.LoadDataWithBaseURL(null, request.Html, "text/html", "utf-8", null);
                return;
            }

            if (!string.IsNullOrWhiteSpace(request.Url))
            {
                UpdateNavigationState(isLoading: true, readyState: "loading");
                _webView!.LoadUrl(request.Url);
                return;
            }
        }

        if (!string.IsNullOrWhiteSpace(command.NavigateUrl))
        {
            UpdateNavigationState(isLoading: true, readyState: "loading");
            _webView!.LoadUrl(command.NavigateUrl);
        }

        await Task.CompletedTask;
    }

    private Task<string?> EvaluateJavascriptAsync(string script)
    {
        EnsureWebView();
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _webView!.EvaluateJavascript(script, new StringValueCallback(value => tcs.TrySetResult(value)));
        return tcs.Task;
    }

    private void EnsureWebView()
    {
        if (_webView == null)
        {
            throw new InvalidOperationException("Android webview is not initialized.");
        }
    }

    private static string DecodeJavascriptResult(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw == "null")
        {
            return "{}";
        }

        try
        {
            return JsonSerializer.Deserialize<string>(raw) ?? "{}";
        }
        catch
        {
            return raw;
        }
    }

    private static string TrimToLength(string? value, int maxChars)
    {
        var text = value ?? string.Empty;
        return text.Length <= maxChars ? text : text[..maxChars];
    }

    private sealed class AutomatonWebViewClient : WebViewClient
    {
        private readonly WebViewActivity _activity;

        public AutomatonWebViewClient(WebViewActivity activity)
        {
            _activity = activity;
        }

        public override void OnPageStarted(WebView? view, string? url, global::Android.Graphics.Bitmap? favicon)
        {
            base.OnPageStarted(view, url, favicon);
            _activity.UpdateNavigationState(isLoading: true, readyState: "loading");
        }

        public override void OnPageFinished(WebView? view, string? url)
        {
            base.OnPageFinished(view, url);
            _activity.UpdateNavigationState(isLoading: false, readyState: "complete");
        }

        public override void OnReceivedError(WebView? view, IWebResourceRequest? request, WebResourceError? error)
        {
            base.OnReceivedError(view, request, error);
            _activity.UpdateNavigationState(isLoading: false, readyState: "error");
        }
    }

    private sealed class AutomatonWebChromeClient : WebChromeClient
    {
        private readonly WebViewActivity _activity;

        public AutomatonWebChromeClient(WebViewActivity activity)
        {
            _activity = activity;
        }

        public override void OnReceivedTitle(WebView? view, string? title)
        {
            base.OnReceivedTitle(view, title);
            _activity.UpdateTitle(title);
        }
    }

    private sealed class StringValueCallback : Java.Lang.Object, IValueCallback
    {
        private readonly Action<string?> _callback;

        public StringValueCallback(Action<string?> callback)
        {
            _callback = callback;
        }

        public void OnReceiveValue(Java.Lang.Object? value)
        {
            _callback(value?.ToString());
        }
    }
}
