using Automaton.AI.Interfaces;
using Automaton.Core.Interfaces;
using Automaton.Core.Streaming;
using PersonaBot;
using Xunit;

/// <summary>The chat's ↑/↓ arrows step between your own messages; the model's thinking reaches the chat.</summary>
public sealed class ChatNavigationTests
{
    private static readonly double[] Mine = [12, 400, 900, 1500];

    [Theory]
    [InlineData(1000, true, 900.0)]   // below the third: up goes to it
    [InlineData(892, true, 400.0)]    // the third is at the top already: up goes past it
    [InlineData(0, true, null)]       // nothing above the first
    [InlineData(1000, false, 1500.0)] // down goes to the next one below
    [InlineData(392, false, 900.0)]   // the second is at the top: down goes to the third
    [InlineData(1492, false, null)]   // past the last: the caller scrolls to the newest reply
    public void ArrowsGoToTheNearestOfYourMessages(double offset, bool previous, double? expected)
    {
        Assert.Equal(expected, TranscriptNavigation.Target(Mine, offset, previous));
    }

    [Fact]
    public void NoMessagesMeansNoTarget()
    {
        Assert.Null(TranscriptNavigation.Target([], 300, previous: true));
        Assert.Null(TranscriptNavigation.Target([], 300, previous: false));
    }

    [Fact]
    public void ThinkingAndToolCallsAreShownUnlessTurnedOff()
    {
        var settings = new Settings();
        Assert.True(settings.ShowThinking);
        Assert.True(settings.ShowToolCalls);
        var json = System.Text.Json.JsonSerializer.Serialize(new Settings { ShowThinking = false, ShowToolCalls = false });
        var back = System.Text.Json.JsonSerializer.Deserialize<Settings>(json)!;
        Assert.False(back.ShowThinking);
        Assert.False(back.ShowToolCalls);
    }

    private sealed class ThinkingProvider : IAIProvider
    {
        public string Id => "thinking-fixture";
        public Task<AIResponse> GenerateResponseAsync(List<Message> messages, Dictionary<string, JsonSchema> tools, string model,
            double? temperature = null, int? maxTokens = null, CancellationToken cancellationToken = default,
            Action<string>? textDeltaCallback = null, RawStreamRecorder? rawStreamRecorder = null) =>
            Task.FromResult(new AIResponse { Reasoning = "  The receipts folder is the place to start.  ", Text = "Starting with the receipts." });
    }

    private sealed class QuietShell : IGuestShell
    {
        public Task<string> ExecuteAsync(string script, CancellationToken token = default) => Task.FromResult("Exit code: 0");
        public Task SynchronizeAsync(CancellationToken token) => Task.CompletedTask;
    }

    [Fact]
    public async Task TheModelsThinkingIsShownBeforeItsReply()
    {
        var shown = new List<(string Role, string Text)>();
        var runtime = new QemuRuntime(Path.GetTempPath());
        await using (runtime)
        {
            var tools = new GuestTools(new GuestComputer(runtime), new QuietShell());
            using (tools.Session)
            {
                using var chat = new TestingChat(new Settings { Model = "fixture" }, tools, new ThinkingProvider());
                await chat.RunAsync("Do the books", (role, text) => shown.Add((role, text)), CancellationToken.None);
            }
        }
        Assert.Equal([("Thinking", "The receipts folder is the place to start."), ("PersonaBot", "Starting with the receipts.")], shown);
    }
}
