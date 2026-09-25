using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Automaton.AI.Interfaces;
using Automaton.AI.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Streaming;
using Xunit;

namespace Automaton.Core.Tests;

/// <summary>
/// A dropped connection to the model is retried every few seconds until the user presses Stop
/// (25 Sep 2026: "Unable to read data from the transport connection: An existing connection was
/// forcibly closed by the remote host" ended the turn - mid-reply, which was never retried, and
/// anything else gave up after ten tries).
/// </summary>
public sealed class ProviderRetryTests
{
    private static ToolContext Chat() => new()
    {
        SessionId = "chat",
        Messages = new List<Message>
        {
            new() { Id = "s", Role = "system", Content = "You are Automaton." },
            new() { Id = "u", Role = "user", Content = "Carry on." }
        }
    };

    private static ConversationTurnProcessor Processor(IAIProvider provider) =>
        new(provider, new NoTools(), new LlmConfig { Model = "flaky", MaxTokens = 4096 }, new AppConfig());

    private static IOException Dropped() =>
        new("Unable to read data from the transport connection: An existing connection was forcibly closed by the remote host.");

    [Fact]
    public async Task ItKeepsRetryingPastTheOldLimitOfTen()
    {
        var provider = new FlakyProvider(failures: 25, streamBeforeFailing: false);
        var retries = new List<int>();
        var hooks = new ConversationTurnProcessorHooks
        {
            ProviderRetryDelay = _ => TimeSpan.Zero,
            OnProviderRetrying = (attempt, _, _) => retries.Add(attempt)
        };
        var chat = Chat();

        await Processor(provider).ProcessAsync(chat, hooks);

        Assert.Equal(26, provider.Calls);
        Assert.Equal(Enumerable.Range(1, 25), retries);
        Assert.Equal("Back again.", chat.Messages.Last().Content);
    }

    [Fact]
    public async Task ADropMidReply_DiscardsThePartialReply_ThenResends()
    {
        var provider = new FlakyProvider(failures: 2, streamBeforeFailing: true);
        var rejections = 0;
        var hooks = new ConversationTurnProcessorHooks
        {
            ProviderRetryDelay = _ => TimeSpan.Zero,
            OnTextDelta = _ => { },
            OnAssistantResponseRejected = (_, _) => rejections++
        };
        var chat = Chat();

        await Processor(provider).ProcessAsync(chat, hooks);

        Assert.Equal(2, rejections);
        Assert.Equal(3, provider.Calls);
        Assert.Equal("Back again.", chat.Messages.Last().Content);
    }

    [Fact]
    public async Task PressingStopEndsTheRetrying()
    {
        var provider = new FlakyProvider(failures: int.MaxValue, streamBeforeFailing: false);
        using var stop = new CancellationTokenSource();
        var hooks = new ConversationTurnProcessorHooks
        {
            ProviderRetryDelay = _ => TimeSpan.FromMilliseconds(10),
            OnProviderRetrying = (attempt, _, _) =>
            {
                if (attempt == 5)
                {
                    stop.Cancel();
                }
            }
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Processor(provider).ProcessAsync(Chat(), hooks, stop.Token));
        Assert.InRange(provider.Calls, 5, 6);
    }

    [Fact]
    public void RetriesComeEveryFewSeconds()
    {
        Assert.Equal(TimeSpan.FromSeconds(2), TransientErrorPolicy.ComputeTurnRetryDelay(1));
        Assert.Equal(TimeSpan.FromSeconds(4), TransientErrorPolicy.ComputeTurnRetryDelay(2));
        Assert.Equal(TimeSpan.FromSeconds(5), TransientErrorPolicy.ComputeTurnRetryDelay(3));
        Assert.Equal(TimeSpan.FromSeconds(5), TransientErrorPolicy.ComputeTurnRetryDelay(500));
    }

    /// <summary>Drops the connection a set number of times, optionally after streaming a little text.</summary>
    private sealed class FlakyProvider : IAIProvider
    {
        private readonly int _failures;
        private readonly bool _streamBeforeFailing;

        public FlakyProvider(int failures, bool streamBeforeFailing)
        {
            _failures = failures;
            _streamBeforeFailing = streamBeforeFailing;
        }

        public string Id => "flaky";
        public int Calls { get; private set; }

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
            if (Calls <= _failures)
            {
                if (_streamBeforeFailing)
                {
                    textDeltaCallback?.Invoke("Half a sent");
                }

                throw Dropped();
            }

            textDeltaCallback?.Invoke("Back again.");
            return Task.FromResult(new AIResponse { Text = "Back again.", FinishReason = "stop" });
        }
    }

    private sealed class NoTools : IToolRegistry
    {
        public Task RegisterAsync(ITool tool) => Task.CompletedTask;
        public Task<bool> UnregisterAsync(string toolId) => Task.FromResult(false);
        public Task<ITool?> GetToolAsync(string toolId) => Task.FromResult<ITool?>(null);
        public Task<List<string>> GetToolIdsAsync() => Task.FromResult(new List<string>());
        public Task<List<ToolDefinition>> GetToolDefinitionsAsync(AgentModel model, AgentInfo? agent = null) => Task.FromResult(new List<ToolDefinition>());
    }
}
