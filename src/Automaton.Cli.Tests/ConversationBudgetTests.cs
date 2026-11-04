using Automaton.AI.Interfaces;
using Automaton.Cli.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Streaming;
using Xunit;

namespace Automaton.Cli.Tests;

[Collection("SearchHistoryUi")]
public sealed class ConversationBudgetTests
{
    [Fact]
    public async Task Nested_conversation_calls_inherit_the_foreground_budget_and_cannot_hide_exhaustion()
    {
        await using var budget = new CliExecutionBudget(new(1, 8, 1000), default); using var scope = ExecutionBudgetScope.Enter(budget);
        var runner = new Runner(2, swallow: true); var service = new CliBudgetedConversationService(runner, default);
        await Assert.ThrowsAsync<CliExecutionBudgetExceededException>(() => service.SendMessageAsync("nested", "Nested", "folder", "message"));
        Assert.Same(budget, runner.Seen); Assert.Equal(1, runner.Calls); Assert.Equal(1, budget.Usage.Requests);
    }
    [Fact]
    public async Task Incoming_turns_own_and_close_their_budget_and_restore_the_callers_scope()
    {
        var runner = new Runner(2); var service = new CliBudgetedConversationService(runner, default);
        await service.SendMessageAsync("incoming", "Incoming", "folder", "message");
        Assert.NotNull(runner.Seen); Assert.Equal(2, runner.Seen.Usage.Requests); Assert.True(runner.Seen.Token.IsCancellationRequested); Assert.Null(ExecutionBudgetScope.Current);
    }
    [Fact]
    public async Task Explicit_scheduled_jobs_get_their_own_lifetime_and_budget()
    {
        await using var foreground = new CliExecutionBudget(new(1, 8, 1000), default); using var scope = ExecutionBudgetScope.Enter(foreground);
        var runner = new Runner(2); var service = new CliBudgetedConversationService(runner, default);
        await service.SendMessageWithStreamingAsync("scheduled", "Scheduled", "folder", "message", calendarTaskId: "calendar-job");
        Assert.NotSame(foreground, runner.Seen); Assert.Equal(0, foreground.Usage.Requests); Assert.Equal(2, runner.Seen!.Usage.Requests); Assert.False(foreground.Token.IsCancellationRequested);
    }
    [Fact]
    public async Task Compaction_uses_the_same_model_allowance_and_commits_a_cached_summary_only_once()
    {
        await using var budget = new CliExecutionBudget(new(1, 8, 100000), default); using var scope = ExecutionBudgetScope.Enter(budget);
        var context = new ToolContext { CancellationToken = budget.Token, Messages = Enumerable.Range(0, 12).Select(i => new Message { Role = i % 2 == 0 ? "user" : "assistant", Content = new string('x', 200) }).ToList() };
        var provider = CliBudgetedProvider.Wrap(new Provider());
        var result = await CliContextCompactor.CompactAsync(context, new() { RecentMessagesToKeep = 2 }, false, true,
            async (_, _, _, _, token) => (await provider.GenerateResponseAsync([], [], "fixture", cancellationToken: token)).Text, budget.Token);
        Assert.True(result.Applied); Assert.Equal(1, budget.Usage.Requests);
        await Assert.ThrowsAsync<CliExecutionBudgetExceededException>(() => provider.GenerateResponseAsync([], [], "fixture"));
    }
    private sealed class Provider : IAIProvider
    {
        public string Id => "budget-fixture";
        public Task<AIResponse> GenerateResponseAsync(List<Message> messages, Dictionary<string, JsonSchema> tools, string model, double? temperature = null, int? maxTokens = null, CancellationToken cancellationToken = default, Action<string>? textDeltaCallback = null, RawStreamRecorder? rawStreamRecorder = null)
        { cancellationToken.ThrowIfCancellationRequested(); return Task.FromResult(new AIResponse { Text = "Preserved context summary" }); }
    }
    private sealed class Runner(int count, bool swallow = false) : IRemoteConversationInteractions
    {
        internal CliExecutionBudget? Seen; internal int Calls;
        public async Task<RemoteConversationTranscript> SendMessageAsync(string stateId, string displayName, string fallbackWorkingDirectory, string userMessage, CancellationToken cancellationToken = default)
        {
            Seen = ExecutionBudgetScope.Current as CliExecutionBudget;
            var provider = CliBudgetedProvider.Wrap(new Provider());
            try { for (var i = 0; i < count; i++) { await provider.GenerateResponseAsync([], [], "fixture", cancellationToken: cancellationToken); Calls++; } }
            catch (OperationCanceledException) when (swallow) { }
            return new() { StateId = stateId };
        }
        public Task<RemoteConversationTranscript> SendMessageWithStreamingAsync(string stateId, string displayName, string fallbackWorkingDirectory, string userMessage, Action<string>? onTextDelta = null, Action<RemoteConversationStreamEvent>? onStreamEvent = null, Func<PermissionRequest, Task>? askPermission = null, Func<QuestionRequest, Task<QuestionResponse>>? askQuestion = null, string? calendarTaskId = null, RawStreamRecorder? rawStreamRecorder = null, IReadOnlyList<ChatAttachment>? attachments = null, CancellationToken cancellationToken = default) => SendMessageAsync(stateId, displayName, fallbackWorkingDirectory, userMessage, cancellationToken);
        public Task<RemoteConversationTranscript> SendMessageWithCancellableInteractionsAsync(string stateId, string displayName, string fallbackWorkingDirectory, string userMessage, RemoteConversationInteractions interactions, Action<string>? onTextDelta = null, Action<RemoteConversationStreamEvent>? onStreamEvent = null, string? calendarTaskId = null, RawStreamRecorder? rawStreamRecorder = null, IReadOnlyList<ChatAttachment>? attachments = null, CancellationToken cancellationToken = default) => SendMessageAsync(stateId, displayName, fallbackWorkingDirectory, userMessage, cancellationToken);
        public void ClearConversation(string stateId) { }
    }
}
