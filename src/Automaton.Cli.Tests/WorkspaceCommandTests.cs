using System.Text.Json;
using Automaton.Cli.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Automaton.Cli.Tests;

public sealed class WorkspaceCommandTests
{
    private readonly CliWorkspaceService _workspace = new();
    private readonly string _folder = Directory.CreateDirectory(Path.Combine(CliTestEnvironment.HomeDirectory, "workspace", Guid.NewGuid().ToString("N"))).FullName;

    [Theory]
    [InlineData("rename")]
    [InlineData("archive")]
    [InlineData("delete")]
    [InlineData("export")]
    public async Task Captured_chat_operations_refuse_deleted_identity_instead_of_resolving_a_display_name(string operation)
    {
        var project = _workspace.AddProject(_folder);
        var captured = await _workspace.CreateChatAsync(project.Id, "Original");
        var collision = await _workspace.CreateChatAsync(project.Id, captured.StateId);
        await _workspace.DeleteChatAsync(captured);
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            switch (operation)
            {
                case "rename": await _workspace.RenameChatAsync(captured, "Wrong target"); break;
                case "archive": await _workspace.SetArchivedAsync(captured, true); break;
                case "delete": await _workspace.DeleteChatAsync(captured); break;
                case "export": await _workspace.ExportToFileAsync(captured, Path.Combine(_folder, "export.json"), CancellationToken.None); break;
            }
        });
        Assert.Equal(captured.StateId, _workspace.ResolveChat(collision.StateId).Name);
        Assert.False(_workspace.ResolveChat(collision.StateId).Archived);
        Assert.False(File.Exists(Path.Combine(_folder, "export.json")));
    }

    [Fact]
    public async Task Captured_project_operations_refuse_deleted_identity_and_preserve_name_based_commands()
    {
        var captured = _workspace.AddProject(_folder, "Original project");
        _workspace.RemoveEmptyProject(captured);
        var otherFolder = Directory.CreateDirectory(Path.Combine(_folder, "other")).FullName;
        var collision = _workspace.AddProject(otherFolder, captured.Id);
        Assert.Throws<InvalidOperationException>(() => _workspace.RenameProject(captured, "Wrong project"));
        Assert.Throws<InvalidOperationException>(() => _workspace.RemoveEmptyProject(captured));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _workspace.CreateChatAsync(captured, "Wrong project"));
        Assert.Equal(captured.Id, _workspace.ResolveProject(collision.Id).Name);
        var created = await _workspace.CreateChatAsync(captured.Id, "Name based command");
        Assert.Equal(collision.Id, created.ProjectId); // Explicit command names remain supported.
    }

    [Fact]
    public async Task Chat_identity_is_revalidated_after_waiting_for_the_execution_gate()
    {
        var project = _workspace.AddProject(_folder); var captured = await _workspace.CreateChatAsync(project.Id, "Original");
        var collision = await _workspace.CreateChatAsync(project.Id, captured.ThreadId);
        var lease = await ConversationExecutionGate.EnterAsync(captured.StateId, CancellationToken.None);
        Task<CliChat> pending;
        try
        {
            pending = _workspace.RenameChatAsync(captured, "Must not be applied");
            Assert.False(pending.IsCompleted);
            ConfigDatabase.Instance.DeleteThread(captured.ThreadId!); // Simulate another process removing the advertised thread.
        }
        finally { lease.Dispose(); }
        await Assert.ThrowsAsync<InvalidOperationException>(() => pending.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(captured.ThreadId, _workspace.ResolveChat(collision.StateId).Name);
    }

    [Fact]
    public async Task Empty_profile_can_register_a_project_create_a_chat_and_export_without_a_provider_or_UI()
    {
        var added = await Command("project", "add", _folder, "--name", "Workspace test");
        var projectId = added.GetProperty("data").GetProperty("id").GetString()!;
        var created = await Command("chat", "create", "--project", projectId, "--name", "First chat");
        var stateId = created.GetProperty("data").GetProperty("stateId").GetString()!;
        var threadId = created.GetProperty("data").GetProperty("threadId").GetString()!;
        var list = await Command("chat", "list", "--project", projectId);
        Assert.Equal(stateId, Assert.Single(list.GetProperty("data").EnumerateArray()).GetProperty("stateId").GetString());
        var renamed = await Command("chat", "rename", threadId, "Renamed chat");
        Assert.Equal("Renamed chat", renamed.GetProperty("data").GetProperty("name").GetString());
        var exported = await Command("chat", "export", threadId);
        Assert.Equal(_folder, exported.GetProperty("data").GetProperty("state").GetProperty("directory").GetString());
        Assert.Empty(Directory.EnumerateFileSystemEntries(_folder)); // identity is a database key, not a JSON file
        var state = Assert.IsType<ConversationState>(await new CliConversationPersistence(stateId).LoadStateAsync());
        Assert.Equal(projectId, state.ProjectId);
        Assert.Equal(_folder, state.Worktree);
    }

    [Fact]
    public async Task Archive_restore_and_rename_preserve_thread_flags_and_conversation_contents()
    {
        var project = _workspace.AddProject(_folder);
        var chat = await _workspace.CreateChatAsync(project.Id);
        var db = ConfigDatabase.Instance;
        db.Execute("UPDATE Threads SET IsAutomationEnabled=1, IsDreamEnabled=1 WHERE Id=@id", new SqliteParameter("@id", chat.ThreadId));
        var saved = new ConversationPersistenceService(chat.StateId, project.Id);
        var state = Assert.IsType<ConversationState>(await saved.LoadStateAsync());
        state.Messages.Add(new Message { Id = Guid.NewGuid().ToString(), Role = "assistant", Content = "Preserve this work" });
        Assert.True(await saved.SaveStateAsync(state));
        await _workspace.RenameChatAsync(chat.ThreadId!, "New title");
        Assert.True((await _workspace.SetArchivedAsync(chat.ThreadId!, true)).Archived);
        Assert.Empty(_workspace.Chats(project: project.Id));
        Assert.Single(_workspace.Chats(true, project.Id));
        Assert.False((await _workspace.SetArchivedAsync(chat.ThreadId!, false)).Archived);
        var row = db.GetThread(chat.ThreadId!)!;
        Assert.Equal(1L, row["IsAutomationEnabled"]);
        Assert.Equal(1L, row["IsDreamEnabled"]);
        var restored = Assert.IsType<ConversationState>(await saved.LoadStateAsync());
        Assert.Equal("Preserve this work", Assert.Single(restored.Messages).Content);
    }

    [Fact]
    public async Task Failed_chat_creation_rolls_back_thread_and_state_together()
    {
        var project = _workspace.AddProject(_folder);
        var trigger = "fail_chat_" + Guid.NewGuid().ToString("N");
        var db = ConfigDatabase.Instance;
        db.Execute($"CREATE TRIGGER {trigger} BEFORE INSERT ON ConversationState WHEN NEW.ProjectId='{project.Id}' BEGIN SELECT RAISE(FAIL, 'Injected failure'); END");
        try { await Assert.ThrowsAsync<IOException>(() => _workspace.CreateChatAsync(project.Id)); }
        finally { db.Execute($"DROP TRIGGER {trigger}"); }
        Assert.Empty(db.Query("SELECT Id FROM Threads WHERE ProjectId=@id", new SqliteParameter("@id", project.Id)));
        Assert.Equal(0, db.ExecuteScalar<long>("SELECT COUNT(*) FROM ConversationState WHERE ProjectId=@id", new SqliteParameter("@id", project.Id)));
    }

    [Fact]
    public async Task Export_retains_full_history_tool_metadata_and_recovery_without_consuming_it()
    {
        var project = _workspace.AddProject(_folder);
        var chat = await _workspace.CreateChatAsync(project.Id);
        var persistence = new CliConversationPersistence(chat.StateId, project.Id);
        var state = Assert.IsType<ConversationState>(await persistence.LoadStateAsync());
        state.Messages.Add(new Message { Id = Guid.NewGuid().ToString(), Role = "user", Content = "Original history" });
        Assert.True(await persistence.SaveStateAsync(state));
        var context = new ToolContext { Directory = _folder, Worktree = _folder, ProjectId = project.Id, SessionId = state.SessionId,
            Messages = [.. state.Messages, new Message { Id = Guid.NewGuid().ToString(), Role = "assistant", Content = "Unfinished reply" }] };
        persistence.Checkpoint(persistence.CreateState(context));
        var exported = _workspace.Export(chat.StateId);
        Assert.Contains(exported.FullTranscript, message => message["Content"] as string == "Original history");
        Assert.NotNull(exported.Recovery);
        Assert.Contains("Unfinished reply", (string)exported.Recovery["Snapshot"]!);
        Assert.NotNull(_workspace.Export(chat.StateId).Recovery);
        var recovered = await Command("chat", "recover", chat.StateId);
        Assert.Equal(0, recovered.GetProperty("exitCode").GetInt32());
        Assert.Null(_workspace.Export(chat.StateId).Recovery);
    }

    [Fact]
    public async Task Standalone_runs_and_recovery_only_chats_are_discoverable_exportable_and_deletable()
    {
        var id = "workspace-recovery-" + Guid.NewGuid().ToString("N");
        var persistence = new CliConversationPersistence(id);
        await persistence.LoadStateAsync();
        persistence.Checkpoint(new ConversationState { Directory = _folder, Worktree = _folder,
            Messages = [new Message { Id = Guid.NewGuid().ToString(), Role = "user", Content = "Uncommitted input" }] });
        Assert.Equal(id, _workspace.ResolveChat(id).StateId);
        Assert.NotNull(_workspace.Export(id).Recovery);
        await _workspace.DeleteChatAsync(id);
        Assert.Throws<ArgumentException>(() => _workspace.ResolveChat(id));
    }

    [Fact]
    public async Task Permanent_chat_delete_removes_its_archives_and_journal_but_preserves_other_chats_and_files()
    {
        var project = _workspace.AddProject(_folder);
        var remove = await _workspace.CreateChatAsync(project.Id, "Remove");
        var keep = await _workspace.CreateChatAsync(project.Id, "Keep");
        await File.WriteAllTextAsync(Path.Combine(_folder, "keep.txt"), "Workspace files stay");
        var archive = new ConversationPersistenceService(remove.StateId, project.Id).ArchiveAndClearState();
        var persistence = new CliConversationPersistence(remove.StateId, project.Id);
        persistence.Checkpoint(new ConversationState { Directory = _folder, Worktree = _folder });
        await _workspace.DeleteChatAsync(remove.ThreadId!);
        Assert.Equal(keep.StateId, Assert.Single(_workspace.Chats(true, project.Id)).StateId);
        Assert.Equal(0, ConfigDatabase.Instance.ExecuteScalar<long>("SELECT COUNT(*) FROM ConversationState WHERE Id=@id", new SqliteParameter("@id", archive)));
        Assert.Equal("Workspace files stay", await File.ReadAllTextAsync(Path.Combine(_folder, "keep.txt")));
    }

    [Fact]
    public async Task Ambiguous_names_are_rejected_and_empty_project_removal_does_not_remove_its_folder()
    {
        var project = _workspace.AddProject(_folder, "Named project");
        Assert.Equal(project.Id, _workspace.AddProject(_folder, "Duplicate request").Id);
        await _workspace.CreateChatAsync(project.Id, "Same name");
        await _workspace.CreateChatAsync(project.Id, "Same name");
        Assert.Throws<ArgumentException>(() => _workspace.ResolveChat("Same name", project.Id));
        Assert.Throws<InvalidOperationException>(() => _workspace.RemoveEmptyProject(project.Id));
        var empty = _workspace.AddProject(Directory.CreateDirectory(Path.Combine(_folder, "empty")).FullName);
        _workspace.RemoveEmptyProject(empty.Id);
        Assert.True(Directory.Exists(empty.Path));
        Assert.Throws<ArgumentException>(() => _workspace.ResolveProject(empty.Id));
    }

    [Theory]
    [InlineData("chat", "delete", "id")]
    [InlineData("project", "remove", "id")]
    [InlineData("chat", "create")]
    [InlineData("chat", "list", "--format", "jsonl")]
    [InlineData("project", "show", "id", "--name", "ignored")]
    [InlineData("chat", "archive", "id", "--yes")]
    public void Workspace_parser_rejects_unsafe_or_ignored_arguments(params string[] args)
        => Assert.Throws<ArgumentException>(() => CliCommandLine.Parse(args));

    [Fact]
    public void Interactive_resume_and_new_project_chat_options_are_explicit()
    {
        Assert.Equal("id", CliCommandLine.Parse(["chat", "--resume", "id"]).Resume);
        Assert.Equal("Name", CliCommandLine.Parse(["chat", "--project", "id", "--name", "Name"]).Name);
        Assert.Throws<ArgumentException>(() => CliCommandLine.Parse(["chat", "--resume", "id", "--project", "other"]));
    }

    private static async Task<JsonElement> Command(params string[] args)
    {
        var command = CliCommandLine.Parse([.. args, "--format", "json"]).Workspace!;
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = await CliWorkspaceCommand.DispatchAsync(command, output, error, default);
        Assert.True(exit == 0, error + output.ToString());
        return JsonSerializer.Deserialize<JsonElement>(output.ToString());
    }
}
