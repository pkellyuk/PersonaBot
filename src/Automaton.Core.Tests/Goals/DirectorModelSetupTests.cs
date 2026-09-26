using System.Collections.Generic;
using System.Text.Json;
using Automaton.AI.Director;
using Automaton.Core.Models;
using Xunit;

namespace Automaton.Core.Tests.Goals;

/// <summary>The Director's choice of model: its own local server, or one of the app's providers.</summary>
public sealed class DirectorModelSetupTests
{
    private const string SecretKey = "sk-test-not-a-real-key";

    private static AppConfig Config(DirectorConfig director) => new()
    {
        DefaultProvider = "Deepseek V4 Flash",
        Providers = new Dictionary<string, ProviderConfig>
        {
            ["Deepseek V4 Flash"] = new()
            {
                Type = "openai-compatible",
                BaseUrl = "https://api.deepseek.com/v1",
                ApiKey = SecretKey,
                DefaultModel = "deepseek-v4-flash",
                MaxContextTokens = 1_000_000,
                ReasoningEffortLevels = ["none", "low", "high", "max"],
                RequestParameters = new Dictionary<string, JsonElement> { ["top_p"] = JsonSerializer.SerializeToElement(0.95) }
            },
            ["Small"] = new()
            {
                Type = "openai-compatible",
                BaseUrl = "http://small/v1",
                DefaultModel = "small-model",
                MaxContextTokens = 16_384,
                MaxOutputTokens = 1_024
            },
            ["Off"] = new() { BaseUrl = "http://off/v1", DefaultModel = "off-model", Enabled = false }
        },
        Director = director
    };

    [Fact]
    public void ByDefault_TheDirectorRunsOnItsOwnLocalServer_WithThinkingOff()
    {
        var director = new DirectorConfig();

        var setup = DirectorModelSetup.Build(Config(director), director);

        Assert.False(setup.IsHosted);
        Assert.Equal(director.BaseUrl, setup.ProviderConfig.BaseUrl);
        Assert.Equal(director.Model, setup.ModelId);
        Assert.Equal(256, setup.LlmConfig.MaxTokens);
        Assert.Equal("none", setup.ProviderConfig.RequestParameters["reasoning_effort"].GetString());
        Assert.Equal(DirectorModelSetup.DirectorProviderKey, setup.AppConfig.DefaultProvider);
        Assert.Single(setup.AppConfig.Providers);
    }

    [Fact]
    public void AProvider_IsUsedThroughACopy_WithItsUrlKeyAndDefaultModel()
    {
        var director = new DirectorConfig { Provider = "Deepseek V4 Flash" };
        var config = Config(director);

        var setup = DirectorModelSetup.Build(config, director);

        Assert.True(setup.IsHosted);
        Assert.Equal("https://api.deepseek.com/v1", setup.ProviderConfig.BaseUrl);
        Assert.Equal(SecretKey, setup.ProviderConfig.ApiKey);
        Assert.Equal("deepseek-v4-flash", setup.ModelId);
        Assert.Equal("deepseek-v4-flash", setup.LlmConfig.Model);
        Assert.Equal(4096, setup.LlmConfig.MaxTokens);
        Assert.Equal(65536, setup.LlmConfig.ContextLimitTokens);
        Assert.Equal("none", setup.ProviderConfig.RequestParameters["reasoning_effort"].GetString());
        Assert.True(setup.ProviderConfig.RequestParameters.ContainsKey("top_p"));
        Assert.Equal(DirectorModelSetup.DirectorProviderKey, setup.LlmConfig.Provider);

        // The app's provider, shared by every chat, is untouched.
        var shared = config.Providers["Deepseek V4 Flash"];
        Assert.False(shared.RequestParameters.ContainsKey("reasoning_effort"));
        Assert.Equal(1_000_000, shared.MaxContextTokens);
        Assert.NotSame(shared, setup.ProviderConfig);
    }

    [Fact]
    public void TheModelAndThinking_CanBeChosen_AndTheKeyIsMatchedIgnoringCase()
    {
        var director = new DirectorConfig { Provider = "deepseek v4 flash", ProviderModel = "deepseek-v4-pro", ProviderReasoningEffort = "high" };

        var setup = DirectorModelSetup.Build(Config(director), director);

        Assert.True(setup.IsHosted);
        Assert.Equal("deepseek-v4-pro", setup.ModelId);
        Assert.Equal("high", setup.ProviderConfig.RequestParameters["reasoning_effort"].GetString());
        Assert.False(setup.ProviderConfig.RequestParameters.ContainsKey("reasoning_budget_tokens"));
    }

    [Fact]
    public void NoThinkingLevel_LeavesTheProvidersOwnParametersAlone()
    {
        var director = new DirectorConfig { Provider = "Deepseek V4 Flash", ProviderReasoningEffort = string.Empty };

        var setup = DirectorModelSetup.Build(Config(director), director);

        Assert.False(setup.ProviderConfig.RequestParameters.ContainsKey("reasoning_effort"));
        Assert.Contains("as the provider sets it", setup.Description);
    }

    [Fact]
    public void TheLimits_NeverExceedWhatTheModelAllows()
    {
        var director = new DirectorConfig { Provider = "Small", ProviderMaxTokens = 8192, ProviderContextLimitTokens = 65536 };

        var setup = DirectorModelSetup.Build(Config(director), director);

        Assert.Equal(1024, setup.LlmConfig.MaxTokens);
        Assert.Equal(16_384, setup.LlmConfig.ContextLimitTokens);
    }

    [Theory]
    [InlineData("Missing", "is not configured")]
    [InlineData("Off", "is disabled")]
    public void AProviderThatCannotBeUsed_FallsBackToTheLocalServer_AndSaysWhy(string provider, string why)
    {
        var director = new DirectorConfig { Provider = provider };

        var setup = DirectorModelSetup.Build(Config(director), director);

        Assert.False(setup.IsHosted);
        Assert.Equal(director.BaseUrl, setup.ProviderConfig.BaseUrl);
        Assert.Contains(why, setup.Description);
    }

    [Fact]
    public void TheSignature_ChangesWithTheChoice_AndNeverHoldsTheKey()
    {
        var director = new DirectorConfig { Provider = "Deepseek V4 Flash" };
        var config = Config(director);
        var first = DirectorModelSetup.Build(config, director);
        var same = DirectorModelSetup.Build(config, director);

        director.ProviderReasoningEffort = "low";
        var thinking = DirectorModelSetup.Build(config, director);
        config.Providers["Deepseek V4 Flash"].ApiKey = "sk-another";
        var rekeyed = DirectorModelSetup.Build(config, director);
        var local = DirectorModelSetup.Build(config, new DirectorConfig());

        Assert.Equal(first.Signature, same.Signature);
        Assert.NotEqual(first.Signature, thinking.Signature);
        Assert.NotEqual(thinking.Signature, rekeyed.Signature);
        Assert.NotEqual(first.Signature, local.Signature);
        Assert.DoesNotContain(SecretKey, first.Signature);
        Assert.DoesNotContain(SecretKey, first.Description);
    }
}
