using System.Collections.Concurrent;
using Automaton.Cli.Pages;
using Automaton.Cli.Services;
using Terminal.Gui;
using Xunit;
using Tui = Terminal.Gui.Application;

namespace Automaton.Cli.Tests;

[Collection("Tui")]
public sealed class PageRefreshTests : IDisposable
{
    private readonly SynchronizationContext? _previous = SynchronizationContext.Current;
    private readonly Probe _page = new();
    public PageRefreshTests() { Tui.Init(new FakeDriver()); Tui.Top.Add(_page.Root); SynchronizationContext.SetSynchronizationContext(_previous); }
    public void Dispose() { _page.SignalInputLoopEnd(); Tui.Top.Remove(_page.Root); _page.Root.Dispose(); Tui.Shutdown(); SynchronizationContext.SetSynchronizationContext(_previous); }
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static void Pump() { for (var i = 0; i < 5; i++) { Tui.Top.LayoutSubviews(); Tui.MainLoop.MainIteration(); } }
    private static async Task Until(Func<bool> condition, bool pump = true)
    { for (var i = 0; i < 1000 && !condition(); i++) { if (pump) Pump(); await Task.Delay(2); } Assert.True(condition()); }
    private string[] Rows => _page.Root.Subviews.OfType<ListView>().Single().Source?.ToList().Cast<PageListItem>().Select(item => item.Text).ToArray() ?? [];
    private sealed class Probe() : ListPageBase("refresh-probe", "Refresh probe")
    {
        internal Func<int, CancellationToken, Task<List<PageListItem>>> Read = (call, _) => Task.FromResult(new List<PageListItem> { new("read " + call) });
        internal int Calls, Active, Maximum;
        internal Func<string>? Footer;
        internal readonly ConcurrentQueue<CancellationToken> Tokens = new();
        internal void Poll() => PollWhenActive();
        internal void SelectAfterRefresh(string key) => RequestSelection(key);
        internal void Status(string text) => SetFooter(text);
        protected override async Task<List<PageListItem>> BuildItemsAsync(CancellationToken refreshToken)
        {
            var call = Interlocked.Increment(ref Calls); var active = Interlocked.Increment(ref Active); Maximum = Math.Max(Maximum, active); Tokens.Enqueue(refreshToken);
            try { return await Read(call, refreshToken); } finally { Interlocked.Decrement(ref Active); }
        }
        protected override void HandleActionKey(View.KeyEventEventArgs args) { }
        protected override string BuildFooter() => Footer?.Invoke() ?? "Refresh probe";
    }

    [Fact]
    public async Task Thousands_of_explicit_refreshes_coalesce_to_one_current_read_and_one_latest_followup()
    {
        var entered = Signal(); var release = Signal(); var revision = 0;
        _page.Read = async (call, _) => { var value = revision; if (call == 1) { entered.SetResult(); await release.Task; } return [new("revision " + value)]; };
        _page.OnNavigatedTo(); await entered.Task.WaitAsync(TimeSpan.FromSeconds(3)); var completion = _page.RefreshCompletion;
        try
        {
            for (var i = 1; i <= 5000; i++) { revision = i; _page.Refresh(); }
            Assert.Equal(1, _page.Calls); Assert.Same(completion, _page.RefreshCompletion);
            release.SetResult(); await Until(() => completion.IsCompleted); await completion;
            Assert.Equal(2, _page.Calls); Assert.Equal(1, _page.Maximum); Assert.Equal(["revision 5000"], Rows);
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task Passive_polling_publishes_a_slow_current_result_before_reading_the_followup()
    {
        var entered = Signal(); var first = Signal(); var second = Signal();
        _page.Read = async (call, _) => { if (call == 1) { entered.SetResult(); await first.Task; } else await second.Task; return [new("result " + call)]; };
        _page.OnNavigatedTo(); await entered.Task;
        try
        {
            for (var i = 0; i < 5000; i++) _page.Poll(); first.SetResult();
            await Until(() => _page.Calls == 2); Assert.Equal(["result 1"], Rows); Assert.Equal(1, _page.Maximum);
            second.SetResult(); await Until(() => _page.RefreshCompletion.IsCompleted); Assert.Equal(["result 2"], Rows);
        }
        finally { first.TrySetResult(); second.TrySetResult(); }
    }

    [Fact]
    public async Task UI_backpressure_prevents_new_reads_until_the_current_UI_commit_is_processed()
    {
        _page.OnNavigatedTo(); await Until(() => _page.Calls == 1 && _page.Active == 0, pump: false);
        for (var i = 0; i < 5000; i++) _page.Poll();
        Assert.Equal(1, _page.Calls); Assert.False(_page.RefreshCompletion.IsCompleted); Assert.Empty(Rows);
        await Until(() => _page.RefreshCompletion.IsCompleted); Assert.Equal(2, _page.Calls); Assert.Equal(["read 2"], Rows);
    }

    [Fact]
    public async Task Navigation_cancels_the_original_read_without_rebinding_it_to_the_reentered_page()
    {
        var entered = Signal(); var release = Signal();
        _page.Read = async (call, token) => { if (call == 1) { entered.SetResult(); await release.Task; Assert.True(token.IsCancellationRequested); } return [new("scope " + call)]; };
        _page.OnNavigatedTo(); await entered.Task;
        try
        {
            _page.OnNavigatedFrom(); _page.OnNavigatedTo(); for (var i = 0; i < 5000; i++) _page.Poll(); Assert.Equal(1, _page.Calls);
            release.SetResult(); await Until(() => _page.RefreshCompletion.IsCompleted);
            Assert.Equal(["scope 2"], Rows); var tokens = _page.Tokens.ToArray(); Assert.True(tokens[0].IsCancellationRequested); Assert.False(tokens[1].IsCancellationRequested); Assert.Equal(1, _page.Maximum);
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task Leaving_a_page_releases_a_pending_UI_commit_without_requiring_the_UI_loop_to_pump()
    {
        _page.OnNavigatedTo(); await Until(() => _page.Calls == 1 && _page.Active == 0, pump: false);
        _page.OnNavigatedFrom(); await _page.RefreshCompletion.WaitAsync(TimeSpan.FromSeconds(3));
        for (var i = 0; i < 5000; i++) _page.Poll(); Pump(); Assert.Empty(Rows); Assert.Equal(1, _page.Calls);
        _page.OnNavigatedTo(); await Until(() => _page.RefreshCompletion.IsCompleted); Assert.Equal(["read 2"], Rows);
    }

    [Fact]
    public async Task Page_close_discards_pending_reads_and_UI_work_and_cannot_be_reopened()
    {
        var entered = Signal(); var release = Signal();
        _page.Read = async (_, _) => { entered.SetResult(); await release.Task; return [new("must not display")]; };
        _page.OnNavigatedTo(); await entered.Task; _page.Refresh(); _page.SignalInputLoopEnd();
        try { Assert.False(_page.RefreshCompletion.IsCompleted); release.SetResult(); await _page.RefreshCompletion.WaitAsync(TimeSpan.FromSeconds(3)); }
        finally { release.TrySetResult(); }
        _page.OnNavigatedTo(); _page.Refresh(); _page.Poll(); Pump(); Assert.Equal(1, _page.Calls); Assert.Empty(Rows);
    }

    [Fact]
    public async Task Hosted_shutdown_waits_for_real_read_cleanup_and_refuses_new_refresh_work()
    {
        await using var host = new CliHostedWork(default); _page.RefreshHost = host.TryRun;
        var entered = Signal(); var cleaning = Signal(); var release = Signal();
        _page.Read = async (_, token) =>
        {
            entered.SetResult(); try { await Task.Delay(Timeout.Infinite, token); }
            finally { cleaning.SetResult(); await release.Task; }
            return [new("must not display")];
        };
        _page.OnNavigatedTo(); await entered.Task; var shutdown = host.DisposeAsync().AsTask(); await cleaning.Task;
        try
        {
            for (var i = 0; i < 5000; i++) _page.Refresh(); Assert.False(shutdown.IsCompleted); Assert.False(_page.RefreshCompletion.IsCompleted);
            release.SetResult(); await shutdown; await _page.RefreshCompletion; _page.Refresh(); await _page.RefreshCompletion;
            Assert.Equal(1, _page.Calls); Pump(); Assert.Empty(Rows);
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task Cancellation_callback_failures_do_not_prevent_navigation_or_drain()
    {
        var entered = Signal();
        _page.Read = async (_, token) => { using var callback = token.Register(() => throw new IOException("fixture cancellation callback")); entered.SetResult(); await Task.Delay(Timeout.Infinite, token); return []; };
        _page.OnNavigatedTo(); await entered.Task; _page.OnNavigatedFrom(); await _page.RefreshCompletion.WaitAsync(TimeSpan.FromSeconds(3)); Assert.Empty(Rows);
    }

    [Fact]
    public async Task Ordinary_read_errors_are_sanitized_and_a_later_refresh_can_recover()
    {
        _page.Read = (_, _) => throw new IOException("database\u001b[31m unavailable"); _page.OnNavigatedTo(); await Until(() => _page.RefreshCompletion.IsCompleted);
        Assert.Contains("Failed to load", Assert.Single(Rows)); Assert.DoesNotContain('\u001b', Rows[0]);
        _page.Read = (_, _) => Task.FromResult(new List<PageListItem> { new("recovered") }); _page.Refresh(); await Until(() => _page.RefreshCompletion.IsCompleted); Assert.Equal(["recovered"], Rows);
    }

    [Fact]
    public async Task Requested_stable_selection_survives_coalesced_refresh_and_reordered_rows()
    {
        _page.Read = (_, _) => Task.FromResult(new List<PageListItem> { new("a", Key: "a"), new("b", Key: "b") });
        _page.OnNavigatedTo(); await Until(() => _page.RefreshCompletion.IsCompleted);
        _page.Read = (_, _) => Task.FromResult(new List<PageListItem> { new("b", Key: "b"), new("a", Key: "a") });
        _page.SelectAfterRefresh("b"); await Until(() => _page.RefreshCompletion.IsCompleted); Assert.Equal(0, _page.Root.Subviews.OfType<ListView>().Single().SelectedItem);
    }

    [Fact]
    public async Task A_closed_host_refuses_refresh_before_any_read_and_does_not_leave_the_page_busy()
    {
        await using var host = new CliHostedWork(default); _page.RefreshHost = host.TryRun; await host.DisposeAsync();
        _page.OnNavigatedTo(); for (var i = 0; i < 5000; i++) _page.Refresh(); await _page.RefreshCompletion;
        Assert.Equal(0, _page.Calls); Assert.Empty(Rows);
    }

    [Fact]
    public async Task Independent_refreshes_do_not_inherit_the_requesting_turns_ambient_context()
    {
        var ambient = new AsyncLocal<string?> { Value = "foreground-only" }; var observed = "unset";
        _page.Read = (_, _) => { observed = ambient.Value; return Task.FromResult(new List<PageListItem> { new("independent") }); };
        _page.OnNavigatedTo(); await Until(() => _page.RefreshCompletion.IsCompleted);
        Assert.Null(observed); Assert.Equal("foreground-only", ambient.Value); Assert.Equal(["independent"], Rows);
    }

    [Fact]
    public async Task Cancelling_an_executing_UI_commit_returns_promptly_but_drains_the_commit_before_host_disposal()
    {
        await using var host = new CliHostedWork(default); _page.RefreshHost = host.TryRun;
        var applying = Signal(); var returned = Signal(); using var release = new ManualResetEventSlim(); var blocked = 0;
        _page.Footer = () => { if (Interlocked.Exchange(ref blocked, 1) == 0) { applying.SetResult(); release.Wait(TimeSpan.FromSeconds(10)); } return "applied"; };
        _page.OnNavigatedTo(); await Until(() => _page.Calls == 1 && _page.Active == 0, pump: false);
        var ui = Task.Run(Pump); await applying.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var shutdown = Task.Run(async () => { var stopping = host.DisposeAsync().AsTask(); returned.SetResult(); await stopping; });
        try
        {
            await returned.Task.WaitAsync(TimeSpan.FromSeconds(3)); Assert.False(shutdown.IsCompleted); Assert.False(_page.RefreshCompletion.IsCompleted);
        }
        finally { release.Set(); await ui; await shutdown; }
        await _page.RefreshCompletion;
    }

    [Fact]
    public async Task Shell_page_binding_tracks_a_real_review_page_read_until_its_actual_cleanup_finishes()
    {
        await using var host = new CliHostedWork(default); using var shell = new Automaton.Cli.Shell.AppShell(); shell.ConfigurePageRefreshHost(host);
        var entered = Signal(); var release = Signal(); var captured = default(CancellationToken);
        shell.Review.Configure(async (_, token) => { captured = token; entered.SetResult(); await release.Task; return new("fixture", "fixture", [], "fixture", true); });
        Tui.Top.Add(shell.Review.Root); shell.Review.OnNavigatedTo(); await entered.Task;
        var shutdown = host.DisposeAsync().AsTask();
        try { Assert.True(captured.IsCancellationRequested); Assert.False(shutdown.IsCompleted); release.SetResult(); await shutdown; await shell.Review.RefreshCompletion; }
        finally { release.TrySetResult(); shell.Review.SignalInputLoopEnd(); Tui.Top.Remove(shell.Review.Root); shell.Review.Root.Dispose(); }
    }

    [Fact]
    public async Task A_late_refresh_and_passive_poll_cannot_erase_an_actions_failure_message()
    {
        var entered = Signal(); var release = Signal(); _page.Read = async (_, _) => { entered.TrySetResult(); await release.Task; return [new("row")]; };
        _page.OnNavigatedTo(); await entered.Task; _page.Status("Action failed: active conversation"); Pump();
        try
        {
            release.SetResult(); await Until(() => _page.RefreshCompletion.IsCompleted); _page.Poll(); await Until(() => _page.RefreshCompletion.IsCompleted);
            Assert.Contains(_page.Root.Subviews.OfType<Label>(), label => label.Text.ToString()!.Contains("active conversation"));
            _page.Refresh(); await Until(() => _page.RefreshCompletion.IsCompleted);
            Assert.DoesNotContain(_page.Root.Subviews.OfType<Label>(), label => label.Text.ToString()!.Contains("active conversation"));
        }
        finally { release.TrySetResult(); }
    }
}
