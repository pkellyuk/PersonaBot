using System.Text.Json;
using System.Text.Json.Nodes;
using Automaton.Cli.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Automaton.Cli.Tests;

public sealed class ChatCloneTests
{
    private readonly CliWorkspaceService _workspace = new();
    private readonly ConfigDatabase _db = ConfigDatabase.Instance;
    private CliProject Project() => _workspace.AddProject(Directory.CreateDirectory(Path.Combine(CliTestEnvironment.HomeDirectory, "clone", Guid.NewGuid().ToString("N"))).FullName, "Clone fixture");
    private async Task<CliChat> RichChat(CliProject project)
    {
        var chat = await _workspace.CreateChatAsync(project.Id, "Source");
        var persistence = new ConversationPersistenceService(chat.StateId, project.Id);
        var state = (await persistence.LoadStateAsync())!;
        state.SelectedProviderKey = "fixture"; state.SelectedModelId = "fixture-model"; state.ReasoningEffort = "high"; state.Verbosity = "terse";
        state.FullPermissionMode = true; state.ShowThinkingEnabled = false;
        state.Messages.Add(new Message { Id = "old-message", Role = "user", Content = "History before compaction" });
        Assert.True(await persistence.SaveStateAsync(state));
        state.Messages = [new() { Id = "current-message", Role = "assistant", Content = "Current reply" }];
        Assert.True(await persistence.SaveStateAsync(state));
        Assert.True(_db.RecordConversationSummary(chat.StateId, "Earlier work was compacted."));
        _db.SetMemoryTag(chat.StateId, "old-message", 8);
        _db.SetMemoryTag(chat.StateId, (string)_db.LoadConversationSummaries(chat.StateId).Single()["Id"]!, 6);
        _db.Execute("UPDATE Threads SET IsAutomationEnabled=1, IsDreamEnabled=1 WHERE Id=@id", new SqliteParameter("@id", chat.ThreadId));
        _db.Execute("UPDATE ConversationMessages SET Parts='[{\"type\":\"text\",\"text\":\"part\"}]', Attachments='[{\"id\":\"attachment-reference\"}]' WHERE StateId=@id", new SqliteParameter("@id", chat.StateId));
        var raw = JsonNode.Parse((string)_workspace.Export(chat).Metadata!["State"]!)!.AsObject();
        raw["futurePreference"] = new JsonObject { ["keep"] = true }; raw["isProcessing"] = true; raw["statusText"] = "Generating";
        _db.Execute("UPDATE ConversationState SET State=@state WHERE Id=@id", new("@state", raw.ToJsonString()), new("@id", chat.StateId));
        return chat;
    }

    [Fact]
    public async Task Clone_preserves_settings_full_history_summaries_attachments_tags_and_unknown_fields_with_independent_identity()
    {
        var project = Project(); var source = await RichChat(project); var before = JsonSerializer.Serialize(_workspace.Export(source));
        var clone = await _workspace.CloneChatAsync(source);
        Assert.NotEqual(source.StateId, clone.StateId); Assert.NotEqual(source.ThreadId, clone.ThreadId); Assert.Equal("Source - copy", clone.Name);
        Assert.Equal(project.Id, clone.ProjectId); Assert.False(clone.Archived);
        Assert.Equal(before, JsonSerializer.Serialize(_workspace.Export(source)));
        var copied = _workspace.Export(clone); var raw = copied.State!.Value;
        Assert.Equal(clone.ThreadId, raw.GetProperty("sessionId").GetString()); Assert.Equal(clone.Name, raw.GetProperty("displayName").GetString());
        Assert.True(raw.GetProperty("futurePreference").GetProperty("keep").GetBoolean()); Assert.False(raw.GetProperty("isProcessing").GetBoolean());
        Assert.Equal(JsonValueKind.Null, raw.GetProperty("statusText").ValueKind); Assert.Equal(0, raw.GetProperty("revision").GetInt64());
        var loaded = (await new ConversationPersistenceService(clone.StateId, project.Id).LoadStateAsync())!;
        Assert.Equal("fixture-model", loaded.SelectedModelId); Assert.Equal("fixture", loaded.SelectedProviderKey);
        Assert.Equal("high", loaded.ReasoningEffort); Assert.Equal("terse", loaded.Verbosity); Assert.True(loaded.FullPermissionMode); Assert.False(loaded.ShowThinkingEnabled);
        Assert.Equal(project.Path, loaded.Directory); Assert.Equal(project.Path, loaded.Worktree);
        Assert.Contains(copied.FullTranscript, row => row["Content"] as string == "History before compaction");
        Assert.Contains(copied.FullTranscript, row => row["Content"] as string == "Earlier work was compacted.");
        var projection = Assert.Single(copied.Projection); Assert.Contains("attachment-reference", (string)projection["Attachments"]!); Assert.Contains("part", (string)projection["Parts"]!);
        Assert.NotEqual(_workspace.Export(source).Projection.Single()["Id"], projection["Id"]);
        var summaryId = (string)_db.LoadConversationSummaries(clone.StateId).Single()["Id"]!;
        var tags = _db.LoadMemoryTags([clone.StateId]); Assert.Equal(8, tags[ConfigDatabase.MemoryTagKey(clone.StateId, "old-message")]);
        Assert.Equal(6, tags[ConfigDatabase.MemoryTagKey(clone.StateId, summaryId)]);
        Assert.Equal(1L, _db.GetThread(clone.ThreadId!)!["IsAutomationEnabled"]); Assert.Equal(1L, _db.GetThread(clone.ThreadId!)!["IsDreamEnabled"]);
        await _workspace.DeleteChatAsync(source);
        Assert.Contains(_workspace.Export(clone).FullTranscript, row => row["Content"] as string == "History before compaction");
    }

    [Theory]
    [InlineData("Threads")]
    [InlineData("ConversationState")]
    [InlineData("ConversationMessages")]
    [InlineData("ConversationMessagesFull")]
    [InlineData("ConversationSummaries")]
    [InlineData("MemoryTags")]
    public async Task Failure_in_any_clone_table_rolls_back_all_new_rows(string table)
    {
        var project = Project(); var source = await RichChat(project); var trigger = "clone_fail_" + Guid.NewGuid().ToString("N");
        var condition = table is "Threads" or "ConversationState" ? $"NEW.ProjectId='{project.Id}' AND NEW.Id<>'{(table == "Threads" ? source.ThreadId : source.StateId)}'"
            : $"NEW.StateId LIKE 'projects/{project.Id}/%' AND NEW.StateId<>'{source.StateId}'";
        _db.Execute($"CREATE TRIGGER {trigger} BEFORE INSERT ON {table} WHEN {condition} BEGIN SELECT RAISE(FAIL, 'Injected clone failure'); END");
        try { await Assert.ThrowsAsync<SqliteException>(() => _workspace.CloneChatAsync(source)); }
        finally { _db.Execute($"DROP TRIGGER {trigger}"); }
        Assert.Equal(source.StateId, Assert.Single(_workspace.Chats(true, project.Id)).StateId);
        Assert.Single(_db.Query("SELECT Id FROM ConversationState WHERE ProjectId=@project", new SqliteParameter("@project", project.Id)));
        foreach (var child in new[] { "ConversationMessages", "ConversationMessagesFull", "ConversationSummaries", "MemoryTags" })
            Assert.Equal(0L, _db.ExecuteScalar<long>($"SELECT COUNT(*) FROM {child} WHERE StateId LIKE @prefix AND StateId<>@source", new("@prefix", $"projects/{project.Id}/%"), new("@source", source.StateId)));
    }

    [Fact]
    public async Task Clone_refuses_pending_recovery_without_consuming_or_copying_it()
    {
        var project = Project(); var source = await _workspace.CreateChatAsync(project.Id);
        var persistence = new CliConversationPersistence(source.StateId, project.Id); var state = (await persistence.LoadStateAsync())!;
        persistence.Checkpoint(state);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _workspace.CloneChatAsync(source));
        Assert.Single(_workspace.Chats(true, project.Id)); Assert.NotNull(_workspace.Export(source).Recovery);
    }

    [Fact]
    public async Task Metadata_only_thread_clones_as_a_valid_empty_chat_and_archived_source_clones_active()
    {
        var project = Project(); var source = await _workspace.CreateChatAsync(project.Id);
        await _workspace.SetArchivedAsync(source, true);
        _db.Execute("DELETE FROM ConversationState WHERE Id=@id", new SqliteParameter("@id", source.StateId));
        var clone = await _workspace.CloneChatAsync(source);
        Assert.False(clone.Archived); Assert.True(_workspace.ResolveChat(source.StateId).Archived);
        var state = (await new ConversationPersistenceService(clone.StateId, project.Id).LoadStateAsync())!;
        Assert.Empty(state.Messages); Assert.Equal(project.Id, state.ProjectId); Assert.Equal(project.Path, state.Directory);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("[]")]
    public async Task Unreadable_source_state_never_creates_a_partial_clone(string json)
    {
        var project = Project(); var source = await _workspace.CreateChatAsync(project.Id);
        _db.Execute("UPDATE ConversationState SET State=@state WHERE Id=@id", new("@state", json), new("@id", source.StateId));
        await Assert.ThrowsAnyAsync<Exception>(() => _workspace.CloneChatAsync(source));
        Assert.Single(_workspace.Chats(true, project.Id));
    }

    [Fact]
    public async Task Cancelled_gate_wait_does_not_create_rows_and_stale_capture_does_not_resolve_a_name()
    {
        var project = Project(); var source = await _workspace.CreateChatAsync(project.Id);
        using var stop = new CancellationTokenSource();
        using (var lease = await ConversationExecutionGate.EnterAsync(source.StateId, CancellationToken.None))
        {
            var pending = _workspace.CloneChatAsync(source, token: stop.Token); Assert.False(pending.IsCompleted);
            stop.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(3)));
        }
        Assert.Single(_workspace.Chats(true, project.Id));
        var collision = await _workspace.CreateChatAsync(project.Id, source.StateId); await _workspace.DeleteChatAsync(source);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _workspace.CloneChatAsync(source));
        Assert.Equal(collision.StateId, Assert.Single(_workspace.Chats(true, project.Id)).StateId);
    }

    [Fact]
    public async Task Clone_command_runs_without_provider_or_terminal_and_validates_its_arguments()
    {
        var project = Project(); var source = await _workspace.CreateChatAsync(project.Id);
        var command = CliWorkspaceCommand.Parse(["chat", "clone", source.ThreadId!, "--name", "Branch", "--format", "json"]);
        using var output = new StringWriter(); using var error = new StringWriter();
        Assert.Equal(0, await CliWorkspaceCommand.DispatchAsync(command, output, error, CancellationToken.None));
        var json = JsonDocument.Parse(output.ToString()).RootElement;
        Assert.Equal("Branch", json.GetProperty("data").GetProperty("name").GetString()); Assert.Equal(2, _workspace.Chats(true, project.Id).Count);
        Assert.Throws<ArgumentException>(() => CliWorkspaceCommand.Parse(["chat", "clone"]));
        Assert.Throws<ArgumentException>(() => CliWorkspaceCommand.Parse(["chat", "clone", source.ThreadId!, "--project", project.Id]));
    }

    [Fact]
    public async Task Clone_revalidates_source_identity_after_waiting_for_a_turn_to_finish()
    {
        var project = Project(); var source = await _workspace.CreateChatAsync(project.Id);
        var collision = await _workspace.CreateChatAsync(project.Id, source.ThreadId);
        var lease = await ConversationExecutionGate.EnterAsync(source.StateId, CancellationToken.None);
        Task<CliChat> pending;
        try
        {
            pending = _workspace.CloneChatAsync(source); Assert.False(pending.IsCompleted);
            _db.DeleteThread(source.ThreadId!);
        }
        finally { lease.Dispose(); }
        await Assert.ThrowsAsync<InvalidOperationException>(() => pending.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(source.ThreadId, _workspace.ResolveChat(collision.StateId).Name);
        Assert.DoesNotContain(_workspace.Chats(true, project.Id), chat => chat.Name.EndsWith(" - copy"));
    }

    [Fact]
    public async Task Standalone_workspace_chat_clones_without_inventing_a_project_or_thread()
    {
        var stateId = "standalone-clone-source-" + Guid.NewGuid().ToString("N");
        var state = new ConversationState { DisplayName = "Workspace chat", Directory = CliTestEnvironment.HomeDirectory, Worktree = CliTestEnvironment.HomeDirectory,
            Messages = [new() { Id = "standalone-message", Role = "user", Content = "Keep my workspace history" }] };
        Assert.True(await new ConversationPersistenceService(stateId).SaveStateAsync(state));
        var clone = await _workspace.CloneChatAsync(_workspace.ResolveChat(stateId));
        Assert.Null(clone.ProjectId); Assert.Null(clone.ThreadId); Assert.NotEqual(stateId, clone.StateId);
        var loaded = (await new ConversationPersistenceService(clone.StateId).LoadStateAsync())!;
        Assert.Equal("Keep my workspace history", Assert.Single(loaded.Messages).Content); Assert.Equal(state.Directory, loaded.Directory);
        Assert.Equal(clone.StateId, _workspace.ResolveChat(clone.StateId).StateId);
        await _workspace.DeleteChatAsync(_workspace.ResolveChat(stateId)); await _workspace.DeleteChatAsync(clone);
    }
}
