using Automaton.AI.Interfaces;
using Automaton.AI.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Services.Search;
using Automaton.Tools.DependencyInjection;
using Automaton.Tools.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Automaton.Headless;

/// <summary>
/// A conversation host: an Automaton node with no interface, whose whole job is to execute
/// chats on behalf of whoever asks and to be safe to kill at any moment.
///
/// It is structurally incapable of being a master - no master server is registered - so
/// there is no role to configure and no listen port to collide with the desktop's. See
/// XPSEP.md.
/// </summary>
internal sealed class HeadlessHost : IAsyncDisposable
{
    private readonly ServiceProvider _serviceProvider;
    private readonly DeviceIdentity _identity;

    public HeadlessHost()
    {
        AutomatonDebug.Log("HeadlessHost: Constructor entry");

        var configService = new ConfigService();
        var appConfig = configService.LoadOrCreateConfig();
        var llmConfig = appConfig.Llm;

        var syslogConfig = ConfigDatabase.Instance.GetSyslogSettings();
        if (syslogConfig != null)
        {
            AutomatonDebug.Initialize(syslogConfig);
        }

        _identity = new DeviceIdentityService().LoadOrCreate();

        var services = new ServiceCollection();
        ConfigureServices(services, configService, appConfig, llmConfig);
        _serviceProvider = services.BuildServiceProvider();

        AutomatonDebug.Log($"HeadlessHost: Constructor exit - deviceId={_identity.DeviceId}, deviceName={_identity.DeviceName}");
    }

    public string DeviceId => _identity.DeviceId;

    public string DeviceName => _identity.DeviceName;

    private static void ConfigureServices(
        IServiceCollection services,
        ConfigService configService,
        AppConfig appConfig,
        LlmConfig llmConfig)
    {
        AutomatonDebug.Log("HeadlessHost.ConfigureServices: Entry");

        services.AddLogging(builder => builder.AddConsole());

        services.AddSingleton(appConfig);
        services.AddSingleton(llmConfig);
        services.AddSingleton(new ConversationCompressionSettings
        {
            ContextLimitTokens = llmConfig.ContextLimitTokens,
            RecentMessagesToKeep = llmConfig.RecentMessagesToKeep,
            SummaryMaxCharacters = llmConfig.SummaryMaxCharacters
        });
        services.AddSingleton<IConfigService>(configService);

        services.AddSingleton<DeviceIdentityService>();
        services.AddSingleton<ConnectionConfigService>();
        services.AddSingleton<ConnectionRuntimeStatusService>();
        services.AddSingleton<DeviceTopologyService>();

        services.AddSingleton<IRemoteConversationService>(provider =>
        {
            try
            {
                return ActivatorUtilities.CreateInstance<RemoteConversationService>(provider);
            }
            catch (Exception ex)
            {
                // Matches the other heads: a host that cannot build the conversation
                // service still starts, registers, and reports the fault, rather than
                // dying before anyone can see why.
                AutomatonDebug.LogWarning($"HeadlessHost: RemoteConversationService disabled - {ex.Message}");
                return null!;
            }
        });

        services.AddSingleton<CalendarService>();
        services.AddSingleton<InboxService>();
        services.AddSingleton<CalendarSchedulerService>(provider =>
            new CalendarSchedulerService(
                provider.GetRequiredService<CalendarService>(),
                provider.GetService<IRemoteConversationService>(),
                provider.GetRequiredService<InboxService>()));

        services.AddSingleton<IAutomatonControlService, HeadlessAutomatonControlService>();
        services.AddSingleton<IRemoteCommandHandler>(provider =>
            new DefaultRemoteCommandHandler(
                provider.GetRequiredService<DeviceIdentityService>(),
                provider.GetRequiredService<DeviceTopologyService>(),
                provider.GetRequiredService<IAutomatonControlService>(),
                provider.GetService<IRemoteConversationService>(),
                Environment.CurrentDirectory));

        services.AddSingleton<RemoteSessionService>();
        services.AddSingleton<ScreenViewService>();
        services.AddSingleton<SlaveConnectionService>();

        services.AddSingleton<IToolRegistry, ToolRegistry>();
        services.AddSingleton<BackgroundProcessManager>();

        // UI and WebView tools are left out: this process has no interactive surface and
        // no browser stack. That is a real difference from the desktop's tool set, and a
        // deliberate one - see AutomatonToolsetOptions.
        services.AddAutomatonTools(new AutomatonToolsetOptions
        {
            IncludeUiTools = false,
            IncludeWebViewTools = false
        });

        services.AddSingleton<IProviderFactory, ProviderFactory>();
        services.AddSingleton<IAIProvider>(provider =>
        {
            var providerFactory = provider.GetRequiredService<IProviderFactory>();
            var config = provider.GetRequiredService<AppConfig>();
            var llm = provider.GetRequiredService<LlmConfig>();
            var providerId = string.IsNullOrWhiteSpace(llm.Provider) ? config.DefaultProvider : llm.Provider;

            if (!config.Providers.TryGetValue(providerId, out var providerConfig))
            {
                throw new InvalidOperationException($"Provider '{providerId}' is not configured.");
            }

            return providerFactory.CreateProvider(providerId, providerConfig);
        });
        services.AddSingleton<ConversationTurnProcessor>();

        AutomatonDebug.Log("HeadlessHost.ConfigureServices: Exit");
    }

    /// <summary>
    /// Registers the tools, connects to the master, and blocks until cancelled. Returns
    /// only when the host is shutting down; the expected end of life is a kill, not this.
    /// </summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        AutomatonDebug.Log("HeadlessHost.RunAsync: Entry");

        var toolRegistry = _serviceProvider.GetRequiredService<IToolRegistry>();
        var tools = _serviceProvider.GetServices<ITool>();
        var registered = 0;
        foreach (var tool in tools)
        {
            await toolRegistry.RegisterAsync(tool).ConfigureAwait(false);
            registered++;
        }
        AutomatonDebug.Log($"HeadlessHost.RunAsync: registered {registered} tool(s)");
        Console.WriteLine($"Registered {registered} tools.");

        // Conversations are looked up by state id, and the search index backs that lookup.
        // No search indexing here. The index lives in search.db and is written by the one
        // process that holds the indexer lock; a host only reads it, and opens it read-only the
        // first time a tool searches. See SEARCH.md.
        //
        // Semantic search is configured though, because `remember` runs in this process and
        // finding a conversation by meaning is worth most exactly here. Reading vectors needs
        // nothing the host does not already have: the query is embedded on loopback and the
        // distance is computed in managed code over the read-only file.
        ConversationSearchService.ConfigureSemanticSearch(SemanticSearchSetup.TryCreateClient());

        // Program forces the role override to Slave before we get here, so this is only
        // read to report the target the connection will actually use.
        var config = _serviceProvider.GetRequiredService<ConnectionConfigService>().LoadOrCreate();

        // A host with no output is very hard to operate: "did it connect?" is the first
        // question anyone asks, and the answer would otherwise only be in the debug log.
        var status = _serviceProvider.GetRequiredService<ConnectionRuntimeStatusService>();
        status.StatusChanged += (_, _) =>
        {
            var current = status.Current;
            Console.WriteLine($"[connection] {current.State}: {current.Message}");
        };

        var slave = _serviceProvider.GetRequiredService<SlaveConnectionService>();
        slave.Start();
        Console.WriteLine($"Connecting to master at {config.Slave?.Server}:{config.Slave?.Port}...");
        AutomatonDebug.Log($"HeadlessHost.RunAsync: slave connection started, target {config.Slave?.Server}:{config.Slave?.Port}");

        _serviceProvider.GetRequiredService<CalendarSchedulerService>().Start();

        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            AutomatonDebug.Log("HeadlessHost.RunAsync: shutdown requested");
        }
        finally
        {
            await slave.StopAsync().ConfigureAwait(false);
        }

        AutomatonDebug.Log("HeadlessHost.RunAsync: Exit");
    }

    public async ValueTask DisposeAsync()
    {
        AutomatonDebug.Log("HeadlessHost.DisposeAsync: Entry");
        await _serviceProvider.DisposeAsync().ConfigureAwait(false);
        AutomatonDebug.Log("HeadlessHost.DisposeAsync: Exit");
    }
}
