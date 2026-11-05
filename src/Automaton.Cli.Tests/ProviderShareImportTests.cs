using System.Text.Json;
using Automaton.Cli.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Xunit;

namespace Automaton.Cli.Tests;

/// <summary>
/// A provider shared from the desktop reached the CLI but was dropped with "Config service
/// not available": the import looked the store up through a static service provider that
/// only the desktop and Android set. These tests drive a real <see cref="RemoteSessionService"/>.
/// </summary>
public sealed class ProviderShareImportTests
{
    private const string Sender = "desktop-device";

    [Fact]
    public void A_shared_provider_is_saved_added_to_live_settings_reported_back_and_announced()
    {
        var store = new MemoryConfigService(new AppConfig { Providers = { ["existing"] = new ProviderConfig { DefaultModel = "old" } } });
        var live = store.LoadConfig();
        using var sessions = new RemoteSessionService(new DeviceIdentityService(), new Commands());
        var sent = new List<ConnectionEnvelope>();
        sessions.OutboundMessageCreated += (_, json) => sent.Add(ConnectionMessageSerializer.DeserializeEnvelope(json)!);
        using var import = new CliProviderShareImport(sessions, store, live);
        var changed = new List<string>();
        import.ProvidersChanged += key =>
        {
            // Listeners rebuild the picker from the live settings, so it must already be there.
            Assert.True(live.Providers.ContainsKey(key));
            changed.Add(key);
        };

        sessions.HandleInboundEnvelope(Share("shared-key", "shared-model"));

        Assert.Equal(new[] { "shared-key" }, changed);
        Assert.Equal("shared-model", store.LoadConfig().Providers["shared-key"].DefaultModel);
        Assert.Equal(new[] { "existing", "shared-key" }, live.Providers.Keys);
        Assert.Equal("shared-model", live.Providers["shared-key"].DefaultModel);
        var result = ConnectionMessageSerializer.DeserializeBody<ProviderShareResultBody>(
            Assert.Single(sent, e => e.Type == ConnectionMessageTypes.ProviderShareResult))!;
        Assert.True(result.Success);
        Assert.Equal("shared-key", result.ProviderKey);

        // The share arrived before the chat page existed; its notice waits for it.
        var notices = new List<string>();
        import.AttachNotifier(notices.Add);
        Assert.Contains("'shared-key'", Assert.Single(notices));
        Assert.Contains("was added", notices[0]);
    }

    [Fact]
    public void A_provider_already_present_is_left_alone_and_the_user_is_told()
    {
        var store = new MemoryConfigService(new AppConfig { Providers = { ["shared-key"] = new ProviderConfig { DefaultModel = "mine" } } });
        var live = store.LoadConfig();
        using var sessions = new RemoteSessionService(new DeviceIdentityService(), new Commands());
        using var import = new CliProviderShareImport(sessions, store, live);
        var notices = new List<string>();
        import.AttachNotifier(notices.Add);
        var changed = 0;
        import.ProvidersChanged += _ => changed++;

        sessions.HandleInboundEnvelope(Share("shared-key", "theirs"));

        Assert.Equal(0, changed);
        Assert.Equal("mine", store.LoadConfig().Providers["shared-key"].DefaultModel);
        Assert.Equal("mine", live.Providers["shared-key"].DefaultModel);
        Assert.Contains("was not added", Assert.Single(notices));
    }

    [Fact]
    public void After_dispose_the_session_no_longer_imports_into_the_cli_store()
    {
        var store = new MemoryConfigService(new AppConfig());
        var live = store.LoadConfig();
        using var sessions = new RemoteSessionService(new DeviceIdentityService(), new Commands());
        var import = new CliProviderShareImport(sessions, store, live);
        Assert.Same(store, sessions.ConfigService);

        import.Dispose();

        Assert.Null(sessions.ConfigService);
        sessions.HandleInboundEnvelope(Share("late", "model"));
        Assert.DoesNotContain("late", live.Providers.Keys);
    }

    private static ConnectionEnvelope Share(string key, string model) => ConnectionMessageSerializer.CreateEnvelope(
        ConnectionMessageTypes.ProviderShare, Sender,
        new ProviderShareBody { ProviderKey = key, ProviderConfig = new ProviderConfig { DefaultModel = model } });

    /// <summary>Stores the config as JSON so every load is a fresh copy, as ConfigService's are.</summary>
    private sealed class MemoryConfigService(AppConfig initial) : IConfigService
    {
        private string _json = JsonSerializer.Serialize(initial);
        public AppConfig LoadConfig(string? directory = null) => JsonSerializer.Deserialize<AppConfig>(_json)!;
        public AppConfig LoadOrCreateConfig(string? directory = null) => LoadConfig(directory);
        public void SaveConfig(AppConfig config, string? directory = null) => _json = JsonSerializer.Serialize(config);
        public string GetConfigPath() => "memory";
        public string GetCachedConfigPath() => "memory";
    }

    private sealed class Commands : IRemoteCommandHandler
    {
        public string GetWelcomeText() => "";
        public Task<RemoteCommandResult> ExecuteAsync(string text, CancellationToken cancellationToken = default)
            => Task.FromResult(new RemoteCommandResult { Success = true });
    }
}
