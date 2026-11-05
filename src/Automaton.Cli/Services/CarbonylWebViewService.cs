using Automaton.Core.Interfaces;

namespace Automaton.Cli.Services;

/// <summary>Serialized headless browser operations with an owned process lifetime.</summary>
public sealed class CarbonylWebViewService : IRuntimeWebViewService, IDisposable, IAsyncDisposable
{
    private readonly CliProcessHost _host;
    private readonly bool _ownsHost;
    private readonly Func<CancellationToken, Task<ICliBrowserSession>> _factory;
    private readonly TimeSpan _timeout;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _sync = new();
    private ICliBrowserSession? _session;
    private Task? _dispose;
    public CarbonylWebViewService() : this(new CliProcessHost(), ownsHost: true) { }
    internal CarbonylWebViewService(CliProcessHost host, Func<CancellationToken, Task<ICliBrowserSession>>? factory = null, TimeSpan? timeout = null, bool ownsHost = false)
    { _host = host; _ownsHost = ownsHost; _factory = factory ?? (token => CliBrowserSession.StartAsync(host, token)); _timeout = timeout ?? TimeSpan.FromSeconds(30); }

    public Task<RuntimeWebViewState> OpenAsync(RuntimeWebViewOpenRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Url != null && request.Html != null) throw new ArgumentException("Supply URL or HTML, not both.");
        if (request.Url != null) ValidateUrl(request.Url);
        if (request.Html?.Length > 1_000_000 || request.Title?.Length > 512) throw new ArgumentException("Browser HTML/title exceeds the CLI input limit.");
        // Snapshot caller-owned mutable DTOs before waiting for another operation.
        var copy = new RuntimeWebViewOpenRequest { Url = request.Url, Html = request.Html, Title = request.Title };
        return RunAsync(session => session!.OpenAsync(copy), cancellationToken, open: true);
    }
    public Task<RuntimeWebViewState> NavigateAsync(string url, CancellationToken cancellationToken = default)
    { ValidateUrl(url); return RunAsync(session => session!.NavigateAsync(url), cancellationToken); }
    public Task<RuntimeWebViewState> GetStateAsync(CancellationToken cancellationToken = default) =>
        RunAsync(session => session == null ? Task.FromResult(new RuntimeWebViewState()) : session.StateAsync(), cancellationToken, allowClosed: true);
    public Task<RuntimeWebViewEvalResult> ExecuteScriptAsync(string script, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(script);
        if (script.Length > 1_000_000) throw new ArgumentException("Browser script exceeds 1000000 characters.");
        return RunAsync(session => session!.EvaluateAsync(script), cancellationToken);
    }
    public Task<RuntimeWebViewSnapshot> SnapshotAsync(RuntimeWebViewSnapshotOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new();
        if (options.MaxChars is < 1 or > 65536) throw new ArgumentOutOfRangeException(nameof(options), "maxChars must be between 1 and 65536.");
        var copy = new RuntimeWebViewSnapshotOptions { IncludeHtml = options.IncludeHtml, IncludeText = options.IncludeText, MaxChars = options.MaxChars };
        return RunAsync(session => session!.SnapshotAsync(copy), cancellationToken);
    }
    public Task<RuntimeWebViewState> CloseAsync(CancellationToken cancellationToken = default) => RunAsync(async session =>
    {
        if (session != null) await session.DisposeAsync().ConfigureAwait(false);
        return new RuntimeWebViewState();
    }, cancellationToken, allowClosed: true, close: true);

    private async Task<T> RunAsync<T>(Func<ICliBrowserSession?, Task<T>> operation, CancellationToken token, bool open = false, bool allowClosed = false, bool close = false)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, _host.Token, _lifetime.Token);
        stop.CancelAfter(_timeout);
        var entered = false;
        Task<T>? pending = null;
        try
        {
            await _gate.WaitAsync(stop.Token).ConfigureAwait(false); entered = true;
            ObjectDisposedException.ThrowIf(_dispose != null, this);
            if (open && (_session == null || !_session.IsConnected))
            {
                if (_session != null) { await _session.DisposeAsync().ConfigureAwait(false); _session = null; }
                _session = await _factory(stop.Token).ConfigureAwait(false);
            }
            stop.Token.ThrowIfCancellationRequested();
            if (_session == null && !allowClosed) throw new InvalidOperationException("Open a browser page first.");
            pending = operation(_session);
            var result = await pending.WaitAsync(stop.Token).ConfigureAwait(false);
            if (close) _session = null;
            return result;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            if (entered && _session != null)
            {
                var session = _session; _session = null;
                await session.AbortAsync().ConfigureAwait(false);
            }
            if (pending != null)
            {
                try { await pending.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
                catch (TimeoutException) { _ = pending.ContinueWith(task => _ = task.Exception, TaskContinuationOptions.OnlyOnFaulted); throw new IOException("Browser operation did not settle after its process was stopped."); }
                catch (Exception) { }
            }
            token.ThrowIfCancellationRequested(); _host.Token.ThrowIfCancellationRequested(); _lifetime.Token.ThrowIfCancellationRequested();
            throw new TimeoutException(entered ? "CLI browser operation exceeded its deadline; its browser was stopped. Open a new page to continue."
                : "CLI browser operation timed out while waiting for another operation.");
        }
        finally { if (entered) _gate.Release(); }
    }
    private static void ValidateUrl(string url)
    {
        if (url.Length > 8192 || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https" && url != "about:blank"))
            throw new ArgumentException("Browser URL must be absolute HTTP/HTTPS or about:blank.");
    }
    public ValueTask DisposeAsync() { lock (_sync) return new(_dispose ??= StopAsync()); }
    private async Task StopAsync()
    {
        _lifetime.Cancel();
        await _gate.WaitAsync().ConfigureAwait(false);
        try { if (_session != null) { var session = _session; _session = null; await session.AbortAsync().ConfigureAwait(false); } }
        finally { _gate.Release(); if (_ownsHost) await _host.DisposeAsync().ConfigureAwait(false); }
    }
    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
}
