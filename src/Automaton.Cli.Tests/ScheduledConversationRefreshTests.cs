using Automaton.Cli.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Xunit;

namespace Automaton.Cli.Tests;

public sealed class ScheduledConversationRefreshTests
{
    private static async Task<(CliConversationPersistence Loaded, ConversationPersistenceService Canonical, ToolContext Context, long Revision)> ScheduledWrite()
    {
        var id = "cli-scheduled-refresh-" + Guid.NewGuid().ToString("N");
        var context = new ToolContext { SessionId = Guid.NewGuid().ToString(), Directory = Environment.CurrentDirectory,
            Worktree = Environment.CurrentDirectory, Messages = [new Message { Id = "before", Role = "user", Content = "Original input" }] };
        var loaded = new CliConversationPersistence(id); await loaded.LoadStateAsync();
        Assert.True(await loaded.SaveStateAsync(loaded.CreateState(context)));
        var canonical = new ConversationPersistenceService(id);
        var scheduled = (await canonical.LoadStateAsync())!;
        scheduled.Messages.Add(new Message { Id = "scheduled", Role = "assistant", Content = "Scheduled result" });
        Assert.True(await canonical.SaveStateAsync(scheduled));
        return (loaded, canonical, context, scheduled.Revision);
    }

    [Fact]
    public async Task ExactOwnedRevisionReloadsBeforeTheNextTurnAndPreservesScheduledHistory()
    {
        var (loaded, canonical, context, revision) = await ScheduledWrite();
        CliConversationPersistence? active = null;
        using (await loaded.BeginTurnAsync(default, revision, (fresh, state) =>
        {
            active = fresh; context.Messages.Clear(); context.Messages.AddRange(state.Messages); return Task.CompletedTask;
        }))
        {
            context.Messages.Add(new Message { Id = "next", Role = "user", Content = "Continue after calendar" });
            Assert.True(await active!.SaveStateAsync(active.CreateState(context)));
        }
        var saved = (await canonical.LoadStateAsync())!;
        Assert.Equal(new[] { "before", "scheduled", "next" }, saved.Messages.Select(message => message.Id));
        Assert.Equal(context.Directory, saved.Directory);
    }

    [Fact]
    public async Task AWriterAfterTheOwnedRunStillTriggersTheOriginalRevisionGuard()
    {
        var (loaded, canonical, _, revision) = await ScheduledWrite();
        var external = (await canonical.LoadStateAsync())!;
        external.Messages.Add(new Message { Id = "external", Role = "user", Content = "Unrelated later writer" });
        Assert.True(await canonical.SaveStateAsync(external));
        var reloaded = false;
        await Assert.ThrowsAsync<IOException>(() => loaded.BeginTurnAsync(default, revision, (_, _) =>
        { reloaded = true; return Task.CompletedTask; }));
        Assert.False(reloaded);
        Assert.Equal("external", (await canonical.LoadStateAsync())!.Messages.Last().Id);
    }

    [Fact]
    public async Task FailedActivationDoesNotAdvanceTheOldPersistenceOwnerOrLeakItsGate()
    {
        var (loaded, canonical, context, revision) = await ScheduledWrite();
        await Assert.ThrowsAsync<InvalidOperationException>(() => loaded.BeginTurnAsync(default, revision,
            (_, _) => throw new InvalidOperationException("Activation failed")));
        await Assert.ThrowsAsync<IOException>(() => loaded.SaveStateAsync(loaded.CreateState(context)));
        using var gate = await ConversationExecutionGate.EnterAsync(loaded.StateId, default);
        Assert.Equal(revision, (await canonical.LoadStateAsync())!.Revision);
    }

    [Fact]
    public async Task PendingOwnedRunWaitsForCompletionAndCancellationDoesNotDiscardTheMarker()
    {
        var tracker = new CliCalendarConversationRefresh(); tracker.Started("task", "source", "run");
        using var cancellation = new CancellationTokenSource();
        var waiting = tracker.RevisionAsync("source", cancellation.Token);
        Assert.False(waiting.IsCompleted); cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        tracker.Finished("task", "source", "run", 20, true);
        Assert.Equal(20, await tracker.RevisionAsync("source", default));
        Assert.Null(await tracker.RevisionAsync("other", default));
        tracker.Started("next-task", "source", "next-run");
        tracker.Finished("next-task", "source", "next-run", 21, true);
        tracker.Consumed("source", 20);
        Assert.Equal(21, await tracker.RevisionAsync("source", default));
        tracker.Consumed("source", 21);
        Assert.Null(await tracker.RevisionAsync("source", default));
    }

    [Fact]
    public async Task UntrackedOrMismatchedRunCannotAuthorizeAConversationReload()
    {
        var tracker = new CliCalendarConversationRefresh();
        tracker.Finished("untracked", "source", "old-run", 10, true);
        Assert.Null(await tracker.RevisionAsync("source", default));
        tracker.Started("task", "source", "owned-run");
        var waiting = tracker.RevisionAsync("source", default);
        tracker.Finished("task", "source", "other-run", 11, true);
        Assert.Null(await waiting);
    }
}
