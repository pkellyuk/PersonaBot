using System.Text.Json;
using System.Text.Json.Nodes;
using Automaton.Cli.Services;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Xunit;

namespace Automaton.Cli.Tests;

public sealed class CliConfigurationEditTests
{
    internal static AppConfig Configuration()
    {
        return new AppConfig
        {
            DefaultProvider = "Cloud.Model",
            DefaultAgent = "custom",
            Theme = "Dark",
            TreePaneWidth = 40,
            PermissionOverride = "ask",
            EnableDirectorFullToolAccess = true,
            Llm = new LlmConfig { Provider = "Cloud.Model", Model = "custom-model", MaxTokens = 1234 },
            Agents = new() { ["custom"] = new AgentConfig { Description = "Retain this", SystemPrompt = "Custom prompt" } },
            Permissions = new() { ["shell"] = "deny" },
            Experimental = new ExperimentalConfig { BatchTool = true },
            Providers = new()
            {
                ["Cloud.Model"] = new ProviderConfig
                {
                    Type = "openai-compatible",
                    ApiKey = "test-key",
                    BaseUrl = "https://example.invalid/v1",
                    DefaultModel = "default-model",
                    MaxContextTokens = 32768,
                    MaxOutputTokens = 3456,
                    ReasoningEffortLevels = ["none", "low", "max"],
                    SuggestReplies = true,
                    IsCloud = true,
                    RequestParameters = new() { ["custom"] = JsonSerializer.SerializeToElement(new { enabled = true }) }
                }
            },
            McpServers = [new McpServerConfig()],
            Director = new DirectorConfig { ApiKey = "director-key" }
        };
    }

    internal static void Equivalent<T>(T expected, T actual)
        => Assert.True(JsonNode.DeepEquals(JsonSerializer.SerializeToNode(expected), JsonSerializer.SerializeToNode(actual)));

    [Fact]
    public void Clone_has_no_mutable_aliases_to_live_settings()
    {
        var config = Configuration();
        var before = CliConfigurationEdit.Clone(config);
        var copy = CliConfigurationEdit.Clone(config);

        copy.Llm.Model = "edited";
        copy.Providers["Cloud.Model"].ReasoningEffortLevels!.Clear();
        copy.Providers["Cloud.Model"].RequestParameters.Clear();
        copy.Agents["custom"].Description = "edited";
        copy.McpServers.Clear();
        copy.Director.ApiKey = "edited";

        Equivalent(before, config);
    }

    [Fact]
    public void Apply_preserves_all_fields_and_injected_object_identities()
    {
        var live = new AppConfig();
        var injectedLlm = live.Llm;
        var edited = Configuration();

        CliConfigurationEdit.Apply(live, edited);

        Assert.Same(injectedLlm, live.Llm);
        Equivalent(edited, live);
        edited.Llm.Model = "later edit";
        edited.Providers.Clear();
        Assert.Equal("custom-model", live.Llm.Model);
        Assert.Single(live.Providers);
    }

    [Fact]
    public void Merge_keeps_unrelated_external_changes_including_hidden_provider_fields()
    {
        var original = Configuration();
        var edited = CliConfigurationEdit.Clone(original);
        var latest = CliConfigurationEdit.Clone(original);
        edited.Theme = "Light";
        edited.Providers["Cloud.Model"].BaseUrl = "https://edited.invalid/v1";
        latest.TreePaneWidth = 32;
        latest.Providers["Cloud.Model"].MaxOutputTokens = 9999;
        latest.Providers["another"] = new ProviderConfig();

        var merged = CliConfigurationEdit.Merge(original, edited, latest);

        Assert.Equal("Light", merged.Theme);
        Assert.Equal(32, merged.TreePaneWidth);
        Assert.Equal("https://edited.invalid/v1", merged.Providers["Cloud.Model"].BaseUrl);
        Assert.Equal(9999, merged.Providers["Cloud.Model"].MaxOutputTokens);
        Assert.Contains("another", merged.Providers.Keys);
    }

    [Fact]
    public void Merge_rejects_same_field_conflict_without_exposing_values_or_mutating_inputs()
    {
        var original = Configuration();
        var edited = CliConfigurationEdit.Clone(original);
        var latest = CliConfigurationEdit.Clone(original);
        edited.Providers["Cloud.Model"].ApiKey = "form-secret";
        latest.Providers["Cloud.Model"].ApiKey = "external-secret";
        var before = CliConfigurationEdit.Clone(latest);

        var error = Assert.Throws<InvalidOperationException>(() => CliConfigurationEdit.Merge(original, edited, latest));

        Assert.Contains("apiKey", error.Message);
        Assert.DoesNotContain("secret", error.Message);
        Equivalent(before, latest);
    }

    [Fact]
    public void Merge_rejects_deleting_or_renaming_a_provider_changed_elsewhere()
    {
        var original = Configuration();
        var edited = CliConfigurationEdit.Clone(original);
        var latest = CliConfigurationEdit.Clone(original);
        edited.Providers["renamed"] = edited.Providers["Cloud.Model"];
        edited.Providers.Remove("Cloud.Model");
        latest.Providers["Cloud.Model"].IsCloud = false;

        Assert.Throws<InvalidOperationException>(() => CliConfigurationEdit.Merge(original, edited, latest));
    }

    [Fact]
    public void Merge_distinguishes_a_deleted_dictionary_entry_from_a_null_value()
    {
        var original = Configuration();
        original.Permissions["nullable"] = null!;
        var edited = CliConfigurationEdit.Clone(original);
        var latest = CliConfigurationEdit.Clone(original);
        edited.Permissions.Remove("nullable");
        latest.Theme = "Light";

        var merged = CliConfigurationEdit.Merge(original, edited, latest);

        Assert.False(merged.Permissions.ContainsKey("nullable"));
        Assert.Equal("Light", merged.Theme);
    }

    [Fact]
    public void Merge_accepts_the_same_change_from_two_writers()
    {
        var original = Configuration();
        var edited = CliConfigurationEdit.Clone(original);
        edited.Theme = "Light";

        Equivalent(edited, CliConfigurationEdit.Merge(original, edited, CliConfigurationEdit.Clone(edited)));
    }

    [Fact]
    public void Merge_preserves_an_explicit_provider_reorder_and_external_additions()
    {
        var original = Configuration();
        original.Providers["second"] = new ProviderConfig();
        var edited = CliConfigurationEdit.Clone(original);
        edited.Providers = new()
        {
            ["second"] = edited.Providers["second"],
            ["Cloud.Model"] = edited.Providers["Cloud.Model"]
        };
        var latest = CliConfigurationEdit.Clone(original);
        latest.Providers["external"] = new ProviderConfig();

        var merged = CliConfigurationEdit.Merge(original, edited, latest);

        Assert.Equal(new[] { "second", "Cloud.Model", "external" }, merged.Providers.Keys);
    }

    [Fact]
    public void Save_merges_external_fields_and_preserves_the_active_chats_model()
    {
        var live = Configuration();
        var injectedLlm = live.Llm;
        var original = CliConfigurationEdit.Clone(live);
        var edited = CliConfigurationEdit.Clone(live);
        edited.Theme = "Light";
        var persisted = CliConfigurationEdit.Clone(live);
        persisted.Llm.Model = "stored-default";
        persisted.Providers["Cloud.Model"].IsCloud = false;
        var service = new ConfigStore(persisted);

        CliConfigurationEdit.Save(service, live, original, edited);

        Assert.Equal("Light", service.Saved!.Theme);
        Assert.False(service.Saved.Providers["Cloud.Model"].IsCloud);
        Assert.Equal("stored-default", service.Saved.Llm.Model);
        Assert.Equal("custom-model", live.Llm.Model);
        Assert.False(live.Providers["Cloud.Model"].IsCloud);
        Assert.Same(injectedLlm, live.Llm);
    }

    [Fact]
    public void Failed_save_leaves_live_configuration_unchanged()
    {
        var live = Configuration();
        var before = CliConfigurationEdit.Clone(live);
        var edited = CliConfigurationEdit.Clone(live);
        edited.Theme = "Light";
        var service = new ConfigStore(before) { FailWrite = true };

        Assert.Throws<IOException>(() => CliConfigurationEdit.Save(service, live, before, edited));

        Equivalent(before, live);
        Assert.Null(service.Saved);
    }

    [Fact]
    public void Conflicting_save_does_not_write_or_change_live_configuration()
    {
        var live = Configuration();
        var before = CliConfigurationEdit.Clone(live);
        var edited = CliConfigurationEdit.Clone(live);
        var latest = CliConfigurationEdit.Clone(live);
        edited.Theme = "Light";
        latest.Theme = "Default";
        var service = new ConfigStore(latest);

        Assert.Throws<InvalidOperationException>(() => CliConfigurationEdit.Save(service, live, before, edited));

        Assert.Null(service.Saved);
        Equivalent(before, live);
    }

    private sealed class ConfigStore(AppConfig current) : IConfigService
    {
        public bool FailWrite { get; init; }
        public AppConfig? Saved { get; private set; }
        public AppConfig LoadConfig(string? directory = null) => CliConfigurationEdit.Clone(current);
        public AppConfig LoadOrCreateConfig(string? directory = null) => LoadConfig(directory);
        public string GetConfigPath() => "test.db";
        public string GetCachedConfigPath() => "test.db";

        public void SaveConfig(AppConfig config, string? directory = null)
        {
            if (FailWrite)
            {
                throw new IOException("Test disk failure");
            }
            Saved = CliConfigurationEdit.Clone(config);
        }
    }
}
