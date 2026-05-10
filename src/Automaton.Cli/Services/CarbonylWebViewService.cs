using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Automaton.Core.Interfaces;
using Automaton.Core.Services;
using PuppeteerSharp;

namespace Automaton.Cli.Services;

/// <summary>
/// A WebView service implementation that uses PuppeteerSharp (Chrome headless) 
/// to provide browser automation capabilities in the Terminal CLI.
/// 
/// This is inspired by Carbonyl (Chromium in terminal) but uses Chrome headless
/// with CDP for programmatic control instead of terminal rendering.
/// </summary>
public sealed class CarbonylWebViewService : IRuntimeWebViewService, IDisposable
{
    private IBrowser? _browser;
    private IPage? _page;
    private bool _disposed;
    private readonly object _lock = new();
    private int _debugPort = 9222;

    public CarbonylWebViewService()
    {
        // Initialize PuppeteerSharp - this downloads Chrome if needed
        _ = new BrowserFetcher();
    }

    public async Task<RuntimeWebViewState> OpenAsync(RuntimeWebViewOpenRequest request, CancellationToken cancellationToken = default)
    {
        EnsureNotDisposed();

        await EnsureBrowserAsync(cancellationToken);
        
        if (_page != null)
        {
            await _page.CloseAsync();
        }

        _page = await _browser!.NewPageAsync();
        
        if (!string.IsNullOrWhiteSpace(request.Url))
        {
            await _page.GoToAsync(request.Url, waitUntil: WaitUntilNavigation.Load);
        }
        else if (!string.IsNullOrWhiteSpace(request.Html))
        {
            await _page.SetContentAsync(request.Html);
        }

        return await GetStateAsync(cancellationToken);
    }

    public async Task<RuntimeWebViewState> NavigateAsync(string url, CancellationToken cancellationToken = default)
    {
        EnsureNotDisposed();
        
        if (_page == null)
        {
            return new RuntimeWebViewState { IsOpen = false };
        }

        await _page.GoToAsync(url, waitUntil: WaitUntilNavigation.Load);
        return await GetStateAsync(cancellationToken);
    }

    public async Task<RuntimeWebViewState> GetStateAsync(CancellationToken cancellationToken = default)
    {
        EnsureNotDisposed();

        if (_page == null || _browser == null || !_browser.IsConnected)
        {
            return new RuntimeWebViewState { IsOpen = false };
        }

        try
        {
            var url = _page.Url;
            var title = await _page.GetTitleAsync();
            var isLoading = !_page.IsClosed;

            return new RuntimeWebViewState
            {
                IsOpen = true,
                IsLoading = isLoading,
                ReadyState = "complete",
                Url = url ?? "about:blank",
                Title = title ?? "Untitled"
            };
        }
        catch
        {
            return new RuntimeWebViewState { IsOpen = false };
        }
    }

    public async Task<RuntimeWebViewEvalResult> ExecuteScriptAsync(string script, CancellationToken cancellationToken = default)
    {
        EnsureNotDisposed();

        if (_page == null)
        {
            return new RuntimeWebViewEvalResult { Url = "about:blank", JsonResult = "null" };
        }

        try
        {
            var url = _page.Url;
            var title = await _page.GetTitleAsync();
            var result = await _page.EvaluateFunctionAsync<string>($"() => {script}");

            return new RuntimeWebViewEvalResult
            {
                Url = url ?? "about:blank",
                Title = title ?? "Untitled",
                JsonResult = result ?? "null"
            };
        }
        catch (Exception ex)
        {
            return new RuntimeWebViewEvalResult
            {
                Url = _page.Url ?? "about:blank",
                JsonResult = $"/* Error: {ex.Message} */ null"
            };
        }
    }

    public async Task<RuntimeWebViewSnapshot> SnapshotAsync(RuntimeWebViewSnapshotOptions? options = null, CancellationToken cancellationToken = default)
    {
        EnsureNotDisposed();
        options ??= new RuntimeWebViewSnapshotOptions();

        if (_page == null)
        {
            return new RuntimeWebViewSnapshot();
        }

        try
        {
            var url = _page.Url;
            var title = await _page.GetTitleAsync();
            var html = options.IncludeHtml ? await _page.GetContentAsync() : string.Empty;
            var text = options.IncludeText 
                ? await _page.EvaluateFunctionAsync<string>("() => document.body.innerText")
                : string.Empty;

            if (text.Length > options.MaxChars)
            {
                text = text[..options.MaxChars] + "...";
            }

            return new RuntimeWebViewSnapshot
            {
                Url = url ?? "about:blank",
                Title = title ?? "Untitled",
                ReadyState = "complete",
                Html = html,
                Text = text
            };
        }
        catch
        {
            return new RuntimeWebViewSnapshot();
        }
    }

    public async Task<RuntimeWebViewState> CloseAsync(CancellationToken cancellationToken = default)
    {
        EnsureNotDisposed();

        if (_page != null)
        {
            await _page.CloseAsync();
            _page = null;
        }

        return new RuntimeWebViewState { IsOpen = false };
    }

    private async Task EnsureBrowserAsync(CancellationToken cancellationToken)
    {
        if (_browser != null && _browser.IsConnected)
        {
            return;
        }

        // Clean up existing browser if needed
        if (_browser != null)
        {
            try
            {
                await _browser.CloseAsync();
            }
            catch (Exception ex) { AutomatonDebug.LogError("Exception in EnsureBrowserAsync(): " + ex.Message + ex.InnerException + ex.StackTrace); }
            _browser = null;
        }

        // Find available port
        _debugPort = FindAvailablePort();

        // Launch Chrome headless
        var launchOptions = new LaunchOptions
        {
            Headless = true,
            Args = new[]
            {
                $"--remote-debugging-port={_debugPort}",
                "--no-sandbox",
                "--disable-setuid-sandbox",
                "--disable-dev-shm-usage",
                "--disable-gpu",
                "--disable-software-rasterizer"
            },
            ExecutablePath = GetChromePath()
        };

        _browser = await Puppeteer.LaunchAsync(launchOptions);
    }

    private static string GetChromePath()
    {
        // Try system Chrome first
        var paths = new[]
        {
            "/usr/bin/google-chrome",
            "/usr/bin/google-chrome-stable",
            "/usr/bin/chromium",
            "/usr/bin/chromium-browser",
            "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome"
        };

        foreach (var path in paths)
        {
            if (File.Exists(path))
            {
                return path;
            }
        }

        // PuppeteerSharp will download its own Chrome if not found
        return string.Empty;
    }

    private static int FindAvailablePort()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private void EnsureNotDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(CarbonylWebViewService));
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        try
        {
            _page?.CloseAsync().Wait(TimeSpan.FromSeconds(2));
        }
        catch (Exception ex) { AutomatonDebug.LogError("Exception in Dispose(): " + ex.Message + ex.InnerException + ex.StackTrace); }

        try
        {
            _browser?.CloseAsync().Wait(TimeSpan.FromSeconds(5));
        }
        catch (Exception ex) { AutomatonDebug.LogError("Exception in Dispose(): " + ex.Message + ex.InnerException + ex.StackTrace); }

        _page = null;
        _browser = null;

        GC.SuppressFinalize(this);
    }
}
