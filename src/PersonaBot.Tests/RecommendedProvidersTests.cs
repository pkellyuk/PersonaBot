using PersonaBot;
using Automaton.AI.Services;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text.Json;
using Xunit;

/// <summary>The recommended providers: what they fill in, and recognising one already in use.</summary>
public sealed class RecommendedProvidersTests
{
    [Fact]
    public void DeepSeekFlashIsRecommendedAsDeepSeekDocumentsIt()
    {
        var deepSeek = Assert.Single(RecommendedProviders.All, p => p.Name == "DeepSeek");
        // api-docs.deepseek.com, 16 Nov 2026: OpenAI-format address, current model id, keys page.
        Assert.Equal("https://api.deepseek.com", deepSeek.BaseUrl);
        Assert.Equal("deepseek-flash", deepSeek.Model);
        Assert.Equal("openai-compatible", deepSeek.ProviderType);
        Assert.Equal("https://platform.deepseek.com/api_keys", deepSeek.KeysUrl);
        foreach (var p in RecommendedProviders.All)
        {
            Assert.True(Uri.TryCreate(p.BaseUrl, UriKind.Absolute, out var u) && u.Scheme == "https", p.Name);
            Assert.StartsWith("https://", p.KeysUrl);
        }
    }

    [Theory]
    [InlineData("https://api.deepseek.com", "deepseek-flash", true)]
    [InlineData("https://api.deepseek.com/v1", "deepseek-flash", true)]       // the address with /v1 works too
    [InlineData("https://API.DeepSeek.com/", "DeepSeek-Flash", true)]
    [InlineData("https://api.deepseek.com/v1", "deepseek-v4-flash", true)]    // the retired alias, served by Flash
    [InlineData("https://api.deepseek.com", "deepseek-v4-pro", false)]        // no vision
    [InlineData("https://api.openai.com/v1", "deepseek-flash", false)]
    [InlineData("", "deepseek-flash", false)]
    [InlineData("not a url", "deepseek-flash", false)]
    [InlineData("https://api.deepseek.com", "", false)]
    public void ASettingAlreadyInUseIsRecognised(string url, string model, bool matches) =>
        Assert.Equal(matches, RecommendedProviders.Matching(url, model) != null);

    [Fact]
    public void ChangingTheProviderOriginRequiresReplacingItsSavedKey()
    {
        var settings = new Settings { BaseUrl = "https://api.deepseek.com/v1", ProtectedApiKey = "stored-credential" };
        settings.SetProviderEndpoint("https://api.deepseek.com", null);
        Assert.Equal("stored-credential", settings.ProtectedApiKey);
        Assert.Throws<ArgumentException>(() => settings.SetProviderEndpoint("https://openrouter.ai/api/v1", ""));
        Assert.Throws<ArgumentException>(() => settings.SetProviderEndpoint("http://api.deepseek.com", ""));
        Assert.Throws<ArgumentException>(() => settings.SetProviderEndpoint("https://api.deepseek.com:444", ""));
        Assert.Equal("https://api.deepseek.com", settings.BaseUrl);
        Assert.Equal("stored-credential", settings.ProtectedApiKey);
    }

    [Fact]
    public void RecognisedPresetsSupplyDefaultsAndRespectSupportedCustomLevels()
    {
        var settings = new Settings
        {
            BaseUrl = "https://api.deepseek.com/v1", Model = "deepseek-v4-flash",
            ReasoningEffortLevels = ["none", "medium", "max"], ReasoningEffort = "medium"
        };
        Assert.Equal(new[] { "none", "max" }, settings.ThinkingLevels);
        Assert.Null(settings.EffectiveThinkingEffort);

        settings.SetThinkingLevels(null);
        Assert.Equal(new[] { "none", "low", "high", "max" }, settings.ThinkingLevels);

        // Matching an origin alone cannot identify a model on an unrelated API route.
        settings.BaseUrl = "https://api.deepseek.com/another-route";
        Assert.Contains("medium", settings.ThinkingLevels);
    }

    [Theory]
    [InlineData("DeepSeek", "none", "reasoning_effort", "\"none\"")]
    [InlineData("OpenAI", "max", "reasoning.effort", "\"max\"")]
    [InlineData("OpenAI", "none", null, null)]
    [InlineData("Google Gemini", "low", "reasoning_effort", "\"low\"")]
    [InlineData("OpenRouter", "max", "reasoning.effort", "\"max\"")]
    [InlineData("Fireworks AI", "none", "reasoning_effort", "\"none\"")]
    [InlineData("Meta", "minimal", "reasoning_effort", "\"minimal\"")]
    [InlineData("Mistral", "medium", "reasoning_effort", "\"medium\"")]
    [InlineData("Moonshot AI", "max", "reasoning_effort", "\"max\"")]
    [InlineData("Anthropic via OpenRouter", "xhigh", "reasoning.effort", "\"xhigh\"")]
    [InlineData("Vercel AI Gateway", "max", "reasoning.effort", "\"max\"")]
    [InlineData("Together AI", "none", "reasoning.enabled", "false")]
    [InlineData("Together AI", "high", "reasoning_effort", "\"high\"")]
    [InlineData("Hostinger AI Router", "high", null, null)]
    [InlineData("xAI", "xhigh", "reasoning_effort", "\"xhigh\"")]
    public async Task PresetsSendOnlyTheirDocumentedReasoningFields(string name, string level, string? field, string? expected)
    {
        var preset = Assert.Single(RecommendedProviders.All, p => p.Name == name);
        var settings = new Settings
        {
            BaseUrl = preset.BaseUrl, Model = preset.Model, ProviderType = preset.ProviderType, ReasoningEffort = level
        };
        using var handler = new CaptureRequest(preset.ProviderType == "openai-responses");
        using var client = new HttpClient(handler);
        var provider = new ProviderFactory(NullLoggerFactory.Instance, client)
            .CreateProvider("fixture", settings.CreateProviderConfig());
        await provider.GenerateResponseAsync([new() { Role = "user", Content = "Hello" }], [], preset.Model);

        var body = handler.Body;
        Assert.False(body.TryGetProperty("chat_template_kwargs", out _));
        Assert.False(body.TryGetProperty("reasoning_budget_tokens", out _));
        Assert.Equal(field == "reasoning_effort", body.TryGetProperty("reasoning_effort", out _));
        Assert.Equal(field?.StartsWith("reasoning.", StringComparison.Ordinal) == true, body.TryGetProperty("reasoning", out _));
        if (field == null) return;
        foreach (var segment in field.Split('.')) body = body.GetProperty(segment);
        Assert.Equal(expected, body.GetRawText());
    }

    private sealed class CaptureRequest(bool responses) : HttpMessageHandler
    {
        public JsonElement Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var parsed = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            Body = parsed.RootElement.Clone();
            var reply = responses
                ? """{"status":"completed","output":[{"type":"message","content":[{"type":"output_text","text":"Hello"}]}]}"""
                : """{"choices":[{"message":{"role":"assistant","content":"Hello"},"finish_reason":"stop"}]}""";
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(reply) };
        }
    }
}
