using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Automaton.AI.Interfaces;
using Automaton.AI.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Streaming;
using Xunit;

namespace Automaton.Core.Tests;

/// <summary>
/// A tool call the output limit cut off must be reported to the model as a call that did not run.
/// On 2 Oct 2026 a chat tried to write one large file in a single call; the call was dropped, the
/// model was told only to "continue from where it stopped", made the same call again, and the turn
/// ended with nothing written once its automatic continues were used up.
/// </summary>
public sealed class TruncatedToolCallTests
{
    private static ToolContext Chat() => new()
    {
        SessionId = "chat",
        Messages = new List<Message>
        {
            new() { Id = "s", Role = "system", Content = "You are Automaton." },
            new() { Id = "u", Role = "user", Content = "Write render_town.py." }
        }
    };

    private static ConversationTurnProcessor Processor(IAIProvider provider) =>
        new(provider, new ToolRegistry(), new LlmConfig { Model = "scripted", MaxTokens = 4096 }, new AppConfig());

    private static AIResponse CutOffWrite(string? text) => new()
    {
        Text = text,
        FinishReason = "length",
        Truncated = true,
        TruncatedToolCalls = { "write" }
    };

    [Theory]
    [InlineData(null)]
    [InlineData("Writing the file now.")]
    public async Task TheModelIsTold_TheCallDidNotRun_AndToSplitIt(string? visibleText)
    {
        var provider = new Scripted(CutOffWrite(visibleText), new AIResponse { Text = "Done in parts.", FinishReason = "stop" });
        var chat = Chat();

        await Processor(provider).ProcessAsync(chat);

        var nudge = chat.Messages.Single(message => message.Role == "user" && message.Content.StartsWith("[SYSTEM]", StringComparison.Ordinal));
        Assert.Contains("'write' tool call did NOT run", nudge.Content);
        Assert.Contains("smaller calls", nudge.Content);
        Assert.DoesNotContain("Continue from exactly where it stopped", nudge.Content);
        Assert.Equal("Done in parts.", chat.Messages.Last().Content);
    }

    [Fact]
    public async Task APlainCutOffReply_IsStillAskedToCarryOn()
    {
        var provider = new Scripted(
            new AIResponse { Text = "Half a sent", FinishReason = "length", Truncated = true },
            new AIResponse { Text = "ence.", FinishReason = "stop" });
        var chat = Chat();

        await Processor(provider).ProcessAsync(chat);

        var nudge = chat.Messages.Single(message => message.Role == "user" && message.Content.StartsWith("[SYSTEM]", StringComparison.Ordinal));
        Assert.Contains("Continue from exactly where it stopped", nudge.Content);
    }

    [Fact]
    public void TheNudge_NamesEachToolOnce_AndTheLimit()
    {
        var nudge = ConversationTurnProcessor.BuildTruncatedToolCallNudge(new[] { "write", "Write", "edit" }, 24576);

        Assert.Contains("'write', 'edit'", nudge);
        Assert.Contains("24576", nudge);
    }

    private const string CallInThinking =
        "<think>\nEdit the thresholds right now.\n\n<tool_call>\n<function=edit>\n<parameter=filePath>\nqa_frames.py\n</parameter>\n</function>\n</tool_call>\n</think>";

    [Fact]
    public async Task AToolCallWrittenInsideTheThinking_IsAskedForAgain_InsteadOfEndingTheTurn()
    {
        // 3 Oct 2026: Qwen on Strata wrote its edit call as text in its thinking; no call was
        // parsed, the response had no visible text, and the chat stopped without a word.
        var provider = new Scripted(
            new AIResponse { Text = CallInThinking, Reasoning = CallInThinking, FinishReason = "stop" },
            new AIResponse { Text = "Thresholds updated.", FinishReason = "stop" });
        var chat = Chat();

        await Processor(provider).ProcessAsync(chat);

        var nudge = chat.Messages.Single(message => message.Role == "user" && message.Content.StartsWith("[SYSTEM]", StringComparison.Ordinal));
        Assert.Contains("did NOT run", nudge.Content);
        Assert.Equal("Thresholds updated.", chat.Messages.Last().Content);
    }

    [Fact]
    public async Task AModelThatKeepsWritingTheCallAsText_IsNotAskedForever()
    {
        var provider = new Scripted(new AIResponse { Text = CallInThinking, Reasoning = CallInThinking, FinishReason = "stop" });
        var chat = Chat();

        await Processor(provider).ProcessAsync(chat);

        Assert.Equal(3, chat.Messages.Count(message => message.Role == "user" && message.Content.StartsWith("[SYSTEM]", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task AResponseThatIsOnlyThinking_IsAskedToAct_InsteadOfEndingTheTurn()
    {
        // 3 Oct 2026: forty repeats of one sentence in the thinking, then stop - no answer, no call.
        const string loop = "<think>\nI need to look into this more. Let me check the details.\nI need to look into this more\n</think>";
        var provider = new Scripted(
            new AIResponse { Text = loop, Reasoning = "I need to look into this more.", FinishReason = "stop" },
            new AIResponse { Text = "Checked: the thresholds are right.", FinishReason = "stop" });
        var chat = Chat();

        await Processor(provider).ProcessAsync(chat);

        var nudge = chat.Messages.Single(message => message.Role == "user" && message.Content.StartsWith("[SYSTEM]", StringComparison.Ordinal));
        Assert.Contains("thinking only", nudge.Content);
        Assert.Equal("Checked: the thresholds are right.", chat.Messages.Last().Content);
    }

    [Theory]
    [InlineData("<think>plan</think>All done.", "plan")]
    [InlineData("All done.", null)]
    [InlineData("", null)]
    public void AnAnswer_OrNothingAtAll_IsNotThinkingOnly(string text, string? reasoning)
    {
        Assert.False(ConversationTurnProcessor.ThoughtButDidNotAnswer(new AIResponse { Text = text, Reasoning = reasoning, FinishReason = "stop" }));
    }

    [Theory]
    [InlineData("Use <tool_call> markup like this: <function=edit>.", null)]
    [InlineData("<think>plan</think>All done.", "I could write <tool_call> here")]
    [InlineData("Finished.", null)]
    public void AReplyWithAnAnswer_IsNotMistakenForOne(string text, string? reasoning)
    {
        Assert.False(ConversationTurnProcessor.WroteToolCallAsText(new AIResponse { Text = text, Reasoning = reasoning, FinishReason = "stop" }));
    }

    /// <summary>Returns its responses in order, repeating the last.</summary>
    private sealed class Scripted : IAIProvider
    {
        private readonly Queue<AIResponse> _responses;
        private AIResponse _last = new() { Text = "Done.", FinishReason = "stop" };

        public Scripted(params AIResponse[] responses)
        {
            _responses = new Queue<AIResponse>(responses);
        }

        public string Id => "scripted";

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
            if (_responses.Count > 0)
            {
                _last = _responses.Dequeue();
                if (!string.IsNullOrEmpty(_last.Text))
                {
                    textDeltaCallback?.Invoke(_last.Text);
                }
            }

            return Task.FromResult(_last);
        }
    }
}
