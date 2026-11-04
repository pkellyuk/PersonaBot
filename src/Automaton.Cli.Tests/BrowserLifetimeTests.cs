using Automaton.Cli.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Services;
using Xunit;

namespace Automaton.Cli.Tests;

[Collection("SearchHistoryUi")]
public sealed class BrowserLifetimeTests
{
    [Theory]
    [InlineData("browser")]
    [InlineData("browser", "install")]
    [InlineData("browser", "test", "--unknown")]
    [InlineData("browser", "doctor", "--format", "jsonl")]
    [InlineData("browser", "test", "--format", "json", "--format", "text")]
    public void Browser_parser_rejects_unsupported_actions_and_options(params string[] args) => Assert.Throws<ArgumentException>(() => CliCommandLine.Parse(args));

    [Theory]
    [InlineData("doctor")]
    [InlineData("test")]
    public void Browser_parser_exposes_only_explicit_diagnostics(string action)
    { var parsed = CliCommandLine.Parse(["browser", action, "--format", "json"]); Assert.Equal(action, parsed.Browser!.Action); Assert.Equal("json", parsed.Browser.Format); }

    [Fact]
    public async Task Closed_status_and_invalid_requests_do_not_launch_a_browser()
    {
        await using var host = new CliProcessHost(); var launches = 0;
        await using var service = new CarbonylWebViewService(host, _ => { launches++; throw new Exception("Unexpected launch"); });
        Assert.False((await service.GetStateAsync()).IsOpen); Assert.False((await service.CloseAsync()).IsOpen);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ExecuteScriptAsync("1"));
        await Assert.ThrowsAsync<ArgumentException>(() => service.OpenAsync(new() { Url = "file:///C:/secret" }));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => service.SnapshotAsync(new() { MaxChars = int.MaxValue }));
        Assert.Equal(0, launches);
    }

    [Fact]
    public async Task Queued_cancellation_does_not_abort_the_active_operation()
    {
        await using var host = new CliProcessHost(); var session = new FakeSession();
        await using var service = new CarbonylWebViewService(host, _ => Task.FromResult<ICliBrowserSession>(session));
        await service.OpenAsync(new()); var active = service.ExecuteScriptAsync("wait"); await session.Entered.Task;
        using var stop = new CancellationTokenSource(); var queued = service.GetStateAsync(stop.Token); stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued); Assert.Equal(0, session.Aborts);
        session.Pending.SetResult(new()); await active;
    }

    [Fact]
    public async Task Active_cancellation_drains_the_operation_and_requires_a_fresh_explicit_open()
    {
        await using var host = new CliProcessHost(); var sessions = new List<FakeSession>();
        await using var service = new CarbonylWebViewService(host, _ => { var s = new FakeSession(); sessions.Add(s); return Task.FromResult<ICliBrowserSession>(s); });
        await service.OpenAsync(new()); using var stop = new CancellationTokenSource(); var pending = service.ExecuteScriptAsync("wait", stop.Token);
        await sessions[0].Entered.Task; stop.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(1, sessions[0].Aborts); Assert.False((await service.GetStateAsync()).IsOpen); Assert.Single(sessions);
        await service.OpenAsync(new()); Assert.Equal(2, sessions.Count);
    }

    [Fact]
    public async Task Deadline_and_disposal_stop_and_drain_active_browser_work()
    {
        await using var host = new CliProcessHost(); var session = new FakeSession();
        await using (var service = new CarbonylWebViewService(host, _ => Task.FromResult<ICliBrowserSession>(session), TimeSpan.FromMilliseconds(100)))
        {
            await service.OpenAsync(new());
            await Assert.ThrowsAsync<TimeoutException>(() => service.ExecuteScriptAsync("wait"));
            Assert.Equal(1, session.Aborts); Assert.True(session.Pending.Task.IsCompleted);
        }
        var next = new FakeSession(); var closing = new CarbonylWebViewService(host, _ => Task.FromResult<ICliBrowserSession>(next));
        await closing.OpenAsync(new()); var pending = closing.ExecuteScriptAsync("wait"); await next.Entered.Task;
        await closing.DisposeAsync(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(1, next.Aborts); await closing.DisposeAsync(); Assert.Equal(1, next.Aborts);
    }

    [Fact]
    [Trait("Category", "BrowserAcceptance")]
    public async Task Real_browser_preserves_JSON_and_DOM_tools_bounds_snapshots_and_removes_its_private_profile()
    {
        var config = CliBrowserConfiguration.Resolve(); Assert.True(File.Exists(config.Executable)); Assert.False(config.SandboxDisabled);
        var before = Profiles();
        await using var host = new CliProcessHost(); await using var service = new CarbonylWebViewService(host);
        var state = await service.OpenAsync(new() { Html = "<title>Offline test</title><form onsubmit=\"event.preventDefault();document.querySelector('#result').textContent=document.querySelector('#name').value\"><input id=name><button id=go>Go</button></form><div id=result></div>" });
        Assert.True(state.IsOpen); Assert.False(state.IsLoading); Assert.Equal("Offline test", state.Title);
        var added = Profiles().Except(before).ToArray(); Assert.Single(added);
        foreach (var pair in new[] { ("1+2", "3"), ("'hello'", "\"hello\""), ("({answer:42})", "{\"answer\":42}"), ("Promise.resolve(true)", "true"), ("undefined", "null") })
            Assert.Equal(pair.Item2, (await service.ExecuteScriptAsync(pair.Item1)).JsonResult);
        await Assert.ThrowsAnyAsync<Exception>(() => service.ExecuteScriptAsync("throw new Error('expected-browser-error')"));
        Assert.True((await service.GetStateAsync()).IsOpen);
        var context = new ToolContext();
        await new Automaton.Tools.Tools.WebViewTypeTool(service).ExecuteAsync("{\"selector\":\"#name\",\"text\":\"Ada\"}", context);
        await new Automaton.Tools.Tools.WebViewSubmitTool(service).ExecuteAsync("{\"selector\":\"form\"}", context);
        Assert.Equal("\"Ada\"", (await service.ExecuteScriptAsync("document.querySelector('#result').textContent")).JsonResult);
        await new Automaton.Tools.Tools.WebViewWaitForTool(service).ExecuteAsync("{\"selector\":\"#result\",\"timeoutMs\":1000}", context);
        await service.ExecuteScriptAsync("document.body.append('x'.repeat(100000))");
        var snapshot = await service.SnapshotAsync(new() { MaxChars = 128 }); Assert.InRange(snapshot.Html.Length, 1, 128); Assert.InRange(snapshot.Text.Length, 1, 128);
        Assert.False((await service.CloseAsync()).IsOpen); Assert.All(added, path => Assert.False(Directory.Exists(path))); Assert.Equal(before.Order(), Profiles().Order());
    }

    [Fact]
    [Trait("Category", "BrowserAcceptance")]
    public async Task Real_browser_infinite_script_is_stopped_on_cancellation_and_reopens_cleanly()
    {
        var before = Profiles(); await using var host = new CliProcessHost(); await using var service = new CarbonylWebViewService(host);
        await service.OpenAsync(new() { Html = "<title>Cancel me</title>" });
        using var stop = new CancellationTokenSource(); var pending = service.ExecuteScriptAsync("while(true) {}", stop.Token);
        await Task.Delay(150); stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.False((await service.GetStateAsync()).IsOpen); Assert.Equal(before.Order(), Profiles().Order());
        Assert.True((await service.OpenAsync(new() { Html = "Recovered" })).IsOpen); await service.CloseAsync();
    }
    private static string[] Profiles()
    {
        var root = Path.Combine(AutomatonPaths.HomeDirectory, "browser-profiles");
        return Directory.Exists(root) ? Directory.GetDirectories(root) : [];
    }
    private sealed class FakeSession : ICliBrowserSession
    {
        internal TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<RuntimeWebViewEvalResult> Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Aborts;
        public bool IsConnected => true;
        public Task<RuntimeWebViewState> OpenAsync(RuntimeWebViewOpenRequest request) => Task.FromResult(new RuntimeWebViewState { IsOpen = true });
        public Task<RuntimeWebViewState> NavigateAsync(string url) => StateAsync();
        public Task<RuntimeWebViewState> StateAsync() => Task.FromResult(new RuntimeWebViewState { IsOpen = true });
        public Task<RuntimeWebViewEvalResult> EvaluateAsync(string script) { Entered.TrySetResult(); return Pending.Task; }
        public Task<RuntimeWebViewSnapshot> SnapshotAsync(RuntimeWebViewSnapshotOptions options) => Task.FromResult(new RuntimeWebViewSnapshot());
        public Task AbortAsync() { Aborts++; Pending.TrySetException(new IOException("Browser stopped")); return Task.CompletedTask; }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
