using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Automaton.Core.Interfaces;
using Automaton.Core.Services;
using Automaton.Core.Services.TaskLists;
using Automaton.Tools.Tools;
using Xunit;

namespace Automaton.Core.Tests;

/// <summary>
/// The chat's working task list: the model writes the whole list each time, the chat shows it,
/// every request carries it, and only the model clears it.
/// </summary>
public sealed class TaskListTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("automaton-tasklist-").FullName;
    private readonly ConfigDatabase _database;
    private readonly ChatTaskListStore _store;

    public TaskListTests()
    {
        _database = new ConfigDatabase(Path.Combine(_directory, "config.db"));
        _store = new ChatTaskListStore(_database);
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
            // SQLite may hold the file a moment longer; a temp folder left behind is harmless.
        }
    }

    private TaskListTool Tool() => new(() => _store);

    private static ToolContext Chat(string sessionId = "chat-1") => new() { SessionId = sessionId, Messages = new List<Message>() };

    private static string Args(object value) => JsonSerializer.Serialize(value);

    [Fact]
    public async Task TheToolSavesTheWholeList_AndReturnsItForTheChatView()
    {
        var result = await Tool().ExecuteAsync(Args(new
        {
            items = new[]
            {
                new { text = "Find the stock objects", status = "completed" },
                new { text = "Compare against Shopify", status = "in_progress" },
                new { text = "Answer the question", status = "pending" }
            }
        }), Chat());

        var saved = _store.Get("chat-1");
        Assert.Equal(new[] { "completed", "in_progress", "pending" }, saved.Select(item => item.Status));
        Assert.Contains("1 done, 1 in progress, 1 to do", result.Output);

        var forView = JsonSerializer.Deserialize<List<TaskListItem>>((string)result.Metadata[TaskListToolInfo.ItemsMetadataKey]);
        Assert.Equal(3, forView!.Count);
    }

    [Fact]
    public async Task ANewListReplacesTheOld()
    {
        await Tool().ExecuteAsync(Args(new { items = new[] { new { text = "One", status = "pending" }, new { text = "Two", status = "pending" } } }), Chat());
        await Tool().ExecuteAsync(Args(new { items = new[] { new { text = "Only", status = "in_progress" } } }), Chat());

        Assert.Equal(new[] { "Only" }, _store.Get("chat-1").Select(item => item.Text));
    }

    [Fact]
    public async Task OnlyTheModelClearsIt()
    {
        await Tool().ExecuteAsync(Args(new { items = new[] { new { text = "Done", status = "completed" } } }), Chat());
        Assert.Single(_store.Get("chat-1"));

        var result = await Tool().ExecuteAsync(Args(new { clear = true }), Chat());

        Assert.Empty(_store.Get("chat-1"));
        Assert.Equal("[]", (string)result.Metadata[TaskListToolInfo.ItemsMetadataKey]);
    }

    [Fact]
    public async Task AFinishedList_StaysUp_ButTheModelIsToldItCanClearIt()
    {
        var result = await Tool().ExecuteAsync(Args(new { items = new[] { new { text = "Done", status = "completed" } } }), Chat());

        Assert.Single(_store.Get("chat-1"));
        Assert.Contains("clear=true", result.Output);
    }

    [Fact]
    public async Task EachChatHasItsOwnList()
    {
        await Tool().ExecuteAsync(Args(new { items = new[] { new { text = "A", status = "pending" } } }), Chat("chat-a"));
        await Tool().ExecuteAsync(Args(new { items = new[] { new { text = "B", status = "pending" } } }), Chat("chat-b"));

        Assert.Equal("A", _store.Get("chat-a").Single().Text);
        Assert.Equal("B", _store.Get("chat-b").Single().Text);
    }

    [Theory]
    [InlineData("done", "completed")]
    [InlineData("In Progress", "in_progress")]
    [InlineData("doing", "in_progress")]
    [InlineData("whatever", "pending")]
    [InlineData(null, "pending")]
    public void StatusesTheModelMightUse_AreUnderstood(string? said, string stored)
    {
        Assert.Equal(stored, TaskListItem.NormalizeStatus(said));
    }

    [Fact]
    public void BlankLinesAreDropped_AndTheListIsCapped()
    {
        var items = Enumerable.Range(1, ChatTaskListStore.MaxItems + 5)
            .Select(index => new TaskListItem { Text = $"Step {index}" })
            .Prepend(new TaskListItem { Text = "  " })
            .ToList();

        var cleaned = ChatTaskListStore.Clean(items);

        Assert.Equal(ChatTaskListStore.MaxItems, cleaned.Count);
        Assert.Equal("Step 1", cleaned[0].Text);
    }

    [Fact]
    public void EveryRequest_CarriesTheList_SoItSurvivesCompaction()
    {
        _store.Set("chat-1", new[]
        {
            new TaskListItem { Text = "Read the code", Status = "completed" },
            new TaskListItem { Text = "Fix the bug", Status = "in_progress" }
        });
        var provider = new TaskListContextProvider(() => _store);

        var text = provider.BuildTransientContext(Chat(), new[] { "read", TaskListToolInfo.ToolId });

        Assert.Contains("1. [x] Read the code", text);
        Assert.Contains("2. [>] Fix the bug", text);
    }

    [Fact]
    public void NoListOrNoTool_MeansNothingIsAdded()
    {
        var provider = new TaskListContextProvider(() => _store);
        Assert.Null(provider.BuildTransientContext(Chat(), new[] { TaskListToolInfo.ToolId }));

        _store.Set("chat-1", new[] { new TaskListItem { Text = "Step" } });
        Assert.Null(provider.BuildTransientContext(Chat(), new[] { "read", "write" }));
    }
}
