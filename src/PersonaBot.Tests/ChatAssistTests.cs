using Automaton.AI.Interfaces;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Services.TaskLists;
using Automaton.Core.Streaming;
using PersonaBot;
using Xunit;

/// <summary>Automaton's chat helpers in PersonaBot: the bot's task list and the suggested next reply (PersonaBotView.Assist.cs).</summary>
public sealed class ChatAssistTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "personabot-assist-" + Guid.NewGuid().ToString("N"));
    private readonly ConfigDatabase _database;
    private readonly ChatTaskListStore _store;

    public ChatAssistTests()
    {
        Directory.CreateDirectory(_folder);
        _database = new ConfigDatabase(Path.Combine(_folder, "config.db"));
        _store = new ChatTaskListStore(_database);
    }

    public void Dispose()
    {
        _database.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_folder, true); } catch (IOException) { }
    }

    [Fact]
    public async Task TheBotsTaskListIsSavedForItsChatAndSentWithTheNextRequest()
    {
        await using var runtime = new QemuRuntime(Path.GetTempPath());
        var tools = new GuestTools(new GuestComputer(runtime), runtime.Shell, taskLists: _store);
        using var session = tools.Session;
        Assert.Contains(TaskListToolInfo.ToolId, tools.Ids);
        var requests = new List<List<Message>>();
        var provider = new CallbackProvider((messages, call) =>
        {
            requests.Add(messages);
            return Task.FromResult(call == 1
                ? new AIResponse { Text = "I'm planning the checkout test.", ToolCalls = [new ToolCallRequest { Id = "t1", Tool = "task_list",
                    Arguments = """{"items":[{"text":"Add an item to the basket","status":"in_progress"},{"text":"Check the total","status":"pending"}]}""" }] }
                : new AIResponse { Text = "The basket works." });
        });
        using var chat = new TestingChat(new Settings { Model = "fixture" }, tools, provider) { ChatId = "chat-a" };
        await chat.RunAsync("Test the checkout", (_, _) => { }, CancellationToken.None);

        var saved = _store.Get("chat-a");
        Assert.Equal(["Add an item to the basket", "Check the total"], saved.Select(i => i.Text));
        Assert.Equal(TaskListItem.InProgress, saved[0].Status);
        Assert.Empty(_store.Get("chat-b"));
        // Not on the first request (no list yet); on the second, on the last user message, never the system prompt.
        Assert.DoesNotContain(requests[0], m => m.Content.Contains("[Your task list"));
        var lastUser = requests[1].Last(m => m.Role == "user");
        Assert.Contains("[Your task list", lastUser.Content);
        Assert.Contains("1. [>] Add an item to the basket", lastUser.Content);
        Assert.DoesNotContain("[Your task list", requests[1][0].Content);
    }

    [Fact]
    public async Task WithoutAStoreBotsHaveNoTaskListTool()
    {
        await using var runtime = new QemuRuntime(Path.GetTempPath());
        var tools = new GuestTools(new GuestComputer(runtime), runtime.Shell);
        using var session = tools.Session;
        Assert.DoesNotContain(TaskListToolInfo.ToolId, tools.Ids);
        Assert.Null(tools.TaskLists);
    }

    [Fact]
    public async Task ASuggestedReplyIsAskedForAfterTheBotsReply()
    {
        await using var runtime = new QemuRuntime(Path.GetTempPath());
        var tools = new GuestTools(new GuestComputer(runtime), runtime.Shell, taskLists: _store);
        using var session = tools.Session;
        List<Message>? asked = null;
        int? budget = null;
        var provider = new CallbackProvider((messages, call) =>
        {
            if (call == 1) return Task.FromResult(new AIResponse { Text = "The basket total is wrong: £12 shows as £21." });
            asked = messages;
            return Task.FromResult(new AIResponse { Text = "\"Take a snapshot of the total.\"" });
        }, max => budget = max);
        using var chat = new TestingChat(new Settings { Model = "fixture" }, tools, provider) { ChatId = "chat-a" };
        await chat.RunAsync("Test the checkout", (_, _) => { }, CancellationToken.None);

        Assert.Equal("Take a snapshot of the total.", await chat.SuggestReplyAsync(CancellationToken.None));
        Assert.NotNull(asked);
        Assert.Equal(ReplySuggestions.Instruction, asked![^1].Content);
        Assert.Equal("assistant", asked[^2].Role);
        Assert.True(budget <= ReplySuggestions.MaxOutputTokensWithThinking);
        Assert.Equal(2, provider.Calls);
    }

    [Fact]
    public async Task NoSuggestionWhenTurnedOffOrTheModelHasNone()
    {
        await using var runtime = new QemuRuntime(Path.GetTempPath());
        var tools = new GuestTools(new GuestComputer(runtime), runtime.Shell);
        using var session = tools.Session;
        var provider = new CallbackProvider((_, call) => Task.FromResult(new AIResponse { Text = call == 1 ? "Done." : "NONE" }));
        var settings = new Settings { Model = "fixture", SuggestReplies = false };
        using var chat = new TestingChat(settings, tools, provider);
        Assert.Null(await chat.SuggestReplyAsync(CancellationToken.None)); // nothing said yet
        await chat.RunAsync("Hello", (_, _) => { }, CancellationToken.None);
        Assert.Null(await chat.SuggestReplyAsync(CancellationToken.None)); // turned off
        Assert.Equal(1, provider.Calls);
        settings.SuggestReplies = true;
        Assert.Null(await chat.SuggestReplyAsync(CancellationToken.None)); // the model said NONE
        Assert.Equal(2, provider.Calls);
    }

    [Fact]
    public async Task ManagerCheckInUsesTheBotsHistoryAndReturnsItsReplyWithoutTools()
    {
        await using var runtime = new QemuRuntime(Path.GetTempPath());
        using var tools = new GuestTools(new GuestComputer(runtime), runtime.Shell, taskLists: _store);
        List<Message>? request = null;
        var provider = new CallbackProvider((messages, call) =>
        {
            request = messages;
            return Task.FromResult(call == 1
                ? new AIResponse { Text = "Let me check.<tool_call><function=goal_status></function></tool_call>" }
                : new AIResponse { Text = "The terrain renders. Inventory still needs testing." });
        });
        var coder = DefaultPersonas.All.Single(p => p.Id == "coder");
        using var chat = new TestingChat(new Settings { Model = "fixture" }, tools, provider, persona: coder);
        chat.Restore(new SessionState { History = [new Message { Role = "user", Content = "Build the voxel demo." }] });

        var emitted = new List<(string Role, string Text)>();
        await chat.AskStatusAsync("How is the voxel demo going?", (role, text) => emitted.Add((role, text)), CancellationToken.None);

        Assert.Equal(0, provider.LastToolCount);
        Assert.Equal(2, provider.Calls);
        Assert.NotNull(request);
        Assert.Contains(coder.Name, request![0].Content);
        Assert.Contains(request, message => message.Content == "Build the voxel demo.");
        Assert.Equal("How is the voxel demo going?", request[^1].Content);
        var reply = Assert.Single(emitted);
        Assert.Equal("PersonaBot", reply.Role);
        Assert.Equal("The terrain renders. Inventory still needs testing.", reply.Text);
        var saved = new SessionState();
        chat.Capture(saved);
        Assert.Equal(reply.Text, saved.History[^1].Content);
        Assert.DoesNotContain(saved.History, message => message.Content.Contains("<tool_call>"));
        Assert.NotEmpty(saved.PendingInstructions);
    }

    private sealed class CallbackProvider(Func<List<Message>, int, Task<AIResponse>> callback, Action<int?>? maxTokens = null) : IAIProvider
    {
        public string Id => "assist-fixture";
        public int Calls { get; private set; }
        public int LastToolCount { get; private set; }
        public Task<AIResponse> GenerateResponseAsync(List<Message> messages, Dictionary<string, JsonSchema> tools, string model,
            double? temperature = null, int? maxTokens = null, CancellationToken cancellationToken = default,
            Action<string>? textDeltaCallback = null, RawStreamRecorder? rawStreamRecorder = null)
        {
            LastToolCount = tools.Count;
            if (Calls > 0) maxTokensSeen?.Invoke(maxTokens);
            return callback(messages, ++Calls);
        }

        private readonly Action<int?>? maxTokensSeen = maxTokens;
    }
}
