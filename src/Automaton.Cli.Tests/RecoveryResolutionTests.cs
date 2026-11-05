using System.Text.Json;
using System.Text.Json.Nodes;
using Automaton.AI.Services;
using Automaton.Cli.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Automaton.Cli.Tests;

public sealed class RecoveryResolutionTests
{
    private readonly CliWorkspaceService _workspace = new();
    private readonly ConfigDatabase _db = ConfigDatabase.Instance;
    private async Task<(CliChat Chat, string Saved, string Snapshot)> Seed()
    {
        var folder = Directory.CreateDirectory(Path.Combine(CliTestEnvironment.HomeDirectory, "resolve", Guid.NewGuid().ToString("N"))).FullName;
        var project = _workspace.AddProject(folder, "Recovery project"); var chat = await _workspace.CreateChatAsync(project, "Conflicted chat");
        var persistence = new CliConversationPersistence(chat.StateId, project.Id); var state = (await persistence.LoadStateAsync())!;
        state.Messages = [new() { Id = "checkpoint-message", Role = "assistant", Content = "Interrupted branch" }]; state.FullPermissionMode = true;
        persistence.Checkpoint(state, "uncertain-tool");
        var raw = JsonNode.Parse(Snapshot(chat))!; raw["futureField"] = new JsonObject { ["retained"] = true }; raw["messages"]![0]!["futureMessage"] = "retained";
        _db.Execute("UPDATE CliConversationRecovery SET Snapshot=@raw WHERE StateId=@id", new("@raw", raw.ToJsonString()), new("@id", chat.StateId));
        var canonical = new ConversationPersistenceService(chat.StateId, project.Id); var saved = (await canonical.LoadStateAsync())!;
        saved.Messages = [new() { Id = "saved-message", Role = "assistant", Content = "Newer saved branch" }]; Assert.True(await canonical.SaveStateAsync(saved));
        return (chat, Canonical(chat), Snapshot(chat));
    }
    private string Canonical(CliChat chat) => _db.ExecuteScalar<string>("SELECT State FROM ConversationState WHERE Id=@id", new SqliteParameter("@id", chat.StateId));
    private string Snapshot(CliChat chat) => _db.ExecuteScalar<string>("SELECT Snapshot FROM CliConversationRecovery WHERE StateId=@id", new SqliteParameter("@id", chat.StateId));
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reviewed_resolution_archives_exact_originals_unblocks_source_and_never_overwrites_it(bool fork)
    {
        var (chat, saved, snapshot) = await Seed(); await Assert.ThrowsAsync<IOException>(() => new CliConversationPersistence(chat.StateId).LoadStateAsync());
        var review = _workspace.ReviewRecovery(chat); var result = await _workspace.ResolveRecoveryAsync(chat, review.Token, fork);
        Assert.Equal(saved, Canonical(chat)); Assert.Null(Snapshot(chat));
        var archive = Assert.IsType<Dictionary<string, object?>>(_workspace.RecoveryArchive(chat, result.ArchiveId));
        Assert.Equal(saved, archive["Canonical"]); Assert.Equal(snapshot, archive["Snapshot"]); Assert.Equal(review.Token, archive["ReviewToken"]);
        var reloaded = await new CliConversationPersistence(chat.StateId).LoadStateAsync(); Assert.Equal("Newer saved branch", Assert.Single(reloaded!.Messages).Content);
        if (fork)
        {
            var copy = Assert.IsType<CliChat>(result.RecoveredChat); Assert.NotEqual(chat.StateId, copy.StateId); Assert.Equal(chat.ProjectId, copy.ProjectId);
            var recovered = await new CliConversationPersistence(copy.StateId).LoadStateAsync(); Assert.False(recovered!.FullPermissionMode); Assert.False(recovered.IsProcessing);
            Assert.Equal("Interrupted branch", Assert.Single(recovered.Messages).Content);
            var blob = JsonNode.Parse(Canonical(copy))!; Assert.True(blob["futureField"]!["retained"]!.GetValue<bool>()); Assert.Equal("retained", blob["messages"]![0]!["futureMessage"]!.GetValue<string>());
        }
        else Assert.Null(result.RecoveredChat);
    }
    [Theory]
    [InlineData("canonical")]
    [InlineData("checkpoint")]
    [InlineData("active")]
    [InlineData("column")]
    public async Task Changed_data_refuses_stale_review_without_archiving_or_clearing_checkpoint(string changed)
    {
        var (chat, _, _) = await Seed(); var review = _workspace.ReviewRecovery(chat);
        var sql = changed switch { "canonical" => "UPDATE ConversationState SET Revision=Revision+1 WHERE Id=@id", "column" => "UPDATE ConversationState SET Directory='changed' WHERE Id=@id", "active" => "UPDATE CliConversationRecovery SET ActiveToolCallId='different' WHERE StateId=@id", _ => "UPDATE CliConversationRecovery SET Snapshot=Snapshot || ' ' WHERE StateId=@id" };
        _db.Execute(sql, new SqliteParameter("@id", chat.StateId)); var saved = Canonical(chat); var snapshot = Snapshot(chat);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _workspace.ResolveRecoveryAsync(chat, review.Token, true)); Assert.Equal(saved, Canonical(chat)); Assert.Equal(snapshot, Snapshot(chat));
    }
    [Fact]
    public async Task Archive_write_failure_rolls_back_recovered_chat_and_preserves_original_journal()
    {
        var (chat, saved, snapshot) = await Seed(); var review = _workspace.ReviewRecovery(chat); var chats = _workspace.Chats(true, chat.ProjectId).Count;
        _db.Execute("CREATE TABLE IF NOT EXISTS CliRecoveryArchives (Id TEXT PRIMARY KEY, StateId TEXT NOT NULL, ReviewToken TEXT NOT NULL, Canonical TEXT NOT NULL, CanonicalRevision INTEGER NOT NULL, Snapshot TEXT NOT NULL, BaseRevision INTEGER NOT NULL, ActiveToolCallId TEXT, CapturedAt TEXT NOT NULL, ResolvedAt TEXT NOT NULL, Mode TEXT NOT NULL, ForkStateId TEXT)");
        var trigger = "fail_recovery_" + Guid.NewGuid().ToString("N"); _db.Execute($"CREATE TRIGGER {trigger} BEFORE INSERT ON CliRecoveryArchives WHEN NEW.StateId='{chat.StateId.Replace("'", "''")}' BEGIN SELECT RAISE(ABORT,'fixture archive failure'); END");
        try { await Assert.ThrowsAnyAsync<Exception>(() => _workspace.ResolveRecoveryAsync(chat, review.Token, true)); }
        finally { _db.Execute($"DROP TRIGGER {trigger}"); }
        Assert.Equal(chats, _workspace.Chats(true, chat.ProjectId).Count); Assert.Equal(saved, Canonical(chat)); Assert.Equal(snapshot, Snapshot(chat));
    }
    [Fact]
    public async Task Corrupt_checkpoint_can_be_archived_while_invalid_fork_preserves_everything()
    {
        var (chat, saved, _) = await Seed(); _db.Execute("UPDATE CliConversationRecovery SET Snapshot='not JSON' WHERE StateId=@id", new SqliteParameter("@id", chat.StateId));
        var review = _workspace.ReviewRecovery(chat); await Assert.ThrowsAnyAsync<Exception>(() => _workspace.ResolveRecoveryAsync(chat, review.Token, true)); Assert.Equal("not JSON", Snapshot(chat));
        var result = await _workspace.ResolveRecoveryAsync(chat, review.Token, false); Assert.Equal(saved, Canonical(chat)); Assert.Equal("not JSON", Assert.IsType<Dictionary<string, object?>>(_workspace.RecoveryArchive(chat, result.ArchiveId))["Snapshot"]);
    }
    [Fact]
    public async Task Precancelled_resolution_preserves_checkpoint_and_saved_data()
    {
        var (chat, saved, snapshot) = await Seed(); var review = _workspace.ReviewRecovery(chat); using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _workspace.ResolveRecoveryAsync(chat, review.Token, true, token: cancellation.Token)); Assert.Equal(saved, Canonical(chat)); Assert.Equal(snapshot, Snapshot(chat));
    }
    [Fact]
    public async Task Checkpoint_is_revalidated_after_waiting_for_the_execution_gate()
    {
        var (chat, _, snapshot) = await Seed(); var review = _workspace.ReviewRecovery(chat);
        var gate = await ConversationExecutionGate.EnterAsync(chat.StateId, default);
        var pending = _workspace.ResolveRecoveryAsync(chat, review.Token, false); Assert.False(pending.IsCompleted);
        _db.Execute("UPDATE CliConversationRecovery SET Snapshot=Snapshot || ' ' WHERE StateId=@id", new SqliteParameter("@id", chat.StateId)); gate.Dispose();
        await Assert.ThrowsAsync<InvalidOperationException>(() => pending); Assert.Equal(snapshot + " ", Snapshot(chat));
    }
    [Fact]
    public async Task Archive_history_pages_all_records_and_refuses_another_chats_archive_id()
    {
        var (chat, _, _) = await Seed(); var review = _workspace.ReviewRecovery(chat); var resolved = await _workspace.ResolveRecoveryAsync(chat, review.Token, false);
        for (var index = 0; index < 51; index++) _db.Execute("INSERT INTO CliRecoveryArchives SELECT @new,StateId,ReviewToken,Canonical,CanonicalRevision,Snapshot,BaseRevision,ActiveToolCallId,CapturedAt,ResolvedAt,Mode,ForkStateId FROM CliRecoveryArchives WHERE Id=@old", new("@new", Guid.NewGuid().ToString()), new("@old", resolved.ArchiveId));
        var first = Assert.IsType<CliRecoveryArchivePage>(_workspace.RecoveryArchive(chat)); var second = Assert.IsType<CliRecoveryArchivePage>(_workspace.RecoveryArchive(chat, offset: 50));
        Assert.Equal(50, first.Items.Count); Assert.True(first.HasMore); Assert.Equal(2, second.Items.Count); Assert.False(second.HasMore);
        Assert.Empty(first.Items.Select(row => row["Id"]).Intersect(second.Items.Select(row => row["Id"])));
        var (other, _, _) = await Seed(); Assert.Throws<ArgumentException>(() => _workspace.RecoveryArchive(other, resolved.ArchiveId));
    }
    [Fact]
    public async Task Invalid_owner_is_refused_without_consuming_checkpoint()
    {
        var (chat, _, _) = await Seed(); var raw = JsonNode.Parse(Snapshot(chat))!; raw["projectId"] = "another-project";
        _db.Execute("UPDATE CliConversationRecovery SET Snapshot=@raw WHERE StateId=@id", new("@raw", raw.ToJsonString()), new("@id", chat.StateId));
        var review = _workspace.ReviewRecovery(chat); await Assert.ThrowsAsync<IOException>(() => _workspace.ResolveRecoveryAsync(chat, review.Token, true)); Assert.NotNull(Snapshot(chat));
    }
    [Fact]
    public async Task Interrupted_and_queued_tool_calls_get_explicit_non_replayed_results_in_recovered_copy()
    {
        var (chat, _, _) = await Seed(); var state = JsonSerializer.Deserialize<ConversationState>(Snapshot(chat))!;
        state.Messages.Add(ConversationMessageFactory.CreateAssistantMessage(new Automaton.AI.Interfaces.AIResponse { ToolCalls = [new() { Id = "uncertain-tool", Tool = "fixture", Arguments = "{}" }, new() { Id = "queued-tool", Tool = "fixture", Arguments = "{}" }] }));
        _db.Execute("UPDATE CliConversationRecovery SET Snapshot=@raw WHERE StateId=@id", new("@raw", JsonSerializer.Serialize(state)), new("@id", chat.StateId));
        var review = _workspace.ReviewRecovery(chat); var result = await _workspace.ResolveRecoveryAsync(chat, review.Token, true);
        var copy = (await new CliConversationPersistence(result.RecoveredChat!.StateId).LoadStateAsync())!;
        Assert.Contains(copy.Messages, message => message.Role == "tool" && message.Content!.Contains("Outcome unknown"));
        Assert.Contains(copy.Messages, message => message.Role == "tool" && message.Content!.Contains("Not executed"));
    }
    [Fact]
    public async Task Oversized_checkpoint_is_refused_before_payload_materialization_and_preserved()
    {
        var (chat, _, _) = await Seed(); _db.Execute("UPDATE CliConversationRecovery SET Snapshot=CAST(zeroblob(33554433) AS TEXT) WHERE StateId=@id", new SqliteParameter("@id", chat.StateId));
        Assert.Throws<IOException>(() => _workspace.ReviewRecovery(chat));
        Assert.Equal(33554433L, _db.ExecuteScalar<long>("SELECT length(CAST(Snapshot AS BLOB)) FROM CliConversationRecovery WHERE StateId=@id", new SqliteParameter("@id", chat.StateId)));
    }
    [Theory]
    [InlineData("chat", "recover", "id", "--resolution", "keep-both")]
    [InlineData("chat", "recover", "id", "--resolution", "replace", "--review", "hash", "--yes")]
    [InlineData("chat", "recover", "id", "--review", "hash", "--yes")]
    public void Resolution_parser_requires_explicit_review_choice_and_confirmation(params string[] args) => Assert.Throws<ArgumentException>(() => CliCommandLine.Parse(args));
}
