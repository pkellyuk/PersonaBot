using System.Linq;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Xunit;

namespace Automaton.Core.Tests;

/// <summary>
/// Covers the rule that one resolver decides which model answers, and that it
/// says so when it cannot give a conversation what it asked for.
///
/// These are regression tests for a real incident: a chat displayed
/// "llamacpp: qwen3.6" for days while deepseek-v4-flash served every turn. Four
/// copies of this logic had drifted, the label was built from one of them and
/// the turn from another, and no code path anywhere recorded the disagreement.
/// </summary>
public sealed class ConversationModelResolverTests
{
    private static AppConfig BuildConfig()
    {
        return new AppConfig
        {
            DefaultProvider = "Deepseek V4 Flash",
            // The legacy top-level fields, left pointing somewhere else entirely.
            // This is the exact shape that caused the incident.
            Llm = new LlmConfig { Provider = "llamacpp", Model = "llamacpp" },
            Providers = new()
            {
                ["llamacpp"] = new ProviderConfig
                {
                    Type = "openai-compatible",
                    BaseUrl = "https://relay.example.com/v1",
                    DefaultModel = "qwen3.6",
                    Enabled = true
                },
                ["Deepseek V4 Flash"] = new ProviderConfig
                {
                    Type = "openai-compatible",
                    BaseUrl = "https://api.deepseek.com/v1",
                    DefaultModel = "deepseek-v4-flash",
                    Enabled = true
                }
            }
        };
    }

    [Fact]
    public void ResolveDefault_UsesDefaultProvider_NotTheLegacyLlmProviderField()
    {
        var resolution = ConversationModelResolver.ResolveDefault(BuildConfig());

        // Llm.Provider says "llamacpp". It must not win: it is not what the
        // Settings screen's Default tick writes, and letting it win here while
        // the picker read DefaultProvider is what split the label from the turn.
        Assert.Equal("Deepseek V4 Flash", resolution.ProviderKey);
        Assert.Equal("deepseek-v4-flash", resolution.ModelId);
        Assert.Equal("https://api.deepseek.com/v1", resolution.BaseUrl);
        Assert.False(resolution.Substituted);
    }

    [Fact]
    public void Resolve_WithNoOverride_MatchesTheLabelThePickerShows()
    {
        var config = BuildConfig();

        var resolution = ConversationModelResolver.Resolve(config, null, null);
        var defaultOption = ConversationModelResolver.BuildModelOptions(config).Single(option => option.IsDefault);

        Assert.Equal(
            ConversationModelResolver.FormatDefaultLabel(resolution.ProviderKey, resolution.ModelId),
            defaultOption.Label);
    }

    [Fact]
    public void Resolve_HonoursAnOverrideThatNamesAUsableProvider()
    {
        var resolution = ConversationModelResolver.Resolve(BuildConfig(), "llamacpp", "qwen3.6");

        Assert.Equal("llamacpp", resolution.ProviderKey);
        Assert.Equal("qwen3.6", resolution.ModelId);
        Assert.False(resolution.Substituted);
        Assert.Null(resolution.SubstitutionReason);
    }

    [Fact]
    public void Resolve_WhenProviderIsMissing_SubstitutesAndDiscardsTheRequestedModelId()
    {
        var config = BuildConfig();
        config.Providers.Remove("llamacpp");

        var resolution = ConversationModelResolver.Resolve(config, "llamacpp", "qwen3.6");

        Assert.True(resolution.Substituted);
        Assert.Equal("Deepseek V4 Flash", resolution.ProviderKey);

        // The old code kept the requested model id across the provider swap, so a
        // turn could ask DeepSeek for "qwen3.6". A model id belongs to the endpoint
        // it was chosen for and does not survive the substitution.
        Assert.Equal("deepseek-v4-flash", resolution.ModelId);
        Assert.Equal("qwen3.6", resolution.RequestedModelId);
        Assert.Contains("does not exist", resolution.SubstitutionReason);
    }

    [Fact]
    public void Resolve_WhenProviderIsDisabled_SubstitutesAndSaysWhy()
    {
        var config = BuildConfig();
        config.Providers["llamacpp"].Enabled = false;

        var resolution = ConversationModelResolver.Resolve(config, "llamacpp", "qwen3.6");

        Assert.True(resolution.Substituted);
        Assert.Equal("Deepseek V4 Flash", resolution.ProviderKey);
        Assert.Contains("disabled", resolution.SubstitutionReason);
    }

    [Fact]
    public void Resolve_MatchesProviderKeysCaseInsensitively()
    {
        // Provider keys are typed by hand on each device and shared between them,
        // so a difference of case must not read as a different provider.
        var resolution = ConversationModelResolver.Resolve(BuildConfig(), "LlamaCpp", null);

        Assert.Equal("llamacpp", resolution.ProviderKey);
        Assert.Equal("qwen3.6", resolution.ModelId);
        Assert.False(resolution.Substituted);
    }

    [Fact]
    public void ResolveProviderModelId_OnlyTheDefaultProviderInheritsTheLegacyModel()
    {
        var config = BuildConfig();
        config.Providers["llamacpp"].DefaultModel = null;
        config.Providers["Deepseek V4 Flash"].DefaultModel = null;

        // Llm.Model is a top-level default and belongs to the default provider only.
        Assert.Equal("llamacpp", ConversationModelResolver.ResolveProviderModelId(config, "Deepseek V4 Flash", config.Providers["Deepseek V4 Flash"]));
        Assert.Equal(ConversationModelResolver.UnknownModelId, ConversationModelResolver.ResolveProviderModelId(config, "llamacpp", config.Providers["llamacpp"]));
    }

    [Fact]
    public void BuildModelOptions_ListsTheDefaultOnceAndLabelsItAsTheDefault()
    {
        var options = ConversationModelResolver.BuildModelOptions(BuildConfig());

        var defaults = options.Where(option => option.IsDefault).ToList();
        Assert.Single(defaults);
        Assert.StartsWith("Default (", defaults[0].Label);
        Assert.Null(defaults[0].ProviderKey);

        // The provider that is already the default must not also appear as a
        // concrete pick, or the picker offers the same thing twice.
        Assert.DoesNotContain(options, option => !option.IsDefault && option.ProviderKey == "Deepseek V4 Flash");
        Assert.Contains(options, option => option.ProviderKey == "llamacpp" && option.ModelId == "qwen3.6");
    }

    [Fact]
    public void ResolveDefault_FallsBackToAnEnabledProviderWhenTheDefaultIsUnusable()
    {
        var config = BuildConfig();
        config.DefaultProvider = "a provider that was deleted";

        var resolution = ConversationModelResolver.ResolveDefault(config);

        Assert.Equal("llamacpp", resolution.ProviderKey);
        Assert.Equal("qwen3.6", resolution.ModelId);
    }

    [Fact]
    public void Model_options_advertise_each_providers_effort_ladder_without_aliasing_configuration()
    {
        var config = BuildConfig();
        config.Providers[config.DefaultProvider].ReasoningEffortLevels = ["none", "low", "high", "max"];
        var options = ConversationModelResolver.BuildModelOptions(config);
        var advertised = Assert.Single(options, option => option.IsDefault);
        Assert.Equal(new[] { "none", "low", "high", "max" }, advertised.ReasoningEffortLevels);
        Assert.Equal(ReasoningEffortSettings.CycleOrder, Assert.Single(options, option => option.ProviderKey == "llamacpp").ReasoningEffortLevels);
        advertised.ReasoningEffortLevels!.Clear();
        Assert.Equal(4, config.Providers[config.DefaultProvider].ReasoningEffortLevels!.Count);
    }

    [Fact]
    public void Older_model_option_payloads_keep_effort_capability_absent()
    {
        var legacy = System.Text.Json.JsonSerializer.Deserialize<RemoteConversationModelOption>("{\"ProviderKey\":\"peer\",\"ModelId\":\"model\"}")!;
        Assert.Null(legacy.ReasoningEffortLevels);
        Assert.DoesNotContain("ReasoningEffortLevels", System.Text.Json.JsonSerializer.Serialize(legacy));
    }
}
