using PersonaBot;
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
}
