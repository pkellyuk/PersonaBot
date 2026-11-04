using System.Text.Json;
using Automaton.AI.Interfaces;
using Automaton.AI.Services;
using Automaton.Cli.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Automaton.Cli.Tests;

public sealed class ConversationRecoveryTests
{
    private readonly string _id = "cli-recovery-" + Guid.NewGuid().ToString("N");
    private readonly ToolContext _context = new()
    {
        SessionId = Guid.NewGuid().ToString(), Directory = Environment.CurrentDirectory, Worktree = Environment.CurrentDirectory,
        Messages = [new Message { Id = Guid.NewGuid().ToString(), Role = "user", Content = "Do work" }]
    };

    [Fact]
    public async Task Abrupt_exit_restores_user_partial_reply_and_notice_once_without_executing_work()
    {
        var writer = new CliConversationPersistence(_id);
        await writer.LoadStateAsync();
        var turn = new CliTurnCheckpoint(writer, () => writer.CreateState(_context));
        turn.Boundary();
        turn.BeginResponse();
        turn.Append("This reply was interrupted");
        var restarted = new CliConversationPersistence(_id);
        var restored = Assert.IsType<ConversationState>(await restarted.LoadStateAsync());
        Assert.Equal("Do work", restored.Messages[0].Content);
        Assert.Contains("This reply was interrupted", restored.Messages[1].Content);
        Assert.Contains("incomplete", restored.Messages[1].Content);
        Assert.NotNull(restarted.RecoveryNotice);
        var again = new CliConversationPersistence(_id);
        var reloaded = Assert.IsType<ConversationState>(await again.LoadStateAsync());
        Assert.Equal(restored.Messages.Count, reloaded.Messages.Count);
        Assert.Null(again.RecoveryNotice);
        Assert.Equal(0, JournalCount());
    }

    [Fact]
    public async Task Recovery_retains_finished_tools_and_distinguishes_uncertain_from_unstarted_calls()
    {
        var writer = new CliConversationPersistence(_id);
        await writer.LoadStateAsync();
        var calls = new[] { Call("done"), Call("active"), Call("queued") };
        _context.Messages.Add(ConversationMessageFactory.CreateAssistantMessage(new AIResponse { ToolCalls = [.. calls] }));
        _context.Messages.Add(ConversationMessageFactory.CreateToolMessage(calls[0], new ToolResult { Output = "Finished" }));
        writer.Checkpoint(writer.CreateState(_context), "active");
        var restored = Assert.IsType<ConversationState>(await new CliConversationPersistence(_id).LoadStateAsync());
        var results = restored.Messages.Where(message => message.Role == "tool").ToList();
        Assert.Equal(3, results.Count);
        Assert.Equal("Finished", results[0].Content);
        Assert.Contains("Outcome unknown", results[1].Content);
        Assert.Contains("Not executed", results[2].Content);
        Assert.All(results, result => Assert.Single(result.Parts));
    }

    [Fact]
    public async Task Rejected_partial_is_removed_and_accepted_reply_is_not_duplicated()
    {
        var writer = new CliConversationPersistence(_id);
        await writer.LoadStateAsync();
        var turn = new CliTurnCheckpoint(writer, () => writer.CreateState(_context));
        turn.BeginResponse();
        turn.Append("Rejected reply");
        turn.RejectResponse();
        turn.BeginResponse();
        turn.Append("Accepted");
        _context.Messages.Add(ConversationMessageFactory.CreateAssistantMessage(new AIResponse { Text = "Accepted" }, turn.AssistantId));
        turn.Boundary();
        var restored = Assert.IsType<ConversationState>(await new CliConversationPersistence(_id).LoadStateAsync());
        Assert.DoesNotContain(restored.Messages, message => message.Content.Contains("Rejected"));
        Assert.Single(restored.Messages, message => message.Role == "assistant");
    }

    [Fact]
    public async Task Newer_canonical_revision_is_never_overwritten_by_an_idle_cli_or_old_checkpoint()
    {
        var writer = new CliConversationPersistence(_id);
        await writer.LoadStateAsync();
        Assert.True(await writer.SaveStateAsync(writer.CreateState(_context)));
        writer.Checkpoint(writer.CreateState(_context));
        var external = new ConversationPersistenceService(_id);
        var newer = Assert.IsType<ConversationState>(await external.LoadStateAsync());
        newer.Messages.Add(new Message { Id = Guid.NewGuid().ToString(), Role = "user", Content = "Newer work elsewhere" });
        Assert.True(await external.SaveStateAsync(newer));
        await Assert.ThrowsAsync<IOException>(() => writer.BeginTurnAsync(default));
        await Assert.ThrowsAsync<IOException>(() => writer.SaveStateAsync(writer.CreateState(_context)));
        await Assert.ThrowsAsync<IOException>(() => new CliConversationPersistence(_id).LoadStateAsync());
        Assert.Equal(1, JournalCount());
        var untouched = Assert.IsType<ConversationState>(await external.LoadStateAsync());
        Assert.Contains(untouched.Messages, message => message.Content == "Newer work elsewhere");
    }

    [Fact]
    public async Task Crash_between_canonical_commit_and_journal_delete_is_idempotent()
    {
        var writer = new CliConversationPersistence(_id);
        await writer.LoadStateAsync();
        var state = writer.CreateState(_context);
        writer.Checkpoint(state);
        Assert.True(await new ConversationPersistenceService(_id).SaveStateAsync(state));
        var restarted = new CliConversationPersistence(_id);
        var restored = Assert.IsType<ConversationState>(await restarted.LoadStateAsync());
        Assert.Single(restored.Messages);
        Assert.Null(restarted.RecoveryNotice);
        Assert.Equal(0, JournalCount());
    }

    [Fact]
    public async Task Save_failure_preserves_checkpoint_and_can_recover_after_database_is_repaired()
    {
        var writer = new CliConversationPersistence(_id);
        await writer.LoadStateAsync();
        // SQLite fault injection on this conversation only; other test profiles/chats are unaffected.
        var trigger = "fail_" + Guid.NewGuid().ToString("N");
        ConfigDatabase.Instance.Execute($"CREATE TRIGGER {trigger} BEFORE INSERT ON ConversationState WHEN NEW.Id = '{_id}' BEGIN SELECT RAISE(FAIL, 'Injected write failure'); END");
        try { Assert.False(await writer.SaveStateAsync(writer.CreateState(_context))); }
        finally { ConfigDatabase.Instance.Execute($"DROP TRIGGER {trigger}"); }
        Assert.Equal(1, JournalCount());
        var restored = Assert.IsType<ConversationState>(await new CliConversationPersistence(_id).LoadStateAsync());
        Assert.Equal("Do work", restored.Messages[0].Content);
        Assert.Equal(0, JournalCount());
    }

    [Fact]
    public async Task Unexposed_conversation_metadata_survives_cli_save()
    {
        var original = new ConversationState
        {
            Messages = _context.Messages, SessionId = _context.SessionId, Directory = _context.Directory,
            Worktree = _context.Worktree, UseRolesEnabled = true, ShowThinkingEnabled = false,
            CollapseToolCallsEnabled = false, Verbosity = "verbose", DisplayName = "Named chat", Version = 7
        };
        Assert.True(await new ConversationPersistenceService(_id).SaveStateAsync(original));
        var writer = new CliConversationPersistence(_id);
        await writer.LoadStateAsync();
        Assert.True(await writer.SaveStateAsync(writer.CreateState(_context)));
        var loaded = Assert.IsType<ConversationState>(await writer.LoadStateAsync());
        Assert.True(loaded.UseRolesEnabled);
        Assert.False(loaded.ShowThinkingEnabled);
        Assert.False(loaded.CollapseToolCallsEnabled);
        Assert.Equal("verbose", loaded.Verbosity);
        Assert.Equal("Named chat", loaded.DisplayName);
        Assert.Equal(7, loaded.Version);
    }

    [Fact]
    public async Task Local_turn_uses_the_same_execution_gate_as_remote_and_scheduled_work()
    {
        var writer = new CliConversationPersistence(_id);
        await writer.LoadStateAsync();
        using (await writer.BeginTurnAsync(default))
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(25));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ConversationExecutionGate.EnterAsync(_id, timeout.Token));
        }
        using var released = await ConversationExecutionGate.EnterAsync(_id, default).WaitAsync(TimeSpan.FromSeconds(3));
    }

    private long JournalCount() => ConfigDatabase.Instance.ExecuteScalar<long>(
        "SELECT COUNT(*) FROM CliConversationRecovery WHERE StateId = @id", new SqliteParameter("@id", _id));
    private static ToolCallRequest Call(string id) => new() { Id = id, Tool = "test", Arguments = "{}" };
}
