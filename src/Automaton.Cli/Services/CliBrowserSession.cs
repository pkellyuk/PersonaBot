using System.Diagnostics;
using Automaton.Core.Interfaces;
using Automaton.Core.Services;
using PuppeteerSharp;

namespace Automaton.Cli.Services;

internal interface ICliBrowserSession : IAsyncDisposable
{
    bool IsConnected { get; }
    Task<RuntimeWebViewState> OpenAsync(RuntimeWebViewOpenRequest request);
    Task<RuntimeWebViewState> NavigateAsync(string url);
    Task<RuntimeWebViewState> StateAsync();
    Task<RuntimeWebViewEvalResult> EvaluateAsync(string script);
    Task<RuntimeWebViewSnapshot> SnapshotAsync(RuntimeWebViewSnapshotOptions options);
    Task AbortAsync();
}

internal sealed class CliBrowserSession(CliOwnedProcess process, IBrowser browser, string profile) : ICliBrowserSession
{
    private IPage? _page;
    private readonly object _sync = new();
    private Task? _dispose;
    public bool IsConnected => browser.IsConnected && !process.Completion.IsCompleted;
    internal static async Task<ICliBrowserSession> StartAsync(CliProcessHost host, CancellationToken token)
    {
        var config = CliBrowserConfiguration.Resolve();
        var profile = Path.Combine(AutomatonPaths.HomeDirectory, "browser-profiles", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(profile);
        CliOwnedProcess? process = null;
        Task<IBrowser>? connecting = null;
        try
        {
            var start = new ProcessStartInfo(config.Executable) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            foreach (var arg in new[] { "--headless=new", "--remote-debugging-address=127.0.0.1", "--remote-debugging-port=0", "--user-data-dir=" + profile,
                         "--no-first-run", "--no-default-browser-check", "--disable-background-networking", "--disable-extensions" }) start.ArgumentList.Add(arg);
            if (config.SandboxDisabled) { start.ArgumentList.Add("--no-sandbox"); start.ArgumentList.Add("--disable-setuid-sandbox"); }
            start.ArgumentList.Add("about:blank");
            process = host.Start(start, token);
            string? endpoint = null;
            while (endpoint == null)
            {
                token.ThrowIfCancellationRequested();
                if (process.Completion.IsCompleted) { await process.Completion.ConfigureAwait(false); throw new IOException("Browser exited before its debugging endpoint was ready: " + process.Stderr.Text); }
                try
                {
                    var lines = await File.ReadAllLinesAsync(Path.Combine(profile, "DevToolsActivePort"), token).ConfigureAwait(false);
                    if (lines.Length >= 2 && int.TryParse(lines[0], out var port) && port is > 0 and <= 65535 && lines[1].StartsWith("/devtools/browser/", StringComparison.Ordinal))
                        endpoint = $"ws://127.0.0.1:{port}{lines[1]}";
                }
                catch (IOException) { }
                if (endpoint == null) await Task.Delay(25, token).ConfigureAwait(false);
            }
            connecting = Puppeteer.ConnectAsync(new ConnectOptions { BrowserWSEndpoint = endpoint, ProtocolTimeout = 30000 });
            var browser = await connecting.WaitAsync(token).ConfigureAwait(false);
            return new CliBrowserSession(process, browser, profile);
        }
        catch
        {
            try { if (process != null) await process.DisposeAsync().ConfigureAwait(false); }
            finally
            {
                if (connecting != null)
                    _ = connecting.ContinueWith(task => { if (task.IsCompletedSuccessfully) task.Result.Disconnect(); else _ = task.Exception; }, TaskScheduler.Default);
                DeleteProfile(profile);
            }
            throw;
        }
    }
    private IPage Page => _page is { IsClosed: false } ? _page : throw new InvalidOperationException("Open a browser page first.");
    public async Task<RuntimeWebViewState> OpenAsync(RuntimeWebViewOpenRequest request)
    {
        if (_page != null) await _page.CloseAsync().ConfigureAwait(false);
        _page = await browser.NewPageAsync().ConfigureAwait(false);
        if (request.Html != null) await _page.SetContentAsync(request.Html).ConfigureAwait(false);
        else if (!string.IsNullOrWhiteSpace(request.Url)) await NavigateAsync(request.Url).ConfigureAwait(false);
        if (request.Title != null) await _page.EvaluateFunctionAsync("title => { document.title = title; }", request.Title).ConfigureAwait(false);
        return await StateAsync().ConfigureAwait(false);
    }
    public async Task<RuntimeWebViewState> NavigateAsync(string url)
    {
        await Page.GoToAsync(url, waitUntil: WaitUntilNavigation.DOMContentLoaded).ConfigureAwait(false);
        return await StateAsync().ConfigureAwait(false);
    }
    public async Task<RuntimeWebViewState> StateAsync()
    {
        if (!IsConnected || _page == null || _page.IsClosed) return new();
        return await Page.EvaluateFunctionAsync<RuntimeWebViewState>("() => ({ isOpen: true, isLoading: document.readyState !== 'complete', readyState: document.readyState, url: location.href.slice(0,8192), title: document.title.slice(0,512) })").ConfigureAwait(false);
    }
    public async Task<RuntimeWebViewEvalResult> EvaluateAsync(string script)
    {
        var result = await Page.EvaluateFunctionAsync<string>("async script => { const value = await (0,eval)(script); const json = JSON.stringify(value === undefined ? null : value) ?? 'null'; if (json.length > 65536) throw new Error('Browser evaluation exceeds 65536 characters'); return json; }", script).ConfigureAwait(false);
        var state = await StateAsync().ConfigureAwait(false);
        return new() { Url = state.Url, Title = state.Title, JsonResult = result };
    }
    public Task<RuntimeWebViewSnapshot> SnapshotAsync(RuntimeWebViewSnapshotOptions options) => Page.EvaluateFunctionAsync<RuntimeWebViewSnapshot>(
        "(html,text,max) => { const cut = value => { let s = value.slice(0,max); if (s.length && /[\\uD800-\\uDBFF]/.test(s[s.length-1])) s = s.slice(0,-1); return s; }; return { url: location.href.slice(0,8192), title: document.title.slice(0,512), readyState: document.readyState, html: html ? cut(document.documentElement?.outerHTML ?? '') : '', text: text ? cut(document.body?.innerText ?? '') : '' }; }",
        options.IncludeHtml, options.IncludeText, options.MaxChars);
    public async Task AbortAsync()
    {
        try { await process.StopAsync().ConfigureAwait(false); }
        finally { await DisposeAsync().ConfigureAwait(false); }
    }
    public ValueTask DisposeAsync() { lock (_sync) return new(_dispose ??= StopAsync()); }
    private async Task StopAsync()
    {
        try
        {
            var closing = browser.CloseAsync();
            try { await closing.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
            catch (Exception) { _ = closing.ContinueWith(task => _ = task.Exception, TaskContinuationOptions.OnlyOnFaulted); }
        }
        finally
        {
            try { await process.DisposeAsync().ConfigureAwait(false); }
            finally { browser.Disconnect(); DeleteProfile(profile); }
        }
    }
    private static void DeleteProfile(string profile)
    {
        var root = Path.GetFullPath(Path.Combine(AutomatonPaths.HomeDirectory, "browser-profiles"));
        var full = Path.GetFullPath(profile);
        var relative = Path.GetRelativePath(root, full);
        if (!Guid.TryParseExact(relative, "N", out _) || !string.Equals(Path.GetDirectoryName(full), root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new IOException("Refusing to remove an unowned browser profile.");
        if (!Directory.Exists(full)) return;
        if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0) throw new IOException("Refusing to remove a redirected browser profile.");
        for (var attempt = 0; ; attempt++)
        {
            try { Directory.Delete(full, recursive: true); return; }
            catch (IOException) when (attempt < 2) { Thread.Sleep(100); }
        }
    }
}
