using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Xunit;

namespace Automaton.Core.Tests;

/// <summary>
/// The model-free half of the suggested next reply (SUGGESTREPLY.md): when a conversation is
/// worth suggesting for, the request that asks, the clean-up of the answer, and when thinking
/// may be switched off for it.
/// </summary>
public sealed class ReplySuggestionTests
{
    private static Message User(string text) => new() { Id = "u", Role = "user", Content = text };

    private static Message Assistant(string text, params MessagePart[] parts) =>
        new() { Id = "a", Role = "assistant", Content = text, Parts = parts.ToList() };

    [Fact]
    public void AFinishedReplyIsWorthSuggestingFor()
    {
        Assert.Null(ReplySuggestions.SkipReason(new List<Message> { User("fix it"), Assistant("Fixed and tested.") }));
    }

    [Fact]
    public void AReplyWhoseTextIsOnlyInPartsStillCounts()
    {
        var reply = Assistant(string.Empty, new MessagePart { Type = "text", Text = "Done." });

        Assert.Null(ReplySuggestions.SkipReason(new List<Message> { User("go"), reply }));
    }

    [Fact]
    public void NoSuggestionWhenTheConversationDidNotEndOnAFinishedReply()
    {
        Assert.NotNull(ReplySuggestions.SkipReason(null));
        Assert.NotNull(ReplySuggestions.SkipReason(new List<Message>()));
        Assert.NotNull(ReplySuggestions.SkipReason(new List<Message> { User("hello") }));
        Assert.NotNull(ReplySuggestions.SkipReason(new List<Message> { User("go"), Assistant("   ") }));
        Assert.NotNull(ReplySuggestions.SkipReason(new List<Message> { User("go"), new() { Role = "tool", Content = "result" } }));

        var endedOnToolCall = Assistant("Let me look.", new MessagePart { Type = "tool", Tool = "read", CallId = "c1" });
        Assert.Equal("turn ended on a tool call", ReplySuggestions.SkipReason(new List<Message> { User("go"), endedOnToolCall }));
    }

    [Fact]
    public void TheRequestIsACopyWithTheInstructionLast()
    {
        var digested = new List<Message>
        {
            new() { Role = "system", Content = "system prompt" },
            User("commit it\n\n[goal digest]"),
            Assistant("Committed.")
        };

        var request = ReplySuggestions.BuildRequest(digested);

        Assert.Equal(3, digested.Count);
        Assert.Equal(4, request.Count);
        for (var i = 0; i < digested.Count; i++)
        {
            Assert.Same(digested[i], request[i]);
        }

        Assert.Equal("user", request[^1].Role);
        Assert.Equal(ReplySuggestions.Instruction, request[^1].Content);
        Assert.Equal("commit it\n\n[goal digest]", request[1].Content);
    }

    [Theory]
    [InlineData("push it", "push it")]
    [InlineData("  \"commit this\"  ", "commit this")]
    [InlineData("“yes build them”", "yes build them")]
    [InlineData("User: run the tests", "run the tests")]
    [InlineData("Suggestion: 'looks good'", "looks good")]
    [InlineData("\n\nship it\nbecause the tests pass", "ship it")]
    public void TheAnswerIsCleanedToOneLine(string answer, string expected)
    {
        Assert.Equal(expected, ReplySuggestions.Clean(answer, out var rejected));
        Assert.Null(rejected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \n  ")]
    [InlineData("NONE")]
    [InlineData("none.")]
    [InlineData("\"NONE\"")]
    [InlineData("\"\"")]
    public void NothingUsefulMeansNoSuggestion(string? answer)
    {
        Assert.Null(ReplySuggestions.Clean(answer, out var rejected));
        Assert.False(string.IsNullOrWhiteSpace(rejected));
    }

    [Fact]
    public void AnOverLongAnswerIsRejected()
    {
        var answer = new string('x', ReplySuggestions.MaxSuggestionCharacters + 1);

        Assert.Null(ReplySuggestions.Clean(answer, out var rejected));
        Assert.Contains("limit", rejected);
        Assert.NotNull(ReplySuggestions.Clean(new string('x', ReplySuggestions.MaxSuggestionCharacters), out _));
    }

    [Fact]
    public void ThinkingIsTurnedOffOnlyWhereTheEndpointIsKnownToTakeIt()
    {
        var plain = new ProviderConfig();
        Assert.False(ReplySuggestions.CanTurnThinkingOff(plain, null));
        Assert.True(ReplySuggestions.CanTurnThinkingOff(plain, "high"));

        var configured = new ProviderConfig
        {
            RequestParameters = new Dictionary<string, JsonElement>
            {
                ["chat_template_kwargs"] = JsonSerializer.SerializeToElement(new { enable_thinking = true })
            }
        };
        Assert.True(ReplySuggestions.CanTurnThinkingOff(configured, null));

        var noOffRung = new ProviderConfig { ReasoningEffortLevels = new List<string> { "low", "high" } };
        Assert.False(ReplySuggestions.CanTurnThinkingOff(noOffRung, "high"));

        Assert.False(ReplySuggestions.CanTurnThinkingOff(null, "high"));
    }

    [Fact]
    public void TheOutputBudgetNeverExceedsTheProvidersCap()
    {
        Assert.Equal(ReplySuggestions.MaxOutputTokensWithoutThinking, ReplySuggestions.OutputBudget(true, null));
        Assert.Equal(ReplySuggestions.MaxOutputTokensWithThinking, ReplySuggestions.OutputBudget(false, null));
        Assert.Equal(500, ReplySuggestions.OutputBudget(false, 500));
        Assert.Equal(ReplySuggestions.MaxOutputTokensWithoutThinking, ReplySuggestions.OutputBudget(true, 500));
    }

    [Fact]
    public void TheSwitchSurvivesTheThinkingLevelCopy()
    {
        var provider = new ProviderConfig { SuggestReplies = true };

        Assert.True(ReasoningEffortSettings.ApplyTo(provider, ReasoningEffortSettings.None).SuggestReplies);
        Assert.True(ReasoningEffortSettings.ApplyTo(provider, "high").SuggestReplies);
    }

    [Fact]
    public void TheSwitchIsOffByDefaultAndRoundTripsThroughConfigJson()
    {
        Assert.False(new ProviderConfig().SuggestReplies);

        var json = JsonSerializer.Serialize(new ProviderConfig { SuggestReplies = true });
        Assert.Contains("\"suggestReplies\":true", json);
        Assert.True(JsonSerializer.Deserialize<ProviderConfig>(json)!.SuggestReplies);
    }

    [Fact]
    public async Task ARunnerThatCannotSuggestDeclines()
    {
        IRemoteConversationService runner = new Calendar.FakeConversationRunner();

        var answer = await runner.SuggestNextUserMessageAsync("state-1");

        Assert.Null(answer.Suggestion);
        Assert.False(string.IsNullOrWhiteSpace(answer.SkippedReason));
    }
}
