using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Automaton.AI.Interfaces;
using Automaton.AI.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Streaming;
using Xunit;

namespace Automaton.Cli.Tests;

/// <summary>
/// A long computer-use job stops being a conversation and becomes a task: two or three
/// round trips per click, hundreds of clicks. The round-trip budget was a runaway guard
/// but behaved as a task-length limit — a real session ran exactly 80 assistant turns
/// and then went quiet mid-task with a note asking the human to type "continue", which
/// is indistinguishable from the model giving up. These pin the persistence.
/// </summary>
public sealed class ConversationTurnPersistenceTests
{
    [Fact]
    public async Task ATurnStillWorkingCarriesOnPastTheRoundTripLimit()
    {
        var provider = new AlwaysCallsATool();
        var processor = Build(provider);
        var incomplete = new List<string>();

        await processor.ProcessAsync(
            new ToolContext(),
            new ConversationTurnProcessorHooks
            {
                MaxToolRoundTripsPerUserMessage = 4,
                MaxRoundTripBudgetRefills = 2,
                EnforceToolUseGrounding = false,
                OnTurnIncomplete = incomplete.Add
            });

        // One budget, then two refills: 12 model calls rather than 4.
        Assert.Equal(12, provider.Calls);
        Assert.Equal(3, incomplete.Count);
        Assert.Contains("carrying on automatically (1/2)", incomplete[0]);
        Assert.Contains("carrying on automatically (2/2)", incomplete[1]);
        Assert.Contains("Stopped after 12 tool round trips", incomplete[2]);
    }

    [Fact]
    public async Task RefillsCanBeTurnedOffForCallersThatWantAHardCeiling()
    {
        var provider = new AlwaysCallsATool();
        var processor = Build(provider);
        var incomplete = new List<string>();

        await processor.ProcessAsync(
            new ToolContext(),
            new ConversationTurnProcessorHooks
            {
                MaxToolRoundTripsPerUserMessage = 3,
                MaxRoundTripBudgetRefills = 0,
                EnforceToolUseGrounding = false,
                OnTurnIncomplete = incomplete.Add
            });

        Assert.Equal(3, provider.Calls);
        Assert.Contains("Stopped after 3 tool round trips", Assert.Single(incomplete));
    }

    [Fact]
    public async Task AModelThatFinishesIsNotDraggedOnByTheRefills()
    {
        // The refill only applies to a turn that is still calling tools. A model that
        // answers and stops has finished, and must be left alone however much budget
        // is unspent — otherwise handing control back becomes impossible.
        var provider = new AnswersOnTheThirdCall();
        var processor = Build(provider);
        var incomplete = new List<string>();

        await processor.ProcessAsync(
            new ToolContext(),
            new ConversationTurnProcessorHooks
            {
                MaxToolRoundTripsPerUserMessage = 4,
                MaxRoundTripBudgetRefills = 5,
                EnforceToolUseGrounding = false,
                OnTurnIncomplete = incomplete.Add
            });

        Assert.Equal(3, provider.Calls);
        Assert.Empty(incomplete);
    }

    [Fact]
    public async Task AProviderThatReturnsNothingIsRetriedBeforeTheTurnIsAbandoned()
    {
        var provider = new ReturnsNothing();
        var processor = Build(provider);
        var incomplete = new List<string>();

        await processor.ProcessAsync(
            new ToolContext(),
            new ConversationTurnProcessorHooks
            {
                MaxToolRoundTripsPerUserMessage = 40,
                NullResponseRetryDelay = TimeSpan.Zero,
                EnforceToolUseGrounding = false,
                OnTurnIncomplete = incomplete.Add
            });

        // Three retries and then the original attempt's giving up: four calls, not one.
        Assert.Equal(4, provider.Calls);
        Assert.Equal(4, incomplete.Count);
        Assert.Contains("retrying in", incomplete[0]);
        Assert.Contains("(1/3)", incomplete[0]);
        Assert.Contains("no response 4 times in a row", incomplete[3]);
    }

    [Fact]
    public async Task TheModelsOwnOutputCapIsWhatGetsSent()
    {
        // Per-model rather than global: the ceilings differ wildly between models, so one
        // app-wide number is either wasteful on the roomy ones or a hard error on the rest.
        var provider = new AlwaysCallsATool();
        var processor = Build(provider);

        await processor.ProcessAsync(
            new ToolContext(),
            new ConversationTurnProcessorHooks
            {
                MaxToolRoundTripsPerUserMessage = 1,
                MaxRoundTripBudgetRefills = 0,
                MaxOutputTokens = 1234,
                EnforceToolUseGrounding = false
            });

        Assert.Equal(1234, provider.LastMaxTokens);
    }

    [Fact]
    public async Task WithoutOneTheGlobalLimitStillApplies()
    {
        var provider = new AlwaysCallsATool();
        var processor = Build(provider);

        await processor.ProcessAsync(
            new ToolContext(),
            new ConversationTurnProcessorHooks
            {
                MaxToolRoundTripsPerUserMessage = 1,
                MaxRoundTripBudgetRefills = 0,
                EnforceToolUseGrounding = false
            });

        Assert.Equal(4096, provider.LastMaxTokens);
    }

    [Fact]
    public async Task AModelLoopingInsideItsThinkingHasThinkingTakenAway()
    {
        // The reasoning channel is where these spirals live - "Let me go. Let me check the
        // file and update. Brief." several hundred times - so when the nudges run out, the
        // channel goes rather than the turn.
        var provider = new AlwaysLoopsMidStream();
        var processor = Build(provider);
        var incomplete = new List<string>();
        var hooks = new ConversationTurnProcessorHooks
        {
            MaxToolRoundTripsPerUserMessage = 10,
            MaxRoundTripBudgetRefills = 0,
            EnforceToolUseGrounding = false,
            OnTurnIncomplete = incomplete.Add
        };

        // Answers once thinking is off, which is the whole point of taking it away.
        provider.StopLoopingWhen = () => hooks.SuppressThinking;

        await processor.ProcessAsync(new ToolContext(), hooks);

        Assert.True(hooks.SuppressThinking);
        Assert.Contains(incomplete, note => note.Contains("thinking switched off"));
    }

    [Fact]
    public async Task AModelStillLoopingWithThinkingOffEndsTheTurn()
    {
        // Nothing left to take away, so it stops rather than spiralling for ever.
        var provider = new AlwaysLoopsMidStream();
        var processor = Build(provider);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => processor.ProcessAsync(
            new ToolContext(),
            new ConversationTurnProcessorHooks
            {
                MaxToolRoundTripsPerUserMessage = 10,
                MaxRoundTripBudgetRefills = 0,
                EnforceToolUseGrounding = false
            }));

        Assert.Contains("including with thinking off", error.Message);
    }

    private static ConversationTurnProcessor Build(IAIProvider provider) =>
        new(provider, new NoTools(), new LlmConfig { Model = "test", MaxTokens = 4096 }, new AppConfig());

    /// <summary>
    /// Never stops on its own, and never repeats itself: the arguments change every
    /// call so the identical-tool-call detector does not abort the turn instead, which
    /// would make this test pass for the wrong reason.
    /// </summary>
    private class AlwaysCallsATool : IAIProvider
    {
        public int Calls;

        public int? LastMaxTokens;

        public string Id => "fake";

        public virtual Task<AIResponse> GenerateResponseAsync(
            List<Message> messages,
            Dictionary<string, JsonSchema> tools,
            string model,
            double? temperature = null,
            int? maxTokens = null,
            CancellationToken cancellationToken = default,
            Action<string>? textDeltaCallback = null,
            RawStreamRecorder? rawStreamRecorder = null)
        {
            Calls++;
            LastMaxTokens = maxTokens;
            return Task.FromResult(new AIResponse
            {
                Text = string.Empty,
                FinishReason = "tool_calls",
                ToolCalls = new List<ToolCallRequest>
                {
                    new() { Id = $"call{Calls}", Tool = "noop", Arguments = $"{{\"step\":{Calls}}}" }
                }
            });
        }
    }

    private sealed class AnswersOnTheThirdCall : AlwaysCallsATool
    {
        public override Task<AIResponse> GenerateResponseAsync(
            List<Message> messages,
            Dictionary<string, JsonSchema> tools,
            string model,
            double? temperature = null,
            int? maxTokens = null,
            CancellationToken cancellationToken = default,
            Action<string>? textDeltaCallback = null,
            RawStreamRecorder? rawStreamRecorder = null)
        {
            if (Calls < 2)
            {
                return base.GenerateResponseAsync(messages, tools, model, temperature, maxTokens, cancellationToken, textDeltaCallback, rawStreamRecorder);
            }

            Calls++;
            return Task.FromResult(new AIResponse { Text = "All done.", FinishReason = "stop" });
        }
    }

    /// <summary>Aborts mid-stream as a loop every time, until told it may stop.</summary>
    private sealed class AlwaysLoopsMidStream : IAIProvider
    {
        public Func<bool>? StopLoopingWhen;

        public string Id => "fake";

        public Task<AIResponse> GenerateResponseAsync(
            List<Message> messages,
            Dictionary<string, JsonSchema> tools,
            string model,
            double? temperature = null,
            int? maxTokens = null,
            CancellationToken cancellationToken = default,
            Action<string>? textDeltaCallback = null,
            RawStreamRecorder? rawStreamRecorder = null)
        {
            if (StopLoopingWhen?.Invoke() == true)
            {
                return Task.FromResult(new AIResponse { Text = "Done.", FinishReason = "stop" });
            }

            return Task.FromResult(new AIResponse
            {
                Text = "Let me go. Let me check the file and update. Brief.",
                FinishReason = "length",
                LoopAborted = true,
                LoopAbortDiagnosis = "98% of 12-word phrases recur, one repeated 132 times"
            });
        }
    }

    private sealed class ReturnsNothing : IAIProvider
    {
        public int Calls;

        public string Id => "fake";

        public Task<AIResponse> GenerateResponseAsync(
            List<Message> messages,
            Dictionary<string, JsonSchema> tools,
            string model,
            double? temperature = null,
            int? maxTokens = null,
            CancellationToken cancellationToken = default,
            Action<string>? textDeltaCallback = null,
            RawStreamRecorder? rawStreamRecorder = null)
        {
            Calls++;
            return Task.FromResult<AIResponse>(null!);
        }
    }

    private sealed class NoTools : IToolRegistry
    {
        public Task RegisterAsync(ITool tool) => Task.CompletedTask;

        public Task<bool> UnregisterAsync(string toolId) => Task.FromResult(false);

        public Task<ITool?> GetToolAsync(string toolId) => Task.FromResult<ITool?>(new Noop());

        public Task<List<string>> GetToolIdsAsync() => Task.FromResult(new List<string> { "noop" });

        public Task<List<ToolDefinition>> GetToolDefinitionsAsync(AgentModel model, AgentInfo? agent = null) =>
            Task.FromResult(new List<ToolDefinition>());
    }

    private sealed class Noop : ITool
    {
        public string Id => "noop";

        public string Description => "does nothing";

        public JsonSchema Parameters => new();

        public Task<ToolResult> ExecuteAsync(string args, ToolContext context) =>
            Task.FromResult(new ToolResult { Output = "ok" });
    }
}
