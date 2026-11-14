using Automaton.AI.Interfaces;
using Automaton.Core.Interfaces;
using Automaton.Core.Streaming;
using PersonaBot;
using Xunit;

/// <summary>
/// Max context and max output tokens (Automaton's per-model settings), the context indicator, and
/// Automaton's compaction running inside PersonaBot's chat.
/// </summary>
public sealed class ContextTests
{
    /// <summary>Records what each request asked for; answers compaction requests with a summary.</summary>
    private sealed class RecordingProvider : IAIProvider
    {
        public string Id => "context-fixture";
        public List<int?> MaxTokens { get; } = [];
        public int CompactionRequests { get; private set; }
        public Task<AIResponse> GenerateResponseAsync(List<Message> messages, Dictionary<string, JsonSchema> tools, string model,
            double? temperature = null, int? maxTokens = null, CancellationToken cancellationToken = default,
            Action<string>? textDeltaCallback = null, RawStreamRecorder? rawStreamRecorder = null)
        {
            MaxTokens.Add(maxTokens);
            if (messages[0].Content.StartsWith("You are compacting older conversation history", StringComparison.Ordinal))
            {
                CompactionRequests++;
                return Task.FromResult(new AIResponse { Text = "Summary: the operator is testing the basket; checkout not yet tried." });
            }
            return Task.FromResult(new AIResponse { Text = "Done." });
        }
    }

    private static async Task<(TestingChat Chat, RecordingProvider Provider, QemuRuntime Runtime, GuestTools Tools)> NewChatAsync(Settings settings)
    {
        var runtime = new QemuRuntime(Path.GetTempPath());
        var tools = new GuestTools(new GuestComputer(runtime), runtime.Shell);
        var provider = new RecordingProvider();
        await Task.CompletedTask;
        return (new TestingChat(settings, tools, provider), provider, runtime, tools);
    }

    [Fact]
    public async Task EveryRequestCarriesMaxOutputTokens()
    {
        var (chat, provider, runtime, tools) = await NewChatAsync(new Settings { Model = "fixture", MaxOutputTokens = 12_345 });
        await using (runtime) using (tools.Session) using (chat)
        {
            await chat.RunAsync("Hello", (_, _) => { }, CancellationToken.None);
        }
        Assert.Equal([12_345], provider.MaxTokens);
    }

    [Fact]
    public async Task BlankMaxOutputTokensUsesAutomatonsDefault()
    {
        var (chat, provider, runtime, tools) = await NewChatAsync(new Settings { Model = "fixture" });
        await using (runtime) using (tools.Session) using (chat)
        {
            await chat.RunAsync("Hello", (_, _) => { }, CancellationToken.None);
        }
        Assert.Equal([Settings.DefaultOutputTokens], provider.MaxTokens);
    }

    [Fact]
    public async Task ALongConversationIsCompactedBeforeTheNextRequest()
    {
        var settings = new Settings { Model = "fixture", MaxContextTokens = 4096 };
        var (chat, provider, runtime, tools) = await NewChatAsync(settings);
        var messages = new List<(string Role, string Text)>();
        var usages = new List<string>();
        chat.ContextUsageChanged += usages.Add;
        await using (runtime) using (tools.Session) using (chat)
        {
            // Well over the 4,096-token limit: about 40 messages of ~1,000 characters.
            var history = new SessionState();
            for (var i = 0; i < 40; i++)
            {
                history.History.Add(new Message { Id = $"u{i}", Role = i % 2 == 0 ? "user" : "assistant", Content = $"Step {i}: " + new string('x', 1000) });
            }
            chat.Restore(history);
            var before = Automaton.Core.Services.ConversationContextCompressor.EstimateTokens(history.History);
            await chat.RunAsync("Carry on", (role, text) => messages.Add((role, text)), CancellationToken.None);

            Assert.Equal(1, provider.CompactionRequests);
            Assert.Contains(messages, m => m.Role == "Context" && m.Text.StartsWith("Compacted the conversation", StringComparison.Ordinal));
            Assert.True(PersonaBotView.UsagePercent(chat.ContextUsage) < 100, chat.ContextUsage);
            Assert.True(before > settings.CreateCompressionSettings().GetCompressionTriggerTokens());
            Assert.NotEmpty(usages);
        }
    }

    [Fact]
    public void SettingsFeedAutomatonsProviderConfigAndCompaction()
    {
        var settings = new Settings { Model = "m", MaxContextTokens = 200_000, MaxOutputTokens = 32_000 };
        var config = settings.CreateProviderConfig();
        Assert.Equal(200_000, config.MaxContextTokens);
        Assert.Equal(32_000, config.MaxOutputTokens);
        Assert.Equal(200_000, settings.CreateCompressionSettings().ContextLimitTokens);
        Assert.Equal(Settings.DefaultContextTokens, new Settings().CreateCompressionSettings().ContextLimitTokens);
    }

    [Theory]
    [InlineData(1000, null)]
    [InlineData(null, 10)]
    [InlineData(8192, 8192)]
    public void OutOfRangeTokenSettingsAreRefused(int? context, int? output)
    {
        var settings = new Settings { Model = "m", MaxContextTokens = context, MaxOutputTokens = output };
        Assert.Throws<ArgumentException>(settings.Validate);
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("  ", null)]
    [InlineData("128,000", 128000)]
    [InlineData("200 000", 200000)]
    public void TokenFieldsAcceptCommasAndBlank(string text, int? expected)
    {
        Assert.Equal(expected, PersonaBotView.ParseOptionalTokens(text, "Max context tokens"));
    }

    [Fact]
    public void TokenFieldsRefuseWords()
    {
        Assert.Throws<ArgumentException>(() => PersonaBotView.ParseOptionalTokens("lots", "Max output tokens"));
    }

    [Theory]
    [InlineData("Context: 1200 tokens", 0)]
    [InlineData("Context: 45000 tokens\nMax: 90000  50%", 50)]
    [InlineData("Context: 99999 tokens\nMax: 90000  111%", 100)]
    public void TheRingReadsAutomatonsUsageText(string usage, int percent)
    {
        Assert.Equal(percent, PersonaBotView.UsagePercent(usage));
        var path = PersonaBotView.RingPath(percent);
        Assert.Equal(percent == 0, path == null);
        if (percent == 50) Assert.Equal("M8,2.5 A5.5,5.5 0 0 1 8,13.5", path);
    }
}
