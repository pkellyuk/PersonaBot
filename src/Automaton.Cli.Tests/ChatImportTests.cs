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

public sealed class ChatImportTests
{
    private readonly CliWorkspaceService _workspace = new();
    private readonly ConfigDatabase _db = ConfigDatabase.Instance;
    private string Folder => Directory.CreateDirectory(Path.Combine(CliTestEnvironment.HomeDirectory, "imports", Guid.NewGuid().ToString("N"))).FullName;
    private CliProject Project() => _workspace.AddProject(Folder, "Import fixture");
    private async Task<(CliChat Chat, string File)> Export()
    {
        var project = Project(); var chat = await _workspace.CreateChatAsync(project.Id, "Export source");
        var persistence = new ConversationPersistenceService(chat.StateId, project.Id);
        var state = (await persistence.LoadStateAsync())!;
        state.Messages = [new Message { Id = "old", Role = "user", Content = "Before compaction" }];
        Assert.True(await persistence.SaveStateAsync(state));
        state.Messages = [new Message { Id = "current", Role = "assistant", Content = "Current answer" }];
        state.FullPermissionMode = true; state.IsProcessing = true; state.SelectedModelId = "source-model";
        Assert.True(await persistence.SaveStateAsync(state));
        Assert.True(_db.RecordConversationSummary(chat.StateId, "Compacted history"));
        _db.SetMemoryTag(chat.StateId, "old", 9);
        _db.SetMemoryTag(chat.StateId, (string)_db.LoadConversationSummaries(chat.StateId).Single()["Id"]!, 6);
        var raw = JsonNode.Parse((string)_workspace.Export(chat).Metadata!["State"]!)!;
        raw["futureSetting"] = new JsonObject { ["retained"] = true };
        _db.Execute("UPDATE ConversationState SET State=@state WHERE Id=@id", new("@state", raw.ToJsonString()), new("@id", chat.StateId));
        var file = Path.Combine(Folder, "chat.json"); await _workspace.ExportToFileAsync(chat, file, default);
        return (chat, file);
    }
    private static async Task Edit(string path, Action<JsonObject> change)
    {
        var root = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject(); change(root); await File.WriteAllTextAsync(path, root.ToJsonString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Round_trip_preserves_complete_history_chapters_tags_and_unknown_fields_in_new_ASK_identity(bool standalone)
    {
        var (source, file) = await Export(); var before = JsonSerializer.Serialize(_workspace.Export(source)); var bytes = await File.ReadAllBytesAsync(file);
        var owner = standalone ? null : Project();
        var review = await _workspace.ReviewChatImportAsync(file, owner, "Imported copy");
        var imported = await _workspace.ImportChatAsync(review); var exported = _workspace.Export(imported);
        Assert.Equal(before, JsonSerializer.Serialize(_workspace.Export(source))); Assert.Equal(bytes, await File.ReadAllBytesAsync(file));
        Assert.NotEqual(source.StateId, imported.StateId); Assert.Equal(owner?.Id, imported.ProjectId); Assert.False(imported.Archived);
        var state = (await new ConversationPersistenceService(imported.StateId, owner?.Id).LoadStateAsync())!;
        Assert.False(state.FullPermissionMode); Assert.False(state.IsProcessing); Assert.Equal(owner?.Path ?? "", state.Directory); Assert.Equal(state.Directory, state.Worktree);
        Assert.Equal("source-model", state.SelectedModelId); Assert.Equal("Imported copy", exported.State!.Value.GetProperty("displayName").GetString());
        Assert.True(exported.State!.Value.GetProperty("futureSetting").GetProperty("retained").GetBoolean());
        Assert.Contains(exported.FullTranscript, row => (string?)row["Content"] == "Before compaction"); Assert.Single(exported.Summaries);
        Assert.NotEqual(_workspace.Export(source).Summaries.Single()["Id"], exported.Summaries.Single()["Id"]);
        Assert.Equal(2, exported.MemoryTags.Count); var tags = _db.LoadMemoryTags([imported.StateId]);
        Assert.Equal(9, tags[ConfigDatabase.MemoryTagKey(imported.StateId, "old")]);
        Assert.Equal(6, tags[ConfigDatabase.MemoryTagKey(imported.StateId, (string)exported.Summaries.Single()["Id"]!)]);
        if (owner != null) { var thread = _db.GetThread(imported.ThreadId!)!; Assert.Equal(0L, thread["IsAutomationEnabled"]); Assert.Equal(0L, thread["IsDreamEnabled"]); }
    }

    [Fact]
    public async Task Successful_command_result_wrapper_and_older_exports_without_optional_stores_are_supported()
    {
        var (_, file) = await Export();
        var root = JsonNode.Parse(await File.ReadAllTextAsync(file))!; root.AsObject().Remove("summaries"); root.AsObject().Remove("memoryTags"); root.AsObject().Remove("rawHistory");
        await File.WriteAllTextAsync(file, new JsonObject { ["schemaVersion"] = 1, ["type"] = "result", ["command"] = "chat export", ["exitCode"] = 0, ["data"] = root }.ToJsonString());
        var imported = await _workspace.ImportChatAsync(await _workspace.ReviewChatImportAsync(file, null));
        Assert.Contains(_workspace.Export(imported).FullTranscript, row => (string?)row["Content"] == "Before compaction");
    }

    [Fact]
    public async Task UTF8_BOM_is_supported_and_missing_name_requires_an_explicit_override()
    {
        var (_, file) = await Export();
        await Edit(file, root => root["chat"]!["name"] = null);
        var bytes = await File.ReadAllBytesAsync(file); await File.WriteAllBytesAsync(file, new byte[] { 0xef, 0xbb, 0xbf }.Concat(bytes).ToArray());
        await Assert.ThrowsAsync<ArgumentException>(() => _workspace.ReviewChatImportAsync(file, null));
        var imported = await _workspace.ImportChatAsync(await _workspace.ReviewChatImportAsync(file, null, "Named import")); Assert.Equal("Named import", imported.Name);
    }

    [Theory]
    [InlineData("schema")]
    [InlineData("owner")]
    [InlineData("duplicate-row")]
    [InlineData("recovery")]
    [InlineData("null-messages")]
    [InlineData("duplicate-property")]
    [InlineData("failed-wrapper")]
    public async Task Malformed_or_unresolved_exports_are_refused_without_creating_destination_rows(string fault)
    {
        var (_, file) = await Export(); var owner = Project();
        await Edit(file, root =>
        {
            switch (fault)
            {
                case "schema": root["schemaVersion"] = 99; break;
                case "owner": root["rawHistory"]![0]!["StateId"] = "different-chat"; break;
                case "duplicate-row": root["projection"]!.AsArray().Add(root["projection"]![0]!.DeepClone()); break;
                case "recovery": root["recovery"] = new JsonObject { ["Snapshot"] = "preserve" }; break;
                case "null-messages": root["state"]!["messages"] = null; break;
            }
        });
        if (fault == "duplicate-property") await File.WriteAllTextAsync(file, "{\"schemaVersion\":1,\"SchemaVersion\":2}");
        if (fault == "failed-wrapper") await File.WriteAllTextAsync(file, "{\"type\":\"result\",\"command\":\"chat export\",\"exitCode\":1,\"data\":null}");
        await Assert.ThrowsAnyAsync<Exception>(() => _workspace.ReviewChatImportAsync(file, owner)); Assert.Empty(_workspace.Chats(true, owner.Id));
    }

    [Theory]
    [InlineData("Threads")]
    [InlineData("ConversationState")]
    [InlineData("ConversationMessages")]
    [InlineData("ConversationMessagesFull")]
    [InlineData("ConversationSummaries")]
    [InlineData("MemoryTags")]
    public async Task Any_store_write_failure_rolls_back_entire_import(string table)
    {
        var (_, file) = await Export(); var owner = Project(); var review = await _workspace.ReviewChatImportAsync(file, owner);
        var trigger = "import_fail_" + Guid.NewGuid().ToString("N");
        var scope = table is "Threads" or "ConversationState" ? $"NEW.ProjectId='{owner.Id}'" : $"NEW.StateId LIKE 'projects/{owner.Id}/%'";
        _db.Execute($"CREATE TRIGGER {trigger} BEFORE INSERT ON {table} WHEN {scope} BEGIN SELECT RAISE(FAIL,'import failure'); END");
        try { await Assert.ThrowsAnyAsync<Exception>(() => _workspace.ImportChatAsync(review)); } finally { _db.Execute($"DROP TRIGGER {trigger}"); }
        Assert.Empty(_workspace.Chats(true, owner.Id));
        foreach (var child in new[] { "ConversationMessages", "ConversationMessagesFull", "ConversationSummaries", "MemoryTags" })
            Assert.Equal(0L, _db.ExecuteScalar<long>($"SELECT COUNT(*) FROM {child} WHERE StateId LIKE @prefix", new SqliteParameter("@prefix", "projects/" + owner.Id + "/%")));
    }

    [Fact]
    public async Task Confirmation_uses_reviewed_bytes_and_rechecks_destination_identity_and_cancellation()
    {
        var (_, file) = await Export(); var owner = Project(); var review = await _workspace.ReviewChatImportAsync(file, owner);
        await File.WriteAllTextAsync(file, "changed after review");
        var imported = await _workspace.ImportChatAsync(review); Assert.Equal("Export source", imported.Name);
        using var stop = new CancellationTokenSource(); stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _workspace.ImportChatAsync(review, stop.Token));
        _db.Execute("UPDATE Projects SET Path=@path WHERE Id=@id", new("@path", Folder), new("@id", owner.Id));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _workspace.ImportChatAsync(review));
        Assert.Single(_workspace.Chats(true, owner.Id));
    }

    [Fact]
    public async Task Imported_attachments_cannot_reference_existing_local_paths_or_cache_ids()
    {
        var (_, file) = await Export(); var secret = Path.Combine(Folder, "local.txt"); await File.WriteAllTextAsync(secret, "unrelated local bytes");
        var attachment = new JsonObject { ["id"] = "existing-cache-id", ["fileName"] = "file", ["stagedPath"] = secret, ["base64Data"] = "c2VjcmV0", ["kind"] = "staged" };
        await Edit(file, root =>
        {
            root["state"]!["messages"]![0]!["attachments"] = new JsonArray(attachment.DeepClone());
            foreach (var key in new[] { "projection", "fullTranscript", "rawHistory" }) foreach (var row in root[key]!.AsArray()) row!["Attachments"] = new JsonArray(attachment.DeepClone()).ToJsonString();
        });
        var imported = await _workspace.ImportChatAsync(await _workspace.ReviewChatImportAsync(file, null)); var exported = _workspace.Export(imported);
        Assert.DoesNotContain(secret, exported.State!.Value.GetRawText()); Assert.DoesNotContain("existing-cache-id", exported.State.Value.GetRawText());
        Assert.Contains("Imported attachment reference", exported.State.Value.GetRawText());
        Assert.All(exported.FullTranscript, row => { Assert.DoesNotContain(secret, (string)row["Attachments"]!); Assert.DoesNotContain("existing-cache-id", (string)row["Attachments"]!); });
        Assert.Equal("unrelated local bytes", await File.ReadAllTextAsync(secret));
    }

    [Theory]
    [InlineData("chat import file --yes")]
    [InlineData("chat import file --standalone")]
    [InlineData("chat import file --project project --standalone --yes")]
    public void Import_requires_confirmation_and_one_explicit_destination(string command) => Assert.Throws<ArgumentException>(() => CliWorkspaceCommand.Parse(command.Split(' ')));

    [Fact]
    public async Task Oversized_files_and_unknown_SQL_columns_are_refused_with_no_partial_import()
    {
        var (_, file) = await Export(); var owner = Project();
        await Edit(file, root => root["rawHistory"]![0]!["unsupportedColumn\"; DELETE FROM Threads; --"] = "value");
        var review = await _workspace.ReviewChatImportAsync(file, owner);
        await Assert.ThrowsAsync<ArgumentException>(() => _workspace.ImportChatAsync(review)); Assert.Empty(_workspace.Chats(true, owner.Id));
        await using (var stream = File.OpenWrite(file)) stream.SetLength(64L * 1024 * 1024 + 1);
        await Assert.ThrowsAsync<ArgumentException>(() => _workspace.ReviewChatImportAsync(file, owner));
    }

    [Theory]
    [InlineData("negative-index")]
    [InlineData("text-index")]
    [InlineData("numeric-content")]
    [InlineData("invalid-parts")]
    public async Task Malformed_historical_column_values_never_commit_an_unloadable_chat(string fault)
    {
        var (_, file) = await Export(); var owner = Project();
        await Edit(file, root =>
        {
            var row = root["rawHistory"]![0]!;
            switch (fault)
            {
                case "negative-index": row["MessageIndex"] = -1; break;
                case "text-index": row["MessageIndex"] = "not an index"; break;
                case "numeric-content": row["Content"] = 17; break;
                case "invalid-parts": row["Parts"] = "{"; break;
            }
        });
        var review = await _workspace.ReviewChatImportAsync(file, owner);
        await Assert.ThrowsAnyAsync<Exception>(() => _workspace.ImportChatAsync(review)); Assert.Empty(_workspace.Chats(true, owner.Id));
    }

    [Fact]
    public async Task Metadata_only_chat_imports_empty_and_pending_tools_are_closed_in_both_history_stores()
    {
        var project = Project(); var source = await _workspace.CreateChatAsync(project.Id, "Metadata only");
        _db.Execute("DELETE FROM ConversationState WHERE Id=@id", new SqliteParameter("@id", source.StateId));
        var file = Path.Combine(Folder, "empty.json"); await _workspace.ExportToFileAsync(source, file, default);
        var empty = await _workspace.ImportChatAsync(await _workspace.ReviewChatImportAsync(file, project));
        Assert.Empty((await new CliConversationPersistence(empty.StateId).LoadStateAsync())!.Messages);
        var persistence = new ConversationPersistenceService(empty.StateId, project.Id); var state = (await persistence.LoadStateAsync())!;
        state.Messages.Add(ConversationMessageFactory.CreateAssistantMessage(new Automaton.AI.Interfaces.AIResponse { ToolCalls = [new() { Id = "pending-import", Tool = "fixture", Arguments = "{}" }] }));
        Assert.True(await persistence.SaveStateAsync(state)); var pending = Path.Combine(Folder, "pending.json"); await _workspace.ExportToFileAsync(empty, pending, default);
        var imported = await _workspace.ImportChatAsync(await _workspace.ReviewChatImportAsync(pending, project));
        Assert.Contains((await new CliConversationPersistence(imported.StateId).LoadStateAsync())!.Messages, message => message.Role == "tool" && message.Content!.Contains("Outcome unknown"));
        Assert.Contains(_workspace.Export(imported).FullTranscript, row => (string?)row["Role"] == "tool" && ((string?)row["Content"])!.Contains("Outcome unknown"));
    }
}
