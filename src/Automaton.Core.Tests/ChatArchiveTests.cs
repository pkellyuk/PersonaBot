using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Automaton.Core.Interfaces;
using Automaton.Core.Services;
using Automaton.Tools.Tools;
using Xunit;

namespace Automaton.Core.Tests;

/// <summary>
/// Renaming, archiving and restoring chats: an archived chat leaves every list but keeps its
/// row and flags, nothing that saves the tree can undo either change, and the manage_chats
/// tool drives it all.
/// </summary>
public sealed class ChatArchiveTests : IDisposable
{
    private const string ProjectId = "project-1";
    private const string OtherProjectId = "project-2";

    private readonly string _directory = Directory.CreateTempSubdirectory("automaton-chatarchive-").FullName;
    private readonly ConfigDatabase _database;
    private readonly ChatThreadCommands _commands;

    public ChatArchiveTests()
    {
        _database = new ConfigDatabase(Path.Combine(_directory, "config.db"));
        _commands = new ChatThreadCommands(_database);

        _database.SaveProject(ProjectId, "Alpha", Path.Combine(_directory, "alpha"));
        _database.SaveProject(OtherProjectId, "Beta", Path.Combine(_directory, "beta"));
    }

    public void Dispose()
    {
        _database.Dispose();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // A connection still closing; the temp folder is left for the OS.
        }
    }

    private string AddThread(string name, string projectId = ProjectId, bool automation = false, bool dream = false, DateTime? lastModified = null)
    {
        var id = Guid.NewGuid().ToString();
        var at = lastModified ?? DateTime.UtcNow;
        _database.SaveThread(id, projectId, name, $"projects/{projectId}/{id}.json", automation, at, at, dream);
        return id;
    }

    [Fact]
    public void Archiving_hides_a_chat_from_lists_and_restoring_brings_it_back()
    {
        var keep = AddThread("Keep me");
        var hide = AddThread("Hide me");

        var result = _commands.SetArchived(_commands.Resolve(hide), archived: true);

        Assert.True(result.Changed);
        Assert.True(result.Thread!.IsArchived);
        Assert.Equal(new[] { keep }, _commands.List(includeArchived: false).Select(t => t.ThreadId));
        Assert.Equal(new[] { hide }, _commands.List(includeArchived: false, archivedOnly: true).Select(t => t.ThreadId));
        Assert.Equal(2, _commands.List(includeArchived: true).Count);

        var restored = _commands.SetArchived(_commands.Resolve(hide), archived: false);

        Assert.True(restored.Changed);
        Assert.False(restored.Thread!.IsArchived);
        Assert.Null(restored.Thread.ArchivedAt);
        Assert.Equal(2, _commands.List(includeArchived: false).Count);
    }

    [Fact]
    public void Archiving_twice_or_restoring_a_live_chat_changes_nothing()
    {
        var id = AddThread("Chat");

        Assert.False(_commands.SetArchived(_commands.Resolve(id), archived: false).Changed);
        Assert.True(_commands.SetArchived(_commands.Resolve(id), archived: true).Changed);
        Assert.False(_commands.SetArchived(_commands.Resolve(id), archived: true).Changed);
    }

    [Fact]
    public void Archiving_keeps_the_rest_of_the_row()
    {
        var lastModified = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        var id = AddThread("Flags", automation: true, dream: true, lastModified: lastModified);

        _commands.SetArchived(_commands.Resolve(id), archived: true);
        _commands.SetArchived(_commands.Resolve(id), archived: false);

        var row = _database.GetThread(id)!;
        Assert.Equal("Flags", row["Name"]);
        Assert.Equal(1L, Convert.ToInt64(row["IsAutomationEnabled"]));
        Assert.Equal(1L, Convert.ToInt64(row["IsDreamEnabled"]));
        Assert.Equal(lastModified.ToString("O"), row["LastModifiedAt"]);
    }

    [Fact]
    public void Saving_the_tree_over_an_archived_chat_leaves_it_archived()
    {
        var id = AddThread("Archived");
        _commands.SetArchived(_commands.Resolve(id), archived: true);

        // What a UI's save does to every row it holds.
        _database.SaveThread(id, ProjectId, "Archived", $"projects/{ProjectId}/{id}.json", false, DateTime.UtcNow, DateTime.UtcNow);

        Assert.True(ConfigDatabase.IsThreadRowArchived(_database.GetThread(id)!));
    }

    [Fact]
    public void Renaming_keeps_the_dream_and_automation_flags()
    {
        var id = AddThread("Old", automation: true, dream: true);

        var result = _commands.Rename(_commands.Resolve(id), "  New  ");

        Assert.True(result.Changed);
        var row = _database.GetThread(id)!;
        Assert.Equal("New", row["Name"]);
        Assert.Equal(1L, Convert.ToInt64(row["IsAutomationEnabled"]));
        Assert.Equal(1L, Convert.ToInt64(row["IsDreamEnabled"]));
    }

    [Fact]
    public void Renaming_to_the_same_name_changes_nothing()
    {
        var id = AddThread("Same");

        Assert.False(_commands.Rename(_commands.Resolve(id), "Same").Changed);
    }

    [Fact]
    public void A_chat_is_found_by_id_state_id_or_name()
    {
        var id = AddThread("Findable");
        var stateId = $"projects/{ProjectId}/{id}.json";

        Assert.Equal(id, _commands.Resolve(id).ThreadId);
        Assert.Equal(id, _commands.Resolve(stateId).ThreadId);
        Assert.Equal(id, _commands.Resolve("findable").ThreadId);
    }

    [Fact]
    public void An_archived_chat_can_still_be_found_to_restore_it()
    {
        var id = AddThread("Gone");
        _commands.SetArchived(_commands.Resolve(id), archived: true);

        Assert.Equal(id, _commands.Resolve("Gone").ThreadId);
    }

    [Fact]
    public void A_shared_name_is_refused_unless_the_project_settles_it()
    {
        AddThread("Notes", ProjectId);
        var beta = AddThread("Notes", OtherProjectId);

        var error = Assert.Throws<InvalidOperationException>(() => _commands.Resolve("Notes"));
        Assert.Contains("2 chats", error.Message);
        Assert.Equal(beta, _commands.Resolve("Notes", project: "Beta").ThreadId);
    }

    [Fact]
    public void An_unknown_chat_is_refused()
    {
        Assert.Throws<InvalidOperationException>(() => _commands.Resolve("nothing like it"));
    }

    [Fact]
    public void Archiving_tells_the_UI()
    {
        var id = AddThread("Watched");
        var seen = new List<ThreadArchiveChangedEventInfo>();
        void Handler(ThreadArchiveChangedEventInfo info)
        {
            if (info.ThreadId == id)
            {
                seen.Add(info);
            }
        }

        SystemEvents.OnThreadArchiveChanged += Handler;
        try
        {
            _commands.SetArchived(_commands.Resolve(id), archived: true);
            _commands.SetArchived(_commands.Resolve(id), archived: false);
        }
        finally
        {
            SystemEvents.OnThreadArchiveChanged -= Handler;
        }

        Assert.Equal(
            new[] { new ThreadArchiveChangedEventInfo(ProjectId, id, true), new ThreadArchiveChangedEventInfo(ProjectId, id, false) },
            seen);
    }

    [Fact]
    public async Task The_tool_archives_the_chat_it_is_in_when_none_is_named()
    {
        var id = AddThread("Current");
        var tool = new ManageChatsTool(() => _commands);

        var result = await tool.ExecuteAsync(
            "{\"action\":\"archive\"}",
            new ToolContext { ConversationStateId = $"projects/{ProjectId}/{id}.json" });

        Assert.Equal("Archived chat", result.Title);
        Assert.True(ConfigDatabase.IsThreadRowArchived(_database.GetThread(id)!));
    }

    [Fact]
    public async Task The_tool_renames_lists_and_restores_by_name()
    {
        var id = AddThread("Draft");
        var tool = new ManageChatsTool(() => _commands);
        var context = new ToolContext();

        await tool.ExecuteAsync("{\"action\":\"rename\",\"chat\":\"Draft\",\"name\":\"Final\"}", context);
        await tool.ExecuteAsync("{\"action\":\"archive\",\"chat\":\"Final\"}", context);

        var live = await tool.ExecuteAsync("{\"action\":\"list\"}", context);
        var archived = await tool.ExecuteAsync("{\"action\":\"list\",\"archivedOnly\":true}", context);

        Assert.DoesNotContain(id, live.Output);
        Assert.Contains($"Final [{id}] (archived", archived.Output);

        var restored = await tool.ExecuteAsync("{\"action\":\"restore\",\"chat\":\"Final\"}", context);
        Assert.Equal("Restored chat", restored.Title);
    }

    [Fact]
    public async Task A_listed_chat_survives_the_trip_to_another_device_as_data()
    {
        var id = AddThread("Shipped");
        _commands.SetArchived(_commands.Resolve(id), archived: true);
        var tool = new ManageChatsTool(() => _commands);

        var result = await tool.ExecuteAsync("{\"action\":\"list\",\"archivedOnly\":true}", new ToolContext());

        // What tool_invoke does to a result on its way back.
        var received = System.Text.Json.JsonSerializer.Deserialize<ToolResult>(
            System.Text.Json.JsonSerializer.Serialize(result),
            new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        var element = (System.Text.Json.JsonElement)received.Metadata[ManageChatsTool.ChatsMetadataKey];
        var chats = System.Text.Json.JsonSerializer.Deserialize<List<ChatThreadSummary>>(
            element.GetRawText(),
            new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

        var chat = Assert.Single(chats);
        Assert.Equal(id, chat.ThreadId);
        Assert.Equal("Shipped", chat.Name);
        Assert.Equal("Alpha", chat.ProjectName);
        Assert.True(chat.IsArchived);
        Assert.False(string.IsNullOrEmpty(chat.ArchivedAt));
    }

    [Fact]
    public async Task The_tool_needs_a_name_to_rename_and_a_chat_when_it_is_in_none()
    {
        AddThread("Chat");
        var tool = new ManageChatsTool(() => _commands);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            tool.ExecuteAsync("{\"action\":\"rename\",\"chat\":\"Chat\"}", new ToolContext()));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            tool.ExecuteAsync("{\"action\":\"archive\"}", new ToolContext()));
    }
}
