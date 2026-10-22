using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Automaton.AI.Interfaces;
using Automaton.AI.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Services.Workers;
using Automaton.Core.Streaming;
using Automaton.Tools.Tools;
using Xunit;

namespace Automaton.Core.Tests;

/// <summary>
/// Background workers are offered only to a saved chat on a cloud model, never to a worker, and a
/// worker's report is its last words without its thinking. Running a worker writes chats to the
/// conversation database, so the full run is left to a live check rather than done here.
/// </summary>
public sealed class BackgroundWorkerTests
{
    private static ToolContext Chat(bool cloud, string? stateId = "projects\\p1\\chat-1.json") => new()
    {
        SessionId = "session-1",
        ConversationStateId = stateId,
        IsCloudModel = cloud,
        Messages = new List<Message>()
    };

    [Fact]
    public void OnlyACloudChat_IsOfferedWorkers()
    {
        Assert.True(BackgroundWorkerInfo.IsOffered(Chat(cloud: true)));
        Assert.False(BackgroundWorkerInfo.IsOffered(Chat(cloud: false)));
    }

    [Fact]
    public void AWorker_CannotStartWorkers()
    {
        Assert.True(BackgroundWorkerInfo.IsWorkerChat("workers/ab12cd34"));
        Assert.True(BackgroundWorkerInfo.IsWorkerChat("workers\\ab12cd34"));
        Assert.False(BackgroundWorkerInfo.IsOffered(Chat(cloud: true, stateId: "workers/ab12cd34")));
    }

    [Theory]
    [InlineData("projects\\p1\\f0221b58-beec.json")]
    [InlineData("projects/p1/f0221b58-beec.json")]
    [InlineData("f0221b58-beec")]
    [InlineData("F0221B58-BEEC")]
    public void AChat_IsTheSameChat_HoweverItsIdIsWritten(string written)
    {
        // A turn names the chat by saved path; the chat view by its bare thread id (22 Oct 2026).
        Assert.Equal("f0221b58-beec", BackgroundWorkerInfo.ChatKey(written));
    }

    [Fact]
    public void ATurnNotRunForASavedChat_IsNotOfferedWorkers()
    {
        Assert.False(BackgroundWorkerInfo.IsOffered(Chat(cloud: true, stateId: null)));
    }

    [Theory]
    [InlineData(true, null, true)]
    [InlineData(false, null, false)]
    [InlineData(true, "workers/ab12cd34", false)]
    public async Task TheToolIsOnlySentToChatsThatMayUseIt(bool cloud, string? stateId, bool offered)
    {
        var registry = new ToolRegistry();
        await registry.RegisterAsync(new BackgroundWorkerTool(new BackgroundWorkerService(() => null)));
        var processor = new ConversationTurnProcessor(new NoProvider(), registry, new LlmConfig { Model = "m", MaxTokens = 1024 }, new AppConfig());

        var schemas = await processor.BuildRequestToolSchemasAsync(Chat(cloud, stateId ?? "projects\\p1\\chat-1.json"), null);

        Assert.Equal(offered, schemas.ContainsKey(BackgroundWorkerInfo.ToolId));
    }

    [Fact]
    public async Task StartingFromALocalModelChat_IsRefused()
    {
        var service = new BackgroundWorkerService(() => throw new InvalidOperationException("must not be reached"));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.StartAsync(Chat(cloud: false), "Fix tests", "Fix the tests."));

        Assert.Contains("cloud model", error.Message);
    }

    [Fact]
    public async Task ABriefIsRequired()
    {
        var service = new BackgroundWorkerService(() => null);

        await Assert.ThrowsAsync<ArgumentException>(() => service.StartAsync(Chat(cloud: true), "Fix tests", "  "));
    }

    [Fact]
    public void TheReport_IsTheLastThingTheWorkerSaid_WithoutItsThinking()
    {
        var transcript = new RemoteConversationTranscript
        {
            Messages = new List<RemoteConversationTranscriptMessage>
            {
                new() { Role = "user", Content = "Fix the tests." },
                new() { Role = "assistant", Content = "<think>Which tests?</think>Looking at them now." },
                new() { Role = "tool", Content = "3 passed" },
                new() { Role = "assistant", Content = "<think>done</think>Fixed 3 smoke tests; all pass." },
                new() { Role = "assistant", Content = "<think>only thinking</think>" }
            }
        };

        Assert.Equal("Fixed 3 smoke tests; all pass.", BackgroundWorkerService.ClosingReport(transcript));
    }

    [Fact]
    public void AWorkerThatSaidNothing_SaysSo()
    {
        Assert.Equal("It finished without writing a report.", BackgroundWorkerService.ClosingReport(new RemoteConversationTranscript()));
    }

    private sealed class NoProvider : IAIProvider
    {
        public string Id => "none";

        public Task<AIResponse> GenerateResponseAsync(
            List<Message> messages,
            Dictionary<string, JsonSchema> tools,
            string model,
            double? temperature = null,
            int? maxTokens = null,
            CancellationToken cancellationToken = default,
            Action<string>? textDeltaCallback = null,
            RawStreamRecorder? rawStreamRecorder = null) =>
            throw new InvalidOperationException("not used");
    }
}
