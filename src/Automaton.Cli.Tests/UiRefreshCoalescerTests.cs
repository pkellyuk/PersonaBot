using System.Collections.Concurrent;
using Automaton.Cli.Services;
using Xunit;

namespace Automaton.Cli.Tests;

public sealed class UiRefreshCoalescerTests
{
    [Fact]
    public void Large_event_burst_queues_one_callback_and_reads_latest_data_with_poll_intent()
    {
        var posted = new List<Action>(); var current = 0; var reads = new List<(int, bool)>();
        var refresh = new CliUiRefreshCoalescer(posted.Add, poll => reads.Add((current, poll)));
        for (var index = 0; index < 10000; index++) { current = index; refresh.Request(index % 100 == 0); }
        Assert.Empty(reads); Assert.Single(posted)(); Assert.Equal((9999, true), Assert.Single(reads));
        posted.Clear(); refresh.Request(); Assert.Single(posted)(); Assert.Equal((9999, false), reads[^1]);
    }
    [Fact]
    public void Changes_during_active_refresh_schedule_only_one_followup()
    {
        var posted = new Queue<Action>(); var runs = 0; CliUiRefreshCoalescer? refresh = null;
        refresh = new(posted.Enqueue, _ => { runs++; if (runs == 1) for (var index = 0; index < 10000; index++) refresh!.Request(); });
        refresh.Request(); posted.Dequeue()(); Assert.Equal(1, runs); Assert.Single(posted); posted.Dequeue()(); Assert.Equal(2, runs); Assert.Empty(posted);
    }
    [Fact]
    public void Parallel_events_are_coalesced_and_stop_suppresses_queued_and_future_work()
    {
        var posted = new ConcurrentQueue<Action>(); var runs = 0; var refresh = new CliUiRefreshCoalescer(posted.Enqueue, _ => Interlocked.Increment(ref runs));
        Parallel.For(0, 10000, _ => refresh.Request()); Assert.Single(posted);
        refresh.Stop(); Assert.True(posted.TryDequeue(out var callback)); callback(); refresh.Request(true); Assert.Empty(posted); Assert.Equal(0, runs);
    }
    [Fact]
    public void Scheduling_failure_allows_retry_and_preserves_requested_poll()
    {
        Action? queued = null; var fail = true; bool? polled = null;
        var refresh = new CliUiRefreshCoalescer(action => { if (fail) throw new IOException("fixture scheduler closed"); queued = action; }, poll => polled = poll);
        Assert.Throws<IOException>(() => refresh.Request(true)); fail = false; refresh.Request(); Assert.NotNull(queued); queued(); Assert.True(polled);
    }
}
