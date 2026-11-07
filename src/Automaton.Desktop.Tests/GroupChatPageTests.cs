using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Services.GroupChat;
using Automaton.Core.Streaming;
using Automaton.UI.ViewModels;
using Automaton.UI.Views;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Automaton.Desktop.Tests;

/// <summary>
/// The Group chat page (MULTICHAT.md §7) rendered headlessly with every kind of line, a busy
/// member, a fold, an agent's setup card and a worker's permission card. A template binding error
/// only shows when it is drawn, and on navigation it closes the app.
/// </summary>
[Collection(AvaloniaHeadlessCollection.Name)]
public sealed class GroupChatPageTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "automaton-group-page-tests", Guid.NewGuid().ToString("N"));
    private readonly ConfigDatabase _database;

    public GroupChatPageTests()
    {
        _database = new ConfigDatabase(Path.Combine(_directory, "config.db"));
    }

    public void Dispose()
    {
        _database.Dispose();
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public Task ThePageRendersEveryKindOfLineAndItsPanels() => Run(() =>
    {
        var runner = new PageRunner();
        using var service = new GroupChatService(new ConfigDatabaseGroupChatStore(_database), () => runner, seedWorkChat: _ => Task.CompletedTask);
        var group = service.CreateGroup("pricing", _directory);
        var qwen = service.AddModelMember(group.Id, "Qwen", "fake", "qwen3", "high");
        service.AddModelMember(group.Id, "Deep", "fake", "deepseek", null);
        service.SetMode(service.AddModelMember(group.Id, "Quietly", "fake", "m3", null).Id, GroupMemberMode.Quiet);

        // A finished assignment with enough steps to fold, then one still running that asks permission.
        runner.Steps = 8;
        service.PostFromOperator(group.Id, "@Qwen compare the prices");
        WaitFor(() => !service.IsBusy(qwen.Id));
        runner.Steps = 1;
        runner.AskFirst = true;
        service.PostFromOperator(group.Id, "@Qwen now clean up");
        WaitFor(() => service.PendingInteractions(group.Id).Count == 1);

        var config = new AppConfig { Providers = { ["fake"] = new ProviderConfig { Type = "llamacpp", BaseUrl = "http://127.0.0.1:1/v1", DefaultModel = "qwen3" } }, DefaultProvider = "fake" };
        var viewModel = new GroupChatViewModel(service, null, () => config);
        viewModel.LoadAsync().GetAwaiter().GetResult();
        var window = new Window { Width = 1280, Height = 900, Content = new GroupChatView { DataContext = viewModel } };
        window.Show();
        Pump();

        Assert.Equal("#pricing", viewModel.Title);
        Assert.Contains(viewModel.Messages, row => row.IsFold && row.IsShown);
        Assert.Contains(viewModel.Messages, row => row.IsOutcome);
        Assert.Contains(viewModel.Messages, row => row.IsTool && row.HasDetail);
        Assert.Contains(viewModel.Messages, row => row.IsSystem);
        Assert.Contains(viewModel.Messages, row => row.IsAssignment);
        Assert.Single(viewModel.Interactions);
        Assert.True(viewModel.Members.Single(member => member.Name == "Qwen").IsBusy);

        var texts = Texts(window);
        Assert.Contains("#pricing", texts);
        Assert.Contains("Busy ■", ButtonTexts(window));
        Assert.Contains("Quiet", ButtonTexts(window));
        Assert.Contains(texts, text => text.Contains("more steps", StringComparison.Ordinal));
        Assert.Contains("Qwen needs permission", texts);

        // Unfold, open a tool's detail, open a member's menu and both add panels.
        viewModel.Messages.First(row => row.IsFold).ToggleFoldCommand.Execute(null);
        viewModel.Messages.First(row => row.HasDetail).ToggleDetailCommand.Execute(null);
        viewModel.MenuCommand.Execute(viewModel.Members[0]);
        viewModel.ShowAddModelCommand.Execute(null);
        Pump();
        Assert.Contains(viewModel.ModelChoices, choice => choice.ModelId == "qwen3");
        Assert.Contains("Change model…", ButtonTexts(window));

        // The chip and the @ autocomplete.
        viewModel.DraftText = "@De";
        Pump();
        Assert.True(viewModel.HasMentionSuggestions);
        Assert.True(viewModel.AcceptMention(null));
        Assert.Equal("@Deep ", viewModel.DraftText);
        viewModel.DraftText = "@Deep look at the cache hits";
        Pump();
        Assert.True(viewModel.AssignChipVisible);
        Assert.Equal("Assign to Deep", viewModel.AssignChipText);

        // An agent's one-time setup card.
        viewModel.ShowAddAgentCommand.Execute(null);
        viewModel.NewAgentName = "Claude";
        viewModel.ConfirmAddAgentCommand.Execute(null);
        Pump();
        Assert.True(viewModel.HasAgentSetup);
        Assert.Contains(window.GetVisualDescendants().OfType<TextBox>(), box => (box.Text ?? string.Empty).StartsWith("claude mcp add --transport http automaton-pricing http://127.0.0.1:8766/mcp", StringComparison.Ordinal));

        // Answering the card lets the worker finish.
        viewModel.Interactions[0].Options.First(option => option.Label == GroupChatService.AllowAnswer).Command.Execute(null);
        WaitFor(() => !service.IsBusy(qwen.Id));
        Pump();
        Assert.Empty(viewModel.Interactions);
        Assert.False(viewModel.Members.Single(member => member.Name == "Qwen").IsBusy);
        window.Close();
    });

    [Fact]
    public Task TheMenuItemOpensThePageInTheMainWindow() => Run(() =>
    {
        var viewModel = new MainWindowViewModel();
        var window = new MainWindow { Width = 1280, Height = 900, DataContext = viewModel };
        window.Show();
        Pump();

        var item = viewModel.MenuItems.Single(menu => menu.ViewType == "GroupChat");
        Assert.Equal("Group chat", item.Label);
        viewModel.SelectedMenuItem = item;
        Pump();

        // The design-time window has no services, so the page says it is unavailable rather than failing.
        Assert.NotNull(viewModel.GroupChatViewModel);
        var page = window.GetVisualDescendants().OfType<GroupChatView>().Single();
        Assert.True(page.IsEffectivelyVisible);
        Assert.Contains("Group chat is not available in this window.", Texts(window));
        window.Close();
    });

    private static List<string> Texts(Window window) =>
        window.GetVisualDescendants().OfType<TextBlock>().Where(block => block.IsEffectivelyVisible).Select(block => block.Text ?? string.Empty).ToList();

    private static List<string> ButtonTexts(Window window) =>
        window.GetVisualDescendants().OfType<Button>().Where(button => button.IsEffectivelyVisible).Select(button => button.Content as string ?? string.Empty).ToList();

    private static void WaitFor(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("The condition was not met in time.");
            }

            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(20);
        }
    }

    private static void Pump()
    {
        for (var i = 0; i < 8; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    private static async Task Run(Action test)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(NativeChatTestApp));
        await session.Dispatch(test, CancellationToken.None);
    }

    /// <summary>Answers chat turns by passing, and does assignment work in a number of tool steps.</summary>
    private sealed class PageRunner : IRemoteConversationService
    {
        public int Steps { get; set; } = 1;

        public bool AskFirst { get; set; }

        public Task<GroupTurnResult> RunGroupTurnAsync(GroupTurnRequest request, Action<string>? onTextDelta = null,
            Action<RemoteConversationStreamEvent>? onStreamEvent = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(request.Turn.MayPass ? GroupTurnResult.Pass() : GroupTurnResult.Reply("**Sure** - here is my view."));

        public async Task<RemoteConversationTranscript> SendMessageWithStreamingAsync(string stateId, string displayName, string fallbackWorkingDirectory,
            string userMessage, Action<string>? onTextDelta = null, Action<RemoteConversationStreamEvent>? onStreamEvent = null,
            Func<PermissionRequest, Task>? askPermission = null, Func<QuestionRequest, Task<QuestionResponse>>? askQuestion = null,
            string? calendarTaskId = null, RawStreamRecorder? rawStreamRecorder = null, IReadOnlyList<ChatAttachment>? attachments = null,
            CancellationToken cancellationToken = default)
        {
            if (AskFirst && askPermission != null)
            {
                await askPermission(new PermissionRequest { Permission = "bash", Patterns = { "git clean -fd" } });
            }

            for (var step = 0; step < Steps; step++)
            {
                onTextDelta?.Invoke($"Step {step}: checking `prices-{step}.md`.");
                onStreamEvent?.Invoke(new RemoteConversationStreamEvent { Kind = "tool_call_started", ToolName = "read", ToolArguments = new Dictionary<string, object> { ["file_path"] = $"prices-{step}.md" } });
                onStreamEvent?.Invoke(new RemoteConversationStreamEvent { Kind = "tool_call_completed", ToolName = "read", ToolResult = new ToolResult { Output = "| plan | price |\n| a | 1 |" } });
            }

            const string final = "Done: **Flash** is about 3x cheaper. Table in `prices.md`.";
            onTextDelta?.Invoke(final);
            return new RemoteConversationTranscript
            {
                StateId = stateId,
                Messages = new List<RemoteConversationTranscriptMessage> { new() { Id = "a", Role = "assistant", Content = final } }
            };
        }

        public Task<RemoteConversationTranscript> SendMessageAsync(string stateId, string displayName, string fallbackWorkingDirectory, string userMessage,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public void ClearConversation(string stateId)
        {
        }
    }
}
