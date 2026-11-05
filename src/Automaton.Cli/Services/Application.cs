using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Automaton.AI.Services;
using Automaton.AI.Interfaces;
using Automaton.Cli.Pages;
using Automaton.Cli.Shell;

using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Services.Search;
using Automaton.Tools.Services;
using Automaton.Tools.DependencyInjection;
using Automaton.Tools.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Debug = Automaton.Core.Services.AutomatonDebug;

namespace Automaton.Cli.Services;

public partial class Application : IAsyncDisposable
{
    private readonly ServiceProvider _serviceProvider;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly CliSocketSendQueue _socketQueue = new();
    private readonly CliHostedWork _hostedWork;
    private readonly CliTurnCoordinator _turns = new();
    private CancellationToken _runtimeToken;
    private CalendarSchedulerService? _scheduler;
    private Action<string, bool>? _calendarRunningHandler;
    private SearchIndexer? _ownedSearchIndexer;
    private CliEmbeddingClient? _ownedEmbeddings;
    private IDisposable? _semanticBinding;
    private CliMcpHost? _mcpHost;
    private CliProcessHost? _processHost;
    private IReadOnlyList<string> _startupMcpServers = [];
    private CliDeviceCommand? _peerStartup;
    private readonly object _disposeLock = new();
    private Task? _disposeTask;
    private readonly AppConfig _appConfig;
    private readonly LlmConfig _llmConfig;
    private readonly ConfigService _configService;
    private readonly ConversationCompressionSettings _compressionSettings;
    private readonly bool _configExistedAtStartup;
    private readonly ILogger<Application> _logger;
    private ConversationCompressionMode _compressionMode = ConversationCompressionMode.Summary;
    private bool _pendingProviderReload;
    private const int MaxToolRoundTripsPerUserMessage = 80;
    private string SystemPrompt => GetSystemPrompt();
    private CliConversationPersistence? _persistenceService;
    private CliTurnCheckpoint? _turnCheckpoint;

    // Per-conversation model/effort (Phase 2): the active reasoning-effort level
    // (null = provider default) and the labels shown in the chat header.
    private string? _reasoningEffort;
    private string? _modelSelectionNotice;
    private int? EffectiveOutputTokens => _appConfig.Providers.TryGetValue(_llmConfig.Provider, out var provider)
        ? provider.MaxOutputTokens ?? _llmConfig.MaxTokens : _llmConfig.MaxTokens;
    private ConversationCompressionSettings ActiveCompressionSettings => new()
    {
        ContextLimitTokens = _appConfig.Providers.TryGetValue(_llmConfig.Provider, out var provider)
            ? provider.MaxContextTokens ?? _llmConfig.ContextLimitTokens : _llmConfig.ContextLimitTokens,
        RecentMessagesToKeep = _llmConfig.RecentMessagesToKeep,
        SummaryMaxCharacters = _llmConfig.SummaryMaxCharacters
    };
    private string _currentThreadLabel = string.Empty;
    private string _currentProjectLabel = string.Empty;

    // Connection-related services for slash commands
    private ConnectionConfigService? _connectionConfigService;
    private ConnectionRuntimeStatusService? _connectionRuntimeStatusService;
    private DeviceTopologyService? _deviceTopologyService;
    private RemoteSessionService? _remoteSessionService;
    private CliRemoteInteractionBridge? _remoteInteractions;
    private CliInboxBridge? _inboxBridge;
    private CliProviderShareImport? _providerShareImport;
    private CliRemoteConversationClient? _remoteConversations;
    private Timer? _remoteRefreshTimer;
    private int _remoteRefreshPending;
    private DeviceIdentityService? _deviceIdentityService;
    private IConnectionRuntimeCoordinator? _connectionCoordinator;

    // Active remote conversation (a chat thread living on a connected peer device).
    // While set, user turns route to RemoteSessionService.QueryStreamingAsync for the
    // selected device instead of the local LLM loop. Cleared when the user switches
    // to a local thread or a 1:1 remote session.
    private sealed record ActiveRemoteConversation(
        string DeviceId,
        string DeviceName,
        string StateId,
        string DisplayName,
        string WorkingDirectory,
        Guid BindingId,
        RemoteConversationTranscript Transcript);

    private ActiveRemoteConversation? _activeRemoteConversation;
    private (string DeviceId, string DeviceName)? _activeRemoteSession;

    private static string GetSystemPrompt()
    {
        var osDetails = OSUtility.GetOSDetails();
        var osGuidance = OSUtility.GetOSGuidance();
        var osPathExamples = OSUtility.GetOSPathExamples();
        
        return "You are a helpful AI assistant. You can use tools to read, write, and modify files, execute shell commands, ask questions, and build small runtime UI widgets for the current terminal session. Work step by step to help the user. " +
               "For potentially blocking shell or PowerShell commands, prefer launching them with background=true and then monitor them with process_wait, process_status, and process_cancel instead of waiting synchronously. " +
               "When using the read tool on any non-trivial or unknown-size file, prefer small chunked reads and continue with offset and limit instead of trying to load the whole file at once. " +
               "For file modifications, prefer the least brittle editing tool that fits the job: use csharp_ast_edit for C# declarations, and before any patch-style edit with apply_unified_diff you must call get_second_opinion first and incorporate that review into the patch plan. Use apply_unified_diff for patch-style edits with stable context, anchor_edit for region replacement between unique anchors, and exact edit only when you can match the target text precisely. " +
               "Keep each single response, including tool-call arguments, within this model's configured output budget. If a file body or edit would be large, split it into smaller writes or edits instead of emitting one huge payload. " +
               "After every tool result, continue the interaction deliberately: either call the next tool you need or send the user a normal assistant reply that explains what happened and what you are doing next. Do not stop silently after a tool call, and do not treat raw tool output as your final answer unless you also respond to the user in plain language. " +
               "If multiple enabled LLM providers are configured use the second opinion tool before applying any changes to the code when an independent cross-check would help. " +
               "If the leading system message contains a [Compressed shorthand context] block, treat it as authoritative compact memory for older turns and read its tags literally. " +
               "If a user message begins with [AUTOMATION], it was injected by the automaton scheduler rather than typed by the human user. Treat it as an autonomous continuation request, while keeping the human informed through normal responses and tool use. " +
               "When creating or updating goals, every goal must have a workingFolder. If the user has not provided one, or an existing goal is missing one, ask the user for the working folder and wait. Never guess or silently default it. " +
               "Use webfetch or download when outside references, API docs, or external files would materially improve accuracy, but do not treat a documentation pass as a prerequisite for using tools or editing code." +
               $"\n\n[OS Detection]\n{osDetails}\n\n{osGuidance}\n\n{osPathExamples}";
    }
    public Application() : this(null) { }

    internal Application(AppConfig? configuration)
    {
        _hostedWork = new CliHostedWork(_shutdown.Token, _socketQueue);
        _configService = new ConfigService();
        _configExistedAtStartup = File.Exists(_configService.GetCachedConfigPath());
        _appConfig = configuration ?? _configService.LoadOrCreateConfig();
        _llmConfig = _appConfig.Llm;
        _compressionSettings = new ConversationCompressionSettings
        {
            ContextLimitTokens = _llmConfig.ContextLimitTokens,
            RecentMessagesToKeep = _llmConfig.RecentMessagesToKeep,
            SummaryMaxCharacters = _llmConfig.SummaryMaxCharacters
        };

        _persistenceService = new CliConversationPersistence();
        _workerReports = new CliWorkerReports(ConfigDatabase.Instance);

        // Initialize connection-related services
        _connectionConfigService = new ConnectionConfigService();
        _connectionRuntimeStatusService = new ConnectionRuntimeStatusService();
        _deviceTopologyService = new DeviceTopologyService();

        var savedSyslogConfig = ConfigDatabase.Instance.GetSyslogSettings();
        if (savedSyslogConfig != null)
        {
            AutomatonDebug.Initialize(savedSyslogConfig);
        }

        var services = new ServiceCollection();
        ConfigureServices(services);
        _serviceProvider = services.BuildServiceProvider();

        // Get logger from service provider
        _logger = _serviceProvider.GetRequiredService<ILogger<Application>>();
        _deviceIdentityService = _serviceProvider.GetService<DeviceIdentityService>();
    }

    private void ConfigureServices(IServiceCollection services)
    {
        services.AddLogging(builder => builder.AddConsole());
        services.AddSingleton(_appConfig);
        services.AddSingleton(_llmConfig);
        services.AddSingleton(_compressionSettings);
        services.AddSingleton<IConfigService>(_configService);
        services.AddSingleton<IHostedWork>(_hostedWork);
        services.AddSingleton<IConnectionSendQueue>(_socketQueue);
        services.AddSingleton<DeviceIdentityService>();
        // These instances are also held by Application and passed into AppShell.
        // Register those exact objects so the connection coordinator, remote
        // sessions, tree and Devices page all observe one shared state graph.
        services.AddSingleton(_connectionConfigService!);
        services.AddSingleton(_connectionRuntimeStatusService!);
        services.AddSingleton(_deviceTopologyService!);
        services.AddSingleton<IRemoteConversationService>(provider =>
        {
            try
            {
                return new CliBudgetedConversationService(ActivatorUtilities.CreateInstance<Automaton.AI.Services.RemoteConversationService>(provider,
                    (Func<ToolContext, Dictionary<string, JsonSchema>, Dictionary<string, JsonSchema>>)HostedWorkerSchemas,
                    (Func<ToolContext, HostedConversationTurnBinding, IDisposable?>)BindHostedWorkerTurn), _shutdown.Token, _hostedWork);
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogWarning($"[RemoteConversationService] Disabled: {ex.Message}");
                return null!;
            }
        });
        services.AddSingleton<CalendarSchedulerService>(provider =>
            new CalendarSchedulerService(
                provider.GetRequiredService<CalendarService>(),
                provider.GetService<IRemoteConversationService>(),
                provider.GetRequiredService<InboxService>(),
                _hostedWork));
        services.AddSingleton<IRemoteCommandHandler>(provider =>
            new DefaultRemoteCommandHandler(
                provider.GetRequiredService<DeviceIdentityService>(),
                provider.GetRequiredService<DeviceTopologyService>(),
                provider.GetRequiredService<IAutomatonControlService>(),
                provider.GetService<IRemoteConversationService>(),
                Environment.CurrentDirectory));

        services.AddSingleton<TerminalGuiRuntimeUiService>();
        services.AddSingleton<IRuntimeUiService>(provider => provider.GetRequiredService<TerminalGuiRuntimeUiService>());
        services.AddSingleton<IAutomatonControlService, AutomatonLoopService>();
        services.AddSingleton<RemoteSessionService>();
        services.AddSingleton<ScreenViewService>();
        services.AddSingleton<ISlaveCertificatePolicy, CliRelayCertificatePolicy>();
        services.AddSingleton<IConnectionTopologyPolicy, CliTopologyPolicy>();
        services.AddSingleton<SlaveConnectionService>();
        services.AddSingleton<IMasterCertificateService, CliMasterCertificateService>();
        services.AddSingleton<CliMasterServerService>();
        services.AddSingleton<IConnectionRuntimeCoordinator, CliConnectionRuntimeCoordinator>();
        services.AddSingleton<IToolRegistry>(_ => new CliToolRegistry(_shutdown.Token, _hostedWork));
        services.AddSingleton<BackgroundProcessManager>();
        services.AddSingleton(provider => _processHost = new CliProcessHost(_shutdown.Token));
        services.AddSingleton<CliBackgroundProcesses>();
        services.AddSingleton<CalendarService>();
        services.AddSingleton<InboxService>();
        CliToolCatalog.Register(services, () => new CliWorkerTool(
            () => _workers ?? throw new InvalidOperationException("The CLI worker host is not ready."), WorkerOwner, CaptureWorkerParent));

        // WebView tools (using Carbonyl/Chrome headless)
        services.AddSingleton(provider => new CarbonylWebViewService(provider.GetRequiredService<CliProcessHost>()));
        services.AddSingleton<IRuntimeWebViewService>(provider => provider.GetRequiredService<CarbonylWebViewService>());
        services.AddSingleton(provider => new CliOwnedProviderFactory(provider.GetRequiredService<ILoggerFactory>(), _shutdown.Token));
        services.AddSingleton<IProviderFactory>(provider => new CliBudgetedProviderFactory(provider.GetRequiredService<CliOwnedProviderFactory>()));
        services.AddSingleton<Automaton.AI.Interfaces.IAIProvider>(provider =>
        {
            var providerFactory = provider.GetRequiredService<Automaton.AI.Interfaces.IProviderFactory>();
            var config = provider.GetRequiredService<AppConfig>();
            var llm = provider.GetRequiredService<LlmConfig>();
            if (RequiresProviderSetup(config)) return new CliUnconfiguredProvider("Configure an enabled provider before running scheduled work.");
            var selected = CliModelSelection.Resolve(config, null, null, null);
            return providerFactory.CreateProvider(selected.ProviderKey, selected.Provider);
        });
        services.AddSingleton<Automaton.AI.Services.ConversationTurnProcessor>();

        services.AddSingleton(this);
    }

    public async Task RunAsync(string[] args, object? options = null)
    {
        _peerStartup = (options as CliCommandLine)?.Devices is { Interactive: true } peer ? peer : null;
        if (_peerStartup == null) _workerReports.RecoverInterruptedClaims();
        else
        {
            var settings = CliDeviceConnection.Read();
            if (settings.Mode != ConnectionMode.Slave || settings.Endpoint == null || string.IsNullOrWhiteSpace(settings.SharedKey))
                throw new ArgumentException("Interactive device connect requires a configured Slave relay and pairing key. No local chat was opened.");
            _serviceProvider.GetRequiredService<SlaveConnectionService>().ConfigureClientPolicy(new CliPeerClientPolicy(
                _peerStartup.DeviceId!, _serviceProvider.GetRequiredService<DeviceIdentityService>().LoadOrCreate().DeviceId));
        }
        if (options is CliCommandLine startup)
        {
            CliReadOnlyPolicy.ValidateOptions(startup);
            _readOnlyTools = startup.ReadOnly;
            _startupMcpServers = startup.McpServers;
            var workspace = new CliWorkspaceService();
            CliChat? target = startup.Resume != null ? workspace.ResolveChat(startup.Resume)
                : startup.Project != null ? await workspace.CreateChatAsync(startup.Project, startup.Name, _shutdown.Token) : null;
            if (target != null)
            {
                _persistenceService = new CliConversationPersistence(target.StateId, target.ProjectId);
                _currentThreadLabel = target.Name;
                _currentProjectLabel = target.ProjectName ?? string.Empty;
            }
        }
        // Before the connection starts, so a provider shared from another device is
        // imported into configcli.db and the live settings even during startup.
        _providerShareImport = new CliProviderShareImport(
            _serviceProvider.GetRequiredService<RemoteSessionService>(), _configService, _appConfig);

        // Apply connection configuration (starts Master or Slave mode based on config)
        _connectionCoordinator = _serviceProvider.GetRequiredService<IConnectionRuntimeCoordinator>();
        await _connectionCoordinator.ApplyCurrentConfigAsync(_shutdown.Token);

        var runtimeUiService = _serviceProvider.GetRequiredService<TerminalGuiRuntimeUiService>();
        using var shell = new AppShell(_peerStartup?.DeviceId);
        shell.ConfigurePageRefreshHost(_hostedWork);
        var chatConsole = shell.Chat;
        if (_peerStartup != null) chatConsole.SetPeerSelectionRequired(true);
        runtimeUiService.Attach(chatConsole);
        _providerShareImport.AttachNotifier(chatConsole.AddSystemMessage);

        // Phase 4: the shell renders with the configured theme (AppConfig.Theme),
        // applied when the TUI initializes.
        shell.SetTheme(_appConfig.Theme);

        try
        {
            await shell.RunAsync(token => RunConversationLoopAsync(shell, chatConsole, token), _shutdown.Token);
        }
        finally
        {
            runtimeUiService.Detach(chatConsole);
        }
    }

    internal async Task<CliRunResult> RunBatchAsync(CliCommandLine options, string prompt,
        CliRunOutput output, string stateId, CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token, output.BrokenPipeToken);
        stop.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));
        try
        {
            var result = await RunBatchCoreAsync(options, prompt, output, stateId, stop.Token);
            if (stop.IsCancellationRequested && !cancellationToken.IsCancellationRequested && !_shutdown.IsCancellationRequested && !output.BrokenPipeToken.IsCancellationRequested)
                return result with { Status = "timeout", ExitCode = 124, Error = "Execution timeout reached, including MCP startup." };
            return result;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested && !cancellationToken.IsCancellationRequested && !_shutdown.IsCancellationRequested && !output.BrokenPipeToken.IsCancellationRequested)
        { return new(stateId, "timeout", 124, Error: "Execution timeout reached, including MCP startup."); }
    }

    private async Task<CliRunResult> RunBatchCoreAsync(CliCommandLine options, string prompt,
        CliRunOutput output, string stateId, CancellationToken cancellationToken)
    {
        CliReadOnlyPolicy.ValidateOptions(options);
        if (options.Resume != null) stateId = new CliWorkspaceService().ResolveChat(options.Resume).StateId;
        var persistence = new CliConversationPersistence(stateId);
        var saved = await persistence.LoadStateAsync();
        if (options.Resume != null && saved == null) throw new ArgumentException($"Saved chat '{stateId}' was not found.");
        var location = CliConversationLocation.Resolve(ConfigDatabase.Instance, saved, options.Cwd ?? Environment.CurrentDirectory);
        if (options.Resume != null && options.Cwd != null && !string.Equals(options.Cwd, location.Directory,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new ArgumentException("--resume uses the saved working folder; omit --cwd or supply that same folder.");
        options = options with { Cwd = location.Directory };
        var config = System.Text.Json.JsonSerializer.Deserialize<AppConfig>(System.Text.Json.JsonSerializer.Serialize(_appConfig))!;
        var selection = ConversationModelResolver.Resolve(config, options.Provider ?? saved?.SelectedProviderKey,
            options.Model ?? saved?.SelectedModelId);
        if (options.Provider != null && selection.Substituted) throw new ArgumentException(selection.SubstitutionReason);
        if (!selection.ProviderConfig.Enabled || selection.ModelId == ConversationModelResolver.UnknownModelId)
            throw new ArgumentException("Configure an enabled provider and model in the interactive Providers page before running batch commands.");
        if (options.Model != null && options.Provider == null && saved?.SelectedProviderKey == null)
            selection = ConversationModelResolver.Resolve(config, selection.ProviderKey, options.Model);
        var effort = options.Effort ?? saved?.ReasoningEffort;
        if (effort != null && !ReasoningEffortSettings.LevelsFor(selection.ProviderConfig).Contains(effort))
            throw new ArgumentException($"Reasoning effort '{effort}' is not supported by provider '{selection.ProviderKey}'.");
        if (options.MaxTokens > selection.ProviderConfig.MaxOutputTokens)
            throw new ArgumentException($"--max-tokens exceeds this provider's configured output cap ({selection.ProviderConfig.MaxOutputTokens}).");
        config.Llm.Provider = selection.ProviderKey;
        config.Llm.Model = selection.ModelId;
        config.Llm.MaxTokens = options.MaxTokens ?? selection.ProviderConfig.MaxOutputTokens ?? config.Llm.MaxTokens;
        config.Llm.Temperature = options.Temperature ?? config.Llm.Temperature;
        var provider = _serviceProvider.GetRequiredService<IProviderFactory>().CreateProvider(selection.ProviderKey,
            ReasoningEffortSettings.ApplyTo(selection.ProviderConfig, effort));
        var registry = _serviceProvider.GetRequiredService<IToolRegistry>();
        foreach (var tool in _serviceProvider.GetServices<ITool>()) await registry.RegisterAsync(tool);
        if (options.McpServers.Count > 0)
        {
            _mcpHost = new CliMcpHost(registry);
            var mcp = new CliMcpConfiguration(_configService);
            var servers = options.McpServers.Select(mcp.Resolve).ToList();
            try
            {
                foreach (var server in servers)
                {
                    var status = await _mcpHost.ConnectAsync(server, cancellationToken);
                    output.Event(stateId, "mcp-status", status);
                }
            }
            catch (TimeoutException ex) { return new(stateId, "timeout", 124, Error: ex.Message); }
            catch (InvalidDataException ex) { return new(stateId, "configuration-error", 2, Error: ex.Message); }
            catch (InvalidOperationException ex) { return new(stateId, "unavailable", 5, Error: ex.Message); }
        }
        var known = (await registry.GetToolIdsAsync()).ToHashSet(StringComparer.Ordinal);
        foreach (var tool in options.AllowedTools)
            if (!known.Contains(tool)) throw new ArgumentException($"Unknown tool '{tool}'.");
        return await new CliBatchRunner(provider, registry, config, SystemPrompt)
            .RunAsync(options, prompt, persistence, saved, output, cancellationToken);
    }

    private async Task RunConversationLoopAsync(AppShell shell, ChatPage chatConsole, CancellationToken applicationToken)
    {
        _runtimeToken = applicationToken;
        applicationToken.ThrowIfCancellationRequested();
        ConfigurePermissionPolicy(chatConsole);
        var toolRegistry = _serviceProvider.GetRequiredService<IToolRegistry>();
        var automatonControlService = _serviceProvider.GetRequiredService<IAutomatonControlService>();

        // Initialize connection-related services from ServiceProvider
        _remoteSessionService = _serviceProvider.GetRequiredService<RemoteSessionService>();
        _remoteInteractions = new CliRemoteInteractionBridge(
            _serviceProvider.GetRequiredService<DeviceIdentityService>().LoadOrCreate().DeviceId,
            (request, token) => chatConsole.RequestPermissionAsync(request, token, allowAutoApproval: false),
            (request, token) => chatConsole.RequestQuestionAsync(request, token),
            _remoteSessionService.SendRemotePermissionResponse,
            _remoteSessionService.SendRemoteQuestionResponse);
        _remoteSessionService.OutboundMessageCreated += _remoteInteractions.OnOutbound;
        _remoteConversations = new CliRemoteConversationClient(_remoteSessionService, _remoteInteractions);
        _serviceProvider.GetRequiredService<CliMasterServerService>().LocalEnvelopeReceived += _remoteInteractions.OnInbound;
        _serviceProvider.GetRequiredService<SlaveConnectionService>().EnvelopeReceived += _remoteInteractions.OnInbound;
        _inboxBridge = new CliInboxBridge(_remoteSessionService, new CliInboxOrigins());
        _serviceProvider.GetRequiredService<CliMasterServerService>().LocalEnvelopeReceived += _inboxBridge.OnInbound;
        _serviceProvider.GetRequiredService<SlaveConnectionService>().EnvelopeReceived += _inboxBridge.OnInbound;
        _connectionCoordinator = _serviceProvider.GetRequiredService<IConnectionRuntimeCoordinator>();
        _connectionConfigService = _serviceProvider.GetRequiredService<ConnectionConfigService>();
        _connectionRuntimeStatusService = _serviceProvider.GetRequiredService<ConnectionRuntimeStatusService>();
        _deviceTopologyService = _serviceProvider.GetRequiredService<DeviceTopologyService>();

        if (_peerStartup == null) InitializeSearchIndex(chatConsole);

        ConversationSearchService.Initialize();
        
        var tools = _serviceProvider.GetServices<ITool>();
        foreach (var tool in tools)
        {
            await toolRegistry.RegisterAsync(tool);
        }

        // Start the calendar watch scheduler now that tools are registered, so headless
        // watch checks have the full tool set available.
        _scheduler = _serviceProvider.GetRequiredService<CalendarSchedulerService>();

        if (_peerStartup == null && (!_configExistedAtStartup || RequiresProviderSetup(_appConfig)))
        {
            // Phase 3: provider setup is a page now, not a modal dialog. The shell
            // navigates to it; this method awaits the Save/Use-Current close.
            await OpenProviderSettingsAsync(shell, chatConsole, isInitialSetup: true);
        }
        if (_peerStartup == null && !RequiresProviderSetup(_appConfig)) _scheduler.Start();

        Debug.Log("[RunConversationLoop] Starting conversation loop");

        // Try to load saved conversation state
        Debug.Log($"[RunConversationLoop] Loading saved state...");
        var savedState = _peerStartup == null ? await _persistenceService!.LoadStateAsync() : null;
        chatConsole.RestoreLocalPermissionMode(savedState?.FullPermissionMode ?? false);
        if (_persistenceService?.RecoveryNotice != null) chatConsole.AddSystemMessage(_persistenceService.RecoveryNotice);
        var location = CliConversationLocation.Resolve(ConfigDatabase.Instance, savedState, Environment.CurrentDirectory);
        chatConsole.SetAttachmentFolder(location.Directory);

        // Restore the conversation's own model + effort (if any), recreating the
        // provider so the restored thread talks to the right backend.
        IAIProvider aiProvider;
        try { aiProvider = _peerStartup != null ? new CliUnconfiguredProvider("Select a chat on the connected peer.") : ApplyConversationModelAndEffort(savedState, null); }
        catch (InvalidOperationException ex) when (RequiresProviderSetup(_appConfig))
        {
            aiProvider = new CliUnconfiguredProvider(ex.Message);
            chatConsole.AddErrorMessage(ex.Message);
        }
        if (_modelSelectionNotice != null) chatConsole.AddSystemMessage(_modelSelectionNotice);

        if (savedState != null && savedState.Messages.Count > 0)
        {
            chatConsole.AddSystemMessage($"💬 Restored conversation from {savedState.LastSavedAt:MMMM dd, yyyy HH:mm}");
            chatConsole.AddSystemMessage($"  Session: {savedState.SessionId[..Math.Min(8, savedState.SessionId.Length)]}... | Messages: {savedState.Messages.Count}");
            
            // Display restored messages to the user
            DisplayRestoredMessages(chatConsole, savedState);
            
            _compressionMode = ConversationCompressionMode.Summary;
        }
        else
        {
            chatConsole.AddSystemMessage(_peerStartup == null ? "💬 Starting fresh conversation" : "Connecting to the selected peer. Choose one of its chats in the tree; local chat execution is unavailable in this session.");
        }

        var context = new ToolContext
        {
            SessionId = string.IsNullOrWhiteSpace(savedState?.SessionId) ? Guid.NewGuid().ToString() : savedState.SessionId,
            MessageId = Guid.NewGuid().ToString(),
            Agent = "chat",
            Directory = location.Directory,
            Worktree = location.Worktree,
            ProjectId = location.ProjectId,
            ProjectName = location.ProjectName,
            ProjectPath = location.ProjectPath,
            ConversationStateId = _persistenceService!.StateId,
            CancellationToken = applicationToken,
            UIMessageCallback = message => ForwardUiMessage(chatConsole, message),
            Messages = savedState?.Messages ?? new List<Core.Interfaces.Message>()
        };
        if (_peerStartup == null) _workerReports.ResumeDeferred(new(context.ConversationStateId, context.ProjectId));
        else { ClearLocalOwnership(context); chatConsole.SetPeerSelectionRequired(true); }
        _mcpHost = new CliMcpHost(toolRegistry);
        ConfigureMcpPage(shell);
        shell.Capabilities.Configure(() => _appConfig, toolRegistry, () => _mcpHost?.Statuses() ?? [], () => _readOnlyTools);
        var mcpConfiguration = new CliMcpConfiguration(_configService, _appConfig);
        var selectedMcp = _startupMcpServers.Select(mcpConfiguration.Resolve).ToList();
        foreach (var server in selectedMcp)
        {
            try { await _mcpHost.ConnectAsync(server, applicationToken); chatConsole.AddSystemMessage($"MCP server '{server.Name}' connected."); }
            catch (OperationCanceledException) when (applicationToken.IsCancellationRequested) { throw; }
            catch (Exception ex) { chatConsole.AddErrorMessage($"MCP '{server.Name}': {ex.Message}"); }
        }
        context.AskPermissionWithCancellationCallback = async (request, token) =>
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, token, _shutdown.Token);
            var detail = request.Permission + (request.Patterns.Count == 0 ? string.Empty : "\n" + string.Join("\n", request.Patterns));
            var granted = await chatConsole.RequestPermissionAsync(detail, lifetime.Token);
            if (!granted)
            {
                throw new UnauthorizedAccessException($"Permission denied for {request.Permission}");
            }
        };
        context.AskPermissionCallback = request => context.AskPermissionWithCancellationCallback(request, context.CancellationToken);
        context.AskQuestionWithCancellationCallback = async (request, token) =>
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, token, _shutdown.Token);
            return await chatConsole.RequestQuestionAsync(request, lifetime.Token);
        };
        context.AskQuestionCallback = request => context.AskQuestionWithCancellationCallback(request, context.CancellationToken);
        ConfigurePermissionPersistence(chatConsole, context);
        ConfigureWorkers(chatConsole, context, toolRegistry);
        ConfigureWorkerPage(shell);
        if (_peerStartup == null) ConfigureInactiveReports(shell, context, toolRegistry);
        ConfigureReadOnlyTools(shell);
        ConfigureChangeReview(shell, context);

        // If no saved state, add system prompt
        if (savedState == null || savedState.Messages.Count == 0)
        {
            ResetConversationContext(context);
        }
        chatConsole.SetCompressionMode(_compressionMode);
        UpdateContextUsageIndicator(chatConsole, context);
        chatConsole.SetAutomationEnabled(automatonControlService.GetStatus().IsRunning);
        chatConsole.SetAutomationToggleHandler(async () =>
        {
            if (_peerStartup != null || _activeRemoteConversation != null || _activeRemoteSession != null)
            {
                chatConsole.AddSystemMessage("Select a local chat before enabling local automation.");
                return;
            }
            var status = automatonControlService.GetStatus();
            AutomatonControlResult result = status.IsRunning
                ? await automatonControlService.StopAsync()
                : await automatonControlService.StartAsync(context);

            chatConsole.SetAutomationEnabled(result.Status.IsRunning);
            chatConsole.AddSystemMessage(result.Message);
            chatConsole.WakeInputLoop();
        });
        chatConsole.SetCompressionModeToggleHandler(() =>
        {
            _compressionMode = _compressionMode == ConversationCompressionMode.Summary
                ? ConversationCompressionMode.Shorthand
                : ConversationCompressionMode.Summary;

            chatConsole.SetCompressionMode(_compressionMode);
            chatConsole.AddSystemMessage($"Context compaction mode: {ContextCompressor.GetDisplayName(_compressionMode)}.");
            chatConsole.WakeInputLoop();
            return Task.CompletedTask;
        });
        chatConsole.SetSettingsHandler(() =>
        {
            // The Settings page replaced the modal dialog: navigate to it. Saves
            // are applied by the page's handler (see shell.Settings.Configure).
            shell.Navigate("settings");
            return Task.CompletedTask;
        });
        // The persistent left-hand tree pane activates nodes directly; route them
        // through the same switch logic the modal projects dialog used to.
        shell.SetProjectsTreeHandler(async (selection, token) =>
        {
            await RunConversationSwitchAsync(chatConsole, async () =>
            {
                aiProvider = await ApplyProjectsSelectionAsync(shell, chatConsole, context, aiProvider, selection, token);
            }, propagateFailure: true, cancellationToken: token);
        }, _hostedWork);

        // Phase 3: connecting to a device from the Devices page (press 'c') switches
        // the chat to that remote session and returns to the chat page.
        shell.SetDevicesConnectHandler((deviceId, deviceName) =>
        {
            if (_peerStartup != null)
            {
                try { RequireSelectedPeer(deviceId); shell.RevealPeer(deviceId); }
                catch (InvalidOperationException ex) { chatConsole.AddErrorMessage(ex.Message); }
                return;
            }
            _hostedWork.TryRun("CLI device switch", token => Task.Run(async () =>
            {
                token.ThrowIfCancellationRequested();
                await RunConversationSwitchAsync(chatConsole, async () =>
                {
                    aiProvider = await SwitchToRemoteSessionAsync(chatConsole, context, aiProvider, deviceId, deviceName);
                    shell.Navigate("chat");
                });
            }));
        });

        shell.AttachTreeServices(_remoteSessionService, _deviceTopologyService, _peerStartup?.DeviceId);
        shell.AttachRemoteEvents(_remoteSessionService, _deviceTopologyService);

        // Phase 3: wire the shell pages' data sources (Inbox / Goals / Devices / Settings).
        shell.AttachPageServices(
            _serviceProvider.GetRequiredService<InboxService>(),
            _serviceProvider.GetRequiredService<CalendarService>(),
            _deviceTopologyService,
            _connectionRuntimeStatusService);

        // Coalesce owner updates into a fresh correlated read while the chat is idle.
        if (_remoteSessionService != null)
        {
            _remoteSessionService.ConversationUpdatedReceived += OnRemoteConversationUpdated;
            _remoteRefreshTimer = new Timer(_ => _hostedWork.TryRun("CLI remote refresh wake", token =>
            {
                token.ThrowIfCancellationRequested(); chatConsole.WakeInputLoop(); return Task.CompletedTask;
            }), null, Timeout.Infinite, Timeout.Infinite);
        }

        // Phase 3: the Settings page loads fresh config on every open and applies
        // saved results through this handler (no modal dialog anymore).
        shell.Settings.Configure(
            () => BuildSettingsSnapshot(),
            async result =>
            {
                if (!await _turns.TryActivateAsync(async () =>
                {
                    var providerChanged = await ApplySettingsResultAsync(chatConsole, result, shell);
                    if (providerChanged)
                    {
                        _pendingProviderReload = true;
                        chatConsole.WakeInputLoop();
                    }
                }, applicationToken))
                {
                    throw new InvalidOperationException("Stop the current turn and wait before saving settings.");
                }
            });

        // Phase 2: model picker (m) — list the configured providers/models and
        // switch the active backend on selection.
        UpdateModelChoices(chatConsole);

        // A provider shared from another device lands in the live settings on the relay
        // thread; the picker and Models page keep their own copies, so rebuild both.
        if (_providerShareImport != null)
        {
            _providerShareImport.ProvidersChanged += providerKey =>
            {
                AutomatonDebug.Log($"[CLI_PROVIDER_SHARE] ProvidersChanged: entry provider={providerKey} peerStartup={_peerStartup != null} remoteChat={_activeRemoteConversation != null} remoteSession={_activeRemoteSession != null}");
                shell.Models.Refresh();
                if (_peerStartup != null || _activeRemoteConversation != null || _activeRemoteSession != null)
                {
                    // The picker lists the peer's models here; returning to a local chat rebuilds it.
                    AutomatonDebug.Log("[CLI_PROVIDER_SHARE] ProvidersChanged: exit, peer chat open, local picker rebuilt when a local chat loads");
                    return;
                }

                UpdateModelChoices(chatConsole);
                if (RequiresProviderSetup(_appConfig) == false && aiProvider is CliUnconfiguredProvider)
                {
                    // The first usable provider: build it before the next local turn.
                    _pendingProviderReload = true;
                    AutomatonDebug.Log("[CLI_PROVIDER_SHARE] ProvidersChanged: no provider was configured, reload queued for the next turn");
                }

                AutomatonDebug.Log($"[CLI_PROVIDER_SHARE] ProvidersChanged: exit, model picker rebuilt with provider={providerKey}");
            };
        }

        async Task SelectProviderCoreAsync(string providerId)
        {
            if (_peerStartup != null || _activeRemoteConversation != null || _activeRemoteSession != null)
            {
                throw new InvalidOperationException("This is a peer-owned conversation. Configure its model on the owning device.");
            }
            var model = providerId == _llmConfig.Provider ? _llmConfig.Model : null;
            var selection = CliModelSelection.Resolve(_appConfig, providerId, model, null, strict: true);
            aiProvider = await SelectConversationModelAsync(context, selection);
            UpdateContextUsageIndicator(chatConsole, context);
            chatConsole.SetChatHeader(_currentThreadLabel, _currentProjectLabel, _llmConfig.Model, _reasoningEffort);
            chatConsole.SetActiveModelProvider(providerId);
            UpdateModelChoices(chatConsole);
            chatConsole.AddSystemMessage($"Switched model to {providerId} — {_llmConfig.Model}.");
        }

        Task SelectProviderAsync(string providerId)
            => _activeRemoteConversation != null
                ? SelectRemoteModelAsync(chatConsole, providerId)
                : RunConversationSwitchAsync(chatConsole, () => SelectProviderCoreAsync(providerId), propagateFailure: true);

        chatConsole.SetModelPickerHandler(SelectProviderAsync);
        ConfigureModelPage(shell.Models, SelectProviderAsync);
        ConfigureWorkspacePages(shell, context, () => aiProvider, selected => aiProvider = selected);

        // Phase 2: reasoning-effort cycle (e) — low → medium → high → xhigh → off.
        chatConsole.SetReasoningEffortCycleHandler(() => _activeRemoteConversation != null
            ? CycleRemoteEffortAsync(chatConsole)
            : RunConversationSwitchAsync(chatConsole, async () =>
        {
            if (_peerStartup != null || _activeRemoteConversation != null || _activeRemoteSession != null)
            {
                chatConsole.AddErrorMessage("Configure the reasoning effort on the owning device.");
                return;
            }
            _appConfig.Providers.TryGetValue(_llmConfig.Provider, out var activeProvider);
            var effort = ReasoningEffortSettings.Next(_reasoningEffort, ReasoningEffortSettings.LevelsFor(activeProvider));
            var selection = CliModelSelection.Resolve(_appConfig, _llmConfig.Provider, _llmConfig.Model, effort, strict: true);
            aiProvider = await SelectConversationModelAsync(context, selection);
            UpdateContextUsageIndicator(chatConsole, context);
            chatConsole.SetChatHeader(_currentThreadLabel, _currentProjectLabel, _llmConfig.Model, _reasoningEffort);
            chatConsole.AddSystemMessage(
                _reasoningEffort == ReasoningEffortSettings.None
                    ? "Reasoning effort: off."
                    : $"Reasoning effort: {_reasoningEffort}.");
        }));

        // Phase 2: chat header (thread · project · model · effort).
        chatConsole.SetChatHeader(_currentThreadLabel, _currentProjectLabel,
            aiProvider is CliUnconfiguredProvider ? "(not configured)" : _llmConfig.Model, _reasoningEffort);

        // Phase 4: persist the tree pane width (- / + to adjust, clamped 20-48).
        shell.SetTreePaneWidth(_appConfig.TreePaneWidth);
        shell.TreePaneWidthChanged += width =>
        {
            var original = CliConfigurationEdit.Clone(_appConfig);
            var edited = CliConfigurationEdit.Clone(original);
            edited.TreePaneWidth = width;
            try { CliConfigurationEdit.Save(_configService, _appConfig, original, edited); }
            catch (Exception ex) { chatConsole.AddErrorMessage($"Tree width could not be saved: {ex.Message}"); }
        };

        if (_peerStartup != null)
            aiProvider = await ActivatePeerStartupAsync(shell, chatConsole, context, aiProvider, _peerStartup, applicationToken);

        while (!applicationToken.IsCancellationRequested)
        {
            AutomatonDebug.Log("[CHAT-LOOP] Waiting for next turn...");
            var nextTurn = await WaitForNextTurnAsync(chatConsole, automatonControlService, context, applicationToken);
            if (Interlocked.Exchange(ref _remoteRefreshPending, 0) != 0 && _activeRemoteConversation is { } watched)
                await _turns.TryActivateAsync(() => ReconcileRemoteAsync(chatConsole, watched, applicationToken), applicationToken);
            if (nextTurn == null)
            {
                AutomatonDebug.Log("[CHAT-LOOP] Turn is null, exiting loop");
                break;
            }

            if (nextTurn.Text == null)
            {
                AutomatonDebug.Log("[CHAT-LOOP] Turn text is null, skipping");
                continue;
            }
            
            AutomatonDebug.Log($"[CHAT-LOOP] Received turn: IsAutomation={nextTurn.IsAutomation}, TextLength={nextTurn.Text.Length}, TextPreview='{nextTurn.Text}'");

            if (nextTurn.IsUserInput && nextTurn.Text.Trim().Equals("exit", StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            if (string.IsNullOrWhiteSpace(nextTurn.Text) && nextTurn.Input?.AttachmentPaths.Count is not > 0)
            {
                continue;
            }

            string? automationError = null;
            var exitRequested = false;
            var localTurnStarted = false;
            var inputDispatched = false;
            var workerTurnCompleted = false;
            CliWorkerReportClaim? workerClaim = null;
            CliReviewBaseline? reviewBaseline = null;
            _replySuggestionRequest = null; _replySuggestionContext = null; _replySuggestionSelection = null;
            IDisposable? conversationLease = null;
            try
            {
                await _turns.RunAsync(chatConsole, context, applicationToken, async token =>
                {
                    await chatConsole.ReplySuggestionCompletion.WaitAsync(token);
                    if (nextTurn.Input is { } submitted && !chatConsole.IsCurrentInput(submitted))
                        throw new InvalidOperationException("This submission belongs to a previous chat and was discarded. Submit again in the selected chat.");
                    conversationLease = await BeginLocalConversationMutationAsync(context, token, chatConsole, selected => aiProvider = selected);
                    if (nextTurn.IsUserInput)
                    {
                        localTurnStarted = _persistenceService != null && nextTurn.Text.Trim().Equals("/compact", StringComparison.OrdinalIgnoreCase);
                        var command = await TryHandleSlashCommandAsync(nextTurn.Text, shell, chatConsole, context, aiProvider);
                        if (command.Result == SlashCommandResult.Exit)
                        {
                            exitRequested = true;
                            return;
                        }
                        if ((command.ReloadProvider || _pendingProviderReload) && _activeRemoteConversation == null && _activeRemoteSession == null)
                        {
                            _pendingProviderReload = false;
                            aiProvider = CreateAiProvider();
                            UpdateModelChoices(chatConsole);
                            chatConsole.SetChatHeader(_currentThreadLabel, _currentProjectLabel, _llmConfig.Model, _reasoningEffort);
                            if (_modelSelectionNotice != null) chatConsole.AddSystemMessage(_modelSelectionNotice);
                            UpdateContextUsageIndicator(chatConsole, context);
                        }
                        if (command.Result == SlashCommandResult.Handled)
                        {
                            return;
                        }
                    }

                    if (_peerStartup != null && _activeRemoteConversation == null)
                        throw new InvalidOperationException("Select a chat on the connected peer before sending input. No local request was made.");
                    GuardReadOnlyPeerSend();
                    List<ChatAttachment>? peerAttachments = null;
                    if (nextTurn.Input?.AttachmentPaths.Count > 0 && (_activeRemoteConversation != null || _activeRemoteSession != null))
                        peerAttachments = await PreparePeerAttachmentsAsync(nextTurn.Input.AttachmentPaths, token);

                    if (_activeRemoteConversation != null || _activeRemoteSession != null)
                    {
                        if (nextTurn.WorkerReport != null) throw new InvalidOperationException("The worker report is queued for its original local parent.");
                        if (nextTurn.IsAutomation)
                        {
                            await automatonControlService.StopAsync();
                            throw new InvalidOperationException("Local automation cannot execute while a remote chat is selected.");
                        }
                        if (_activeRemoteSession is { } session)
                        {
                            chatConsole.AddUserMessage(nextTurn.Text);
                            var input = new SessionInputBody { Text = nextTurn.Text };
                            var response = await _remoteInteractions!.RunAsync(session.DeviceId, input,
                                ct => _remoteSessionService!.QueryAsync(session.DeviceId, session.DeviceName,
                                    input, recordInSession: true, cancellationToken: ct), token);
                            token.ThrowIfCancellationRequested();
                            if (!response.Success)
                            {
                                throw new InvalidOperationException(response.Output);
                            }
                            chatConsole.AddAssistantMessage(response.Output);
                        }
                        else
                        {
                            await ProcessRemoteConversationTurnAsync(chatConsole, nextTurn.Text, token, peerAttachments,
                                () => inputDispatched = true);
                        }
                        return;
                    }

                    reviewBaseline = await BeginChangeReviewAsync(context, token);
                    var attachments = await CliAttachments.PrepareAsync(nextTurn.Input?.AttachmentPaths ?? [], context.Directory, token);
                    if (_readOnlyTools) CliReadOnlyPolicy.CheckAttachments(attachments);
                    CliAttachments.ValidateProvider(context.Messages.SelectMany(message => message.Attachments ?? []).Concat(attachments).ToList(),
                        _appConfig.Providers.TryGetValue(_llmConfig.Provider, out var selectedProvider) ? selectedProvider.Type : aiProvider.Id);
                    var content = AttachmentMaterializer.Materialize(attachments, nextTurn.Text, context.Directory);
                    if (attachments.Any(item => item.Error != null)) throw new IOException("An attachment could not be materialized. No model request was made.");
                    token.ThrowIfCancellationRequested();
                    if (nextTurn.WorkerReport is { } workerReport)
                    {
                        workerClaim = BeginWorkerReport(chatConsole, context, workerReport);
                        if (workerClaim == null) return;
                    }
                    else AppendTurnToConversation(chatConsole, context, nextTurn, attachments, content);
                    localTurnStarted = true;
                    inputDispatched = true;
                    _turnCheckpoint = new CliTurnCheckpoint(_persistenceService!, () => CreateConversationState(context));
                    _turnCheckpoint.Boundary();
                    UpdateContextUsageIndicator(chatConsole, context);
                    // Provider/processor recovery owns retrying individual model
                    // requests. Never replay an entire turn (and its tool effects).
                    _workerStartBlockedForStoppedReport = nextTurn.WorkerReport?.Status == CliWorkerStatus.Stopped;
                    await ProcessConversationTurnAsync(chatConsole, aiProvider, toolRegistry, context);
                    token.ThrowIfCancellationRequested();
                    await CompressConversationIfNeededAsync(chatConsole, context, aiProvider);
                    workerTurnCompleted = true;
                }, async () =>
                {
                    try
                    {
                        if (localTurnStarted)
                        {
                            _turnCheckpoint?.Finish(context.Messages);
                            await SaveConversationStateAsync(context);
                            if (workerClaim != null) FinishWorkerReport(workerClaim, workerTurnCompleted);
                        }
                    }
                    finally
                    {
                        _turnCheckpoint = null;
                        _workerStartBlockedForStoppedReport = false;
                        try { await FinishChangeReviewAsync(reviewBaseline, applicationToken); }
                        finally { conversationLease?.Dispose(); }
                    }
                }, toolPolicyFactory: () => _readOnlyTools ? CliReadOnlyPolicy.Check : null);
            }
            catch (CliExecutionBudgetExceededException ex)
            {
                automationError = ex.Message;
                chatConsole.ClearAssistantStream();
                chatConsole.AddErrorMessage(ex.Message);
                if (nextTurn.WorkerReport == null) await automatonControlService.StopAsync();
            }
            catch (CliReadOnlyViolationException ex)
            {
                automationError = ex.Message;
                chatConsole.ClearAssistantStream();
                chatConsole.AddErrorMessage(ex.Message);
                if (nextTurn.WorkerReport == null) await automatonControlService.StopAsync();
            }
            catch (OperationCanceledException)
            {
                automationError = "Turn cancelled.";
                chatConsole.ClearAssistantStream();
                chatConsole.AddSystemMessage("Turn cancelled.");
                if (nextTurn.WorkerReport == null) await automatonControlService.StopAsync();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                automationError = ex.Message;
                chatConsole.AddErrorMessage($"Conversation turn failed: {ex.Message}");
            }

            if (automationError != null && workerClaim == null && nextTurn.WorkerReport is { } undelivered)
                _workerReports.Defer(undelivered);

            if (!inputDispatched && nextTurn.Input is { AttachmentPaths.Count: > 0 } unsent)
                chatConsole.RestoreAttachmentDraft(unsent);

            if (nextTurn.IsAutomation)
            {
                automatonControlService.CompleteIteration(DateTimeOffset.UtcNow, automationError);
            }
            SyncAutomationUiState(chatConsole, automatonControlService);
            if (automationError == null && inputDispatched && nextTurn.IsUserInput) StartReplySuggestion(chatConsole, context);
            if (exitRequested)
            {
                break;
            }
        }

        chatConsole.AddSystemMessage("Goodbye!");
        shell.RequestStop();
    }

    private static void ForwardUiMessage(ChatPage chatConsole, UIMessage message)
    {
        switch (message.Type)
        {
            case UIMessageType.AssistantMessage:
                chatConsole.AddAssistantMessage(message.Content);
                break;
            case UIMessageType.ToolMessage:
                chatConsole.AddToolMessage(message.Content);
                break;
            case UIMessageType.ToolResult:
                if (message.IsError)
                {
                    chatConsole.AddErrorMessage(message.Content);
                }
                else
                {
                    chatConsole.AddToolMessage(message.Content);
                }
                break;
            case UIMessageType.Error:
                chatConsole.AddErrorMessage(message.Content);
                break;
            default:
                chatConsole.AddSystemMessage(message.Content);
                break;
        }
    }

    private async Task<SlashCommandOutcome> TryHandleSlashCommandAsync(
        string userInput,
        AppShell shell,
        ChatPage chatConsole,
        ToolContext context,
        IAIProvider aiProvider)
    {
        var trimmed = userInput.Trim();
        if (!trimmed.StartsWith("/", StringComparison.Ordinal))
        {
            return new SlashCommandOutcome(SlashCommandResult.NotHandled, ReloadProvider: false);
        }

        if ((_activeRemoteConversation != null || _activeRemoteSession != null) &&
            (trimmed.Equals("/clear", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("/compact", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException("Clear/compact must be requested on the owning device for this remote session.");
        }

        if (trimmed.Equals("/clearcode", StringComparison.OrdinalIgnoreCase))
        {
            chatConsole.ClearCodePreview();
            chatConsole.AddSystemMessage("Code preview cleared.");
            return new SlashCommandOutcome(SlashCommandResult.Handled, ReloadProvider: false);
        }

        if (trimmed.Equals("/clear", StringComparison.OrdinalIgnoreCase))
        {
            var oldSessionId = context.SessionId;
            await SaveConversationStateAsync(context);
            context.SessionId = Guid.NewGuid().ToString();
            ResetConversationContext(context);
            chatConsole.ClearConversation();
            UpdateContextUsageIndicator(chatConsole, context);
            chatConsole.AddSystemMessage("Conversation cleared. Previous session " + oldSessionId.Substring(0, 8) + "... has been saved.");
            return new SlashCommandOutcome(SlashCommandResult.Handled, ReloadProvider: false);
        }

        if (trimmed.Equals("/compact", StringComparison.OrdinalIgnoreCase))
        {
            var result = await ForceCompactConversationAsync(chatConsole, context, aiProvider);
            if (result.Applied)
            {
                UpdateContextUsageIndicator(chatConsole, context);
                chatConsole.AddSystemMessage(
                    $"Conversation compacted manually with {ContextCompressor.GetDisplayName(_compressionMode)} mode at ~{result.EstimatedTokens} estimated tokens (safe threshold {result.TriggerTokens}, configured limit {ActiveCompressionSettings.ContextLimitTokens}){BuildFallbackSuffix(result)}.");
            }
            else
            {
                chatConsole.AddSystemMessage("Conversation is already as compact as it can be.");
            }

            return new SlashCommandOutcome(SlashCommandResult.Handled, ReloadProvider: false);
        }

        if (trimmed.Equals("/showcontext", StringComparison.OrdinalIgnoreCase))
        {
            chatConsole.AddSystemMessage(BuildContextSnapshot(context));
            return new SlashCommandOutcome(SlashCommandResult.Handled, ReloadProvider: false);
        }

        if (trimmed.Equals("/settings", StringComparison.OrdinalIgnoreCase))
        {
            shell.Navigate("settings");
            return new SlashCommandOutcome(SlashCommandResult.Handled, ReloadProvider: false);
        }

        if (trimmed.Equals("/mcp", StringComparison.OrdinalIgnoreCase))
        {
            shell.Navigate("mcp");
            return new SlashCommandOutcome(SlashCommandResult.Handled, ReloadProvider: false);
        }

        if (trimmed.Equals("/providers", StringComparison.OrdinalIgnoreCase))
        {
            shell.Navigate("providers");
            return new SlashCommandOutcome(SlashCommandResult.Handled, ReloadProvider: false);
        }

        // Local workspace management without involving the model.
        if (trimmed.Equals("/search", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("/search ", StringComparison.OrdinalIgnoreCase))
        {
            shell.Search.SetTarget(null, trimmed.Length > 7 ? trimmed[8..].Trim() : null);
            shell.Navigate("search");
            return new SlashCommandOutcome(SlashCommandResult.Handled, ReloadProvider: false);
        }
        if (trimmed.Equals("/search-peer", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("/search-peer ", StringComparison.OrdinalIgnoreCase))
        {
            shell.Search.SetTarget(ActiveMemoryPeer(), trimmed.Length > 12 ? trimmed[13..].Trim() : null);
            shell.Navigate("search");
            return new SlashCommandOutcome(SlashCommandResult.Handled, ReloadProvider: false);
        }
        if (trimmed.Equals("/history", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("/history ", StringComparison.OrdinalIgnoreCase))
        {
            var target = trimmed.Length > 8 ? trimmed[9..].Trim() : null;
            if (target == null && _activeRemoteConversation is { } peerChat)
            {
                shell.ShowLocalHistory(new(peerChat.StateId, Peer: new(peerChat.DeviceId, peerChat.DeviceName), DisplayName: peerChat.DisplayName));
                return new SlashCommandOutcome(SlashCommandResult.Handled, ReloadProvider: false);
            }
            if (target == null && _activeRemoteSession != null) throw new InvalidOperationException("Select a saved peer conversation first, or use peer search to find one.");
            target ??= _persistenceService?.StateId ?? throw new InvalidOperationException("Open a saved local chat first.");
            if (trimmed.Length > 8) target = new CliWorkspaceService().ResolveChat(target).StateId;
            shell.ShowLocalHistory(new(target));
            return new SlashCommandOutcome(SlashCommandResult.Handled, ReloadProvider: false);
        }
        if (trimmed.Equals("/calendar", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("/inbox", StringComparison.OrdinalIgnoreCase))
        {
            shell.Navigate(trimmed[1..].ToLowerInvariant());
            return new SlashCommandOutcome(SlashCommandResult.Handled, ReloadProvider: false);
        }
        if (trimmed.Equals("/goals", StringComparison.OrdinalIgnoreCase))
        {
            shell.Navigate("goals");
            return new SlashCommandOutcome(SlashCommandResult.Handled, ReloadProvider: false);
        }
        if (trimmed.Equals("/tasks", StringComparison.OrdinalIgnoreCase))
        {
            if (_activeRemoteSession != null) throw new InvalidOperationException("Select a saved conversation to inspect its task list.");
            var tasks = _activeRemoteConversation is { } selected
                ? selected.Transcript.TaskList ?? [] : Automaton.Core.Services.TaskLists.ChatTaskListStore.ReadSafely(context.SessionId);
            chatConsole.AddSystemMessage(tasks.Count == 0 ? "No working task list for this chat." : "Working task list:\n" + string.Join("\n", tasks.Select(item => $"[{item.Status}] {item.Text}")));
            return new SlashCommandOutcome(SlashCommandResult.Handled, ReloadProvider: false);
        }
        if (trimmed.Equals("/projects", StringComparison.OrdinalIgnoreCase))
        {
            shell.Navigate("projects");
            return new SlashCommandOutcome(SlashCommandResult.Handled, ReloadProvider: false);
        }
        if (trimmed.Equals("/chats", StringComparison.OrdinalIgnoreCase))
        {
            shell.Chats.SetProject(null);
            shell.Navigate("chats");
            return new SlashCommandOutcome(SlashCommandResult.Handled, ReloadProvider: false);
        }
        if (trimmed.Equals("/refresh", StringComparison.OrdinalIgnoreCase))
        {
            if (_activeRemoteConversation is not { } selected) throw new InvalidOperationException("Select a remote conversation to refresh it. Reopen local chats from Chats.");
            await ReconcileRemoteAsync(chatConsole, selected, context.CancellationToken);
            return new SlashCommandOutcome(SlashCommandResult.Handled, ReloadProvider: false);
        }

        // /connection command - show or change connection settings
        if (trimmed.Equals("/connection", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("/connection ", StringComparison.OrdinalIgnoreCase))
        {
            await HandleConnectionCommandAsync(chatConsole, trimmed);
            return new SlashCommandOutcome(SlashCommandResult.Handled, ReloadProvider: false);
        }

        // /devices command - show connected devices
        if (trimmed.Equals("/devices", StringComparison.OrdinalIgnoreCase))
        {
            HandleDevicesCommand(chatConsole);
            return new SlashCommandOutcome(SlashCommandResult.Handled, ReloadProvider: false);
        }

        // /session command - open remote session with a device
        if (trimmed.StartsWith("/session ", StringComparison.OrdinalIgnoreCase))
        {
            var deviceId = trimmed["/session ".Length..].Trim();
            var device = _deviceTopologyService?.Devices.FirstOrDefault(d =>
                d.DeviceId.Equals(deviceId, StringComparison.OrdinalIgnoreCase) || d.DeviceName.Equals(deviceId, StringComparison.OrdinalIgnoreCase));
            await SwitchToRemoteSessionAsync(chatConsole, context, aiProvider, device?.DeviceId ?? deviceId, device?.DeviceName ?? deviceId);
            return new SlashCommandOutcome(SlashCommandResult.Handled, ReloadProvider: false);
        }

        if (trimmed.Equals("/quit", StringComparison.OrdinalIgnoreCase))
        {
            return new SlashCommandOutcome(SlashCommandResult.Exit, ReloadProvider: false);
        }

        chatConsole.AddSystemMessage($"Unknown command: {trimmed}");
        return new SlashCommandOutcome(SlashCommandResult.Handled, ReloadProvider: false);
    }

    private async Task HandleConnectionCommandAsync(ChatPage chatConsole, string command)
    {
        if (_connectionConfigService == null || _connectionRuntimeStatusService == null)
        {
            chatConsole.AddErrorMessage("Connection services not initialized.");
            return;
        }

        var config = _connectionConfigService.LoadOrCreate();
        var status = _connectionRuntimeStatusService.Current;

        // Parse the subcommand
        var parts = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var subcommand = parts.Length > 1 ? parts[1].ToLowerInvariant() : "status";

        switch (subcommand)
        {
            case "status":
                ShowConnectionStatus(chatConsole, config, status);
                break;

            case "master":
                await SetConnectionModeAsync(chatConsole, config, ConnectionMode.Master);
                break;

            case "slave":
                await SetConnectionModeAsync(chatConsole, config, ConnectionMode.Slave);
                break;

            case "none":
            case "off":
                await SetConnectionModeAsync(chatConsole, config, ConnectionMode.None);
                break;

            case "key":
                if (parts.Length > 2)
                {
                    var newKey = string.Join(" ", parts.Skip(2));
                    await SetSharedKeyAsync(chatConsole, config, newKey);
                }
                else
                {
                    chatConsole.AddSystemMessage("Usage: /connection key <shared-key>");
                }
                break;

            default:
                chatConsole.AddSystemMessage("Connection Commands:");
                chatConsole.AddSystemMessage("  /connection status  - Show current connection status");
                chatConsole.AddSystemMessage("  /connection master   - Enable master mode (host)");
                chatConsole.AddSystemMessage("  /connection slave    - Enable slave mode (connect to master)");
                chatConsole.AddSystemMessage("  /connection none    - Disable connections");
                chatConsole.AddSystemMessage("  /connection key <key> - Set shared authentication key");
                break;
        }
    }

    private void ShowConnectionStatus(ChatPage chatConsole, ConnectionConfig config, ConnectionRuntimeStatus status)
    {
        chatConsole.AddSystemMessage("Connection Status");
        chatConsole.AddSystemMessage($"  Mode: {status.Mode}");
        chatConsole.AddSystemMessage($"  State: {status.State}");
        chatConsole.AddSystemMessage($"  Status: {status.Message ?? "N/A"}");
        if (!string.IsNullOrEmpty(status.Endpoint))
        {
            chatConsole.AddSystemMessage($"  Endpoint: {status.Endpoint}");
        }

        if (config.Mode == ConnectionMode.Master)
        {
            chatConsole.AddSystemMessage($"  Listen Port: {config.Master.ListenPort}");
            chatConsole.AddSystemMessage($"  Has Certificate: {(string.IsNullOrEmpty(config.Master.CertificateThumbprint) ? "No" : "Yes")}");
        }
        else if (config.Mode == ConnectionMode.Slave)
        {
            var serverInfo = string.IsNullOrEmpty(config.Slave.Server) ? "Not configured" : $"{config.Slave.Server}:{config.Slave.Port}";
            chatConsole.AddSystemMessage($"  Server: {serverInfo}");
        }

        chatConsole.AddSystemMessage($"  Has Shared Key: {(string.IsNullOrEmpty(config.Auth.SharedKey) ? "No" : "Yes")}");
    }

    private async Task SetConnectionModeAsync(ChatPage chatConsole, ConnectionConfig config, ConnectionMode mode)
    {
        if (_peerStartup != null && mode != ConnectionMode.Slave) throw new InvalidOperationException("A scoped peer client must remain in Slave mode. Start a separate CLI session to host a relay.");
        config.Mode = mode;
        _connectionConfigService?.Save(config);
        chatConsole.AddSystemMessage($"Connection mode set to: {mode}");

        if (_connectionCoordinator != null)
        {
            await _connectionCoordinator.ApplyCurrentConfigAsync();
            var status = _connectionRuntimeStatusService!.Current;
            chatConsole.AddSystemMessage($"Status: {status.State} - {status.Message}");
        }
    }

    private async Task SetSharedKeyAsync(ChatPage chatConsole, ConnectionConfig config, string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            chatConsole.AddErrorMessage("Shared key cannot be empty.");
            return;
        }

        config.Auth.SharedKey = key;
        _connectionConfigService?.Save(config);
        chatConsole.AddSystemMessage("Shared authentication key has been set.");

        if (_connectionCoordinator != null)
        {
            await _connectionCoordinator.ApplyCurrentConfigAsync();
        }
    }

    private void HandleDevicesCommand(ChatPage chatConsole)
    {
        if (_deviceTopologyService == null)
        {
            chatConsole.AddErrorMessage("Device topology service not initialized.");
            return;
        }

        var devices = _deviceTopologyService.Devices;
        var masterId = _deviceTopologyService.MasterDeviceId;

        // Show this machine's identity first so the user can confirm the name peers see.
        var localIdentity = _deviceIdentityService?.LoadOrCreate();
        if (localIdentity != null)
        {
            chatConsole.AddSystemMessage($"This device: {localIdentity.DeviceName} ({localIdentity.DeviceId})");
        }

        if (devices.Count == 0)
        {
            chatConsole.AddSystemMessage("No devices connected.");
            return;
        }

        chatConsole.AddSystemMessage("Connected Devices");
        chatConsole.AddSystemMessage($"  Master: {(string.IsNullOrEmpty(masterId) ? "None" : masterId.Substring(0, Math.Min(8, masterId.Length)))}");
        chatConsole.AddSystemMessage($"  Total devices: {devices.Count}");
        chatConsole.AddSystemMessage("");

        foreach (var device in devices)
        {
            var roleIndicator = device.DeviceId == masterId ? "[MASTER]" : "[SLAVE]";
            var platform = string.IsNullOrEmpty(device.Platform) ? "Unknown" : device.Platform;
            chatConsole.AddSystemMessage($"  {roleIndicator} {device.DeviceName}");
            chatConsole.AddSystemMessage($"    ID: {device.DeviceId}");
            chatConsole.AddSystemMessage($"    Role: {device.Role}");
            chatConsole.AddSystemMessage($"    Status: {device.Status}");
            chatConsole.AddSystemMessage($"    Platform: {platform}");
            chatConsole.AddSystemMessage("");
        }

        chatConsole.AddSystemMessage("To open a session: /session <deviceId>");
    }

    private async Task HandleSessionCommandAsync(ChatPage chatConsole, string deviceId)
    {
        if (_remoteSessionService == null || _deviceTopologyService == null)
        {
            chatConsole.AddErrorMessage("Remote session service not initialized.");
            return;
        }

        if (string.IsNullOrWhiteSpace(deviceId))
        {
            chatConsole.AddErrorMessage("Usage: /session <deviceId>");
            chatConsole.AddSystemMessage("Use /devices to see available device IDs.");
            return;
        }

        // Find the device in topology
        var device = _deviceTopologyService.Devices.FirstOrDefault(
            d => d.DeviceId.Equals(deviceId, StringComparison.OrdinalIgnoreCase) ||
                 d.DeviceName.Equals(deviceId, StringComparison.OrdinalIgnoreCase));

        var deviceName = device?.DeviceName ?? deviceId;

        // Open the session
        _remoteSessionService.OpenSession(deviceId, deviceName);
        chatConsole.AddSystemMessage($"Opening remote session with {deviceName} ({deviceId})...");

        // Get existing session if any
        var session = _remoteSessionService.GetSessionByRemoteDeviceId(deviceId);
        if (session != null)
        {
            chatConsole.AddSystemMessage($"Session ID: {session.SessionId}");
            chatConsole.AddSystemMessage($"Messages in session: {session.Messages.Count}");
        }
    }

    private void ResetConversationContext(ToolContext context)
    {
        context.MessageId = Guid.NewGuid().ToString();
        context.Messages.Clear();
        context.Messages.Add(new Message
        {
            Id = Guid.NewGuid().ToString(),
            Role = "system",
            Content = SystemPrompt
        });
    }

    internal static async Task<AIResponse?> RunModelRequestAsync(
        ChatPage chatConsole,
        Func<Action<string>?, CancellationToken, Task<AIResponse>> operation,
        Action<string>? streamCallback,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        chatConsole.SetTransientStatus("LLM busy.");
        chatConsole.BeginAssistantStream();

        try
        {
            var response = await operation(streamCallback, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return response;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            chatConsole.ClearAssistantStream();
            throw;
        }
        finally
        {
            chatConsole.SetTransientStatus(null);
        }
    }

    internal async Task ProcessConversationTurnAsync(
        ChatPage chatConsole,
        IAIProvider aiProvider,
        IToolRegistry toolRegistry,
        ToolContext context)
    {
        context.ConversationStateId ??= _persistenceService?.StateId;
        context.IsCloudModel = _workers != null && _appConfig.Providers.TryGetValue(_llmConfig.Provider, out var workerProvider) && workerProvider.IsCloud;
        _replySuggestionRequest = null; _replySuggestionContext = null; _replySuggestionSelection = null;
        CliPromptTemplates.Apply(context);
        var readOnly = _readOnlyTools;
        var processor = new ConversationTurnProcessor(aiProvider, toolRegistry, _llmConfig, _appConfig);
        List<Message>? suggestionPrefix = null;
        Dictionary<string, JsonSchema>? suggestionTools = null;
        IAIProvider? suggestionProvider = null;
        string? suggestionEffort = null;
        ConversationTurnProcessorHooks hooks = null!;
        hooks = new ConversationTurnProcessorHooks
            {
                MaxToolRoundTripsPerUserMessage = MaxToolRoundTripsPerUserMessage,
                MaxRoundTripBudgetRefills = 0,
                MaxOutputTokens = EffectiveOutputTokens,
                FilterToolSchemas = (_, schemas) => readOnly ? CliReadOnlyPolicy.Schemas(schemas) : schemas,
                CreateAssistantMessageId = () => _turnCheckpoint?.AssistantId ?? Guid.NewGuid().ToString(),
                OnTextDelta = text =>
                {
                    _turnCheckpoint?.Append(text);
                    chatConsole.AppendAssistantStream(text);
                },
                BeforeRoundTripAsync = async (toolContext, _, token) =>
                {
                    await CompressConversationIfNeededAsync(chatConsole, toolContext, aiProvider);
                    UpdateContextUsageIndicator(chatConsole, toolContext);
                },
                GenerateResponseAsync = (messages, toolSchemas, textDeltaCallback, token) =>
                {
                    _turnCheckpoint?.BeginResponse();
                    var requestMessages = CliReadOnlyPolicy.RequestMessages(messages, readOnly);
                    var effectiveProvider = hooks.SuppressThinking ? ThinkingSuppressedProvider(aiProvider) : aiProvider;
                    if (_appConfig.Providers.TryGetValue(_llmConfig.Provider, out var suggestionConfig) && suggestionConfig.SuggestReplies)
                    {
                        suggestionPrefix = requestMessages.ToList(); suggestionTools = new(toolSchemas); suggestionProvider = effectiveProvider;
                        suggestionEffort = hooks.SuppressThinking ? ReasoningEffortSettings.None : _reasoningEffort;
                    }
                    return RunModelRequestAsync(
                        chatConsole,
                        (streamCallback, streamToken) => effectiveProvider.GenerateResponseAsync(
                            requestMessages,
                            toolSchemas,
                            _llmConfig.Model,
                            temperature: _llmConfig.Temperature,
                            maxTokens: EffectiveOutputTokens,
                            cancellationToken: streamToken,
                            textDeltaCallback: streamCallback),
                        textDeltaCallback,
                        token);
                },
                AfterAssistantResponse = response =>
                {
                    _turnCheckpoint?.ResponseFinished();
                    if (!string.IsNullOrWhiteSpace(response.Reasoning))
                    {
                        chatConsole.AddThinkingMessage(response.Reasoning);
                    }

                    chatConsole.CommitAssistantStream(response.Text);
                    UpdateContextUsageIndicator(chatConsole, context);
                },
                OnAssistantResponseRejected = (_, _) =>
                {
                    _turnCheckpoint?.RejectResponse();
                    chatConsole.ClearAssistantStream();
                    chatConsole.AddSystemMessage("Retrying because the model answered without the required tool call.");
                },
                OnStreamingLoopAborted = (_, diagnosis) =>
                {
                    _turnCheckpoint?.RejectResponse();
                    chatConsole.AddSystemMessage($"Stopped the model mid-response: it was repeating itself ({diagnosis}). Retrying with a different approach.");
                },
                OnToolCallStarting = toolCall =>
                {
                    if (readOnly)
                    {
                        var guard = (ExecutionBudgetScope.Current as CliExecutionBudget)?.ToolPolicy;
                        if (guard != null) guard(toolCall.Tool, toolCall.Arguments);
                        else CliReadOnlyPolicy.Check(toolCall.Tool, toolCall.Arguments);
                    }
                    _turnCheckpoint?.ToolStarting(toolCall.Id);
                    chatConsole.AddToolMessage($"Tool call: {toolCall.Tool}");
                },
                OnToolCallCompleted = (_, result) =>
                {
                    _turnCheckpoint?.ToolFinished();
                    chatConsole.AddToolMessage($"Result: {result.Output ?? string.Empty}");
                    UpdateContextUsageIndicator(chatConsole, context);
                },
                OnToolCallFailed = (_, ex) =>
                {
                    _turnCheckpoint?.ToolFinished();
                    chatConsole.AddErrorMessage($"Error executing tool: {ex.Message}");
                    UpdateContextUsageIndicator(chatConsole, context);
                },
                OnTurnIncomplete = reason => chatConsole.AddSystemMessage(reason),
                OnContextOverflow = (promptTokens, contextSize) =>
                {
                    chatConsole.AddSystemMessage(
                        $"The request was {promptTokens} tokens but the model's context window is {contextSize}. " +
                        "Compacting the conversation and resending.");
                },
                ForceCompactAsync = async (turnContext, token) =>
                {
                    var result = await ForceCompactConversationAsync(chatConsole, turnContext, aiProvider)
                        .ConfigureAwait(false);
                    return result.Applied;
                }
            };
        await processor.ProcessAsync(context, hooks, context.CancellationToken);
        if (suggestionPrefix != null && suggestionTools != null && suggestionProvider != null && context.Messages.LastOrDefault() is { } reply &&
            _appConfig.Providers.TryGetValue(_llmConfig.Provider, out var config))
        {
            _replySuggestionRequest = CliReplySuggestionRequest.Capture(suggestionProvider, _llmConfig.Provider, _llmConfig.Model,
                config, suggestionEffort, _llmConfig.Temperature, EffectiveOutputTokens, suggestionPrefix, suggestionTools, reply);
            if (_replySuggestionRequest != null)
            {
                _replySuggestionContext = context.Messages.Select(message => (message.Id, message.Role, message.Content)).ToArray();
                _replySuggestionSelection = (_llmConfig.Provider, _llmConfig.Model, _reasoningEffort);
            }
        }
    }

    private async Task<CompressionOperationResult> ForceCompactConversationAsync(
        ChatPage chatConsole,
        ToolContext context,
        IAIProvider aiProvider)
    {
        return await TryCompactConversationAsync(chatConsole, context, aiProvider, force: true);
    }

    private async Task<CompressionOperationResult> TryCompactConversationAsync(
        ChatPage chatConsole,
        ToolContext context,
        IAIProvider aiProvider,
        bool force)
    {
        var estimatedTokens = ConversationContextCompressor.EstimateTokens(context.Messages);
        var triggerTokens = ActiveCompressionSettings.GetCompressionTriggerTokens();
        if (!force && estimatedTokens <= triggerTokens)
        {
            return new CompressionOperationResult(false, estimatedTokens, triggerTokens);
        }

        var compressionKind = _compressionMode == ConversationCompressionMode.Shorthand ? "shorthand" : "summary";
        chatConsole.SetCompactionInProgress(true, $"Compaction in process.\nBuilding {compressionKind} context with the LLM...");
        chatConsole.SetTransientStatus(
            force
                ? $"Compacting context with LLM {compressionKind}..."
                : $"Checking {compressionKind} compaction...");
        try
        {
            return await CliContextCompactor.CompactAsync(context, ActiveCompressionSettings,
                _compressionMode == ConversationCompressionMode.Shorthand, force,
                (messages, settings, estimated, trigger, token) => _compressionMode == ConversationCompressionMode.Shorthand
                    ? GenerateShorthandSummaryAsync(aiProvider, messages, settings, estimated, trigger, token)
                    : GenerateConversationSummaryAsync(aiProvider, messages, settings, estimated, trigger, token),
                context.CancellationToken);
        }
        finally
        {
            chatConsole.SetCompactionInProgress(false);
            chatConsole.SetTransientStatus(null);
        }
    }

    private async Task<string?> GenerateConversationSummaryAsync(
        IAIProvider aiProvider,
        IReadOnlyList<Message> messages,
        ConversationCompressionSettings settings,
        int estimatedTokens,
        int triggerTokens,
        CancellationToken cancellationToken)
    {
        if (messages.Count == 0)
        {
            return null;
        }

        var targetCharacters = settings.GetAdaptiveSummaryCharacterLimit();
        var promptMessages = new List<Message>
        {
            new()
            {
                Id = Guid.NewGuid().ToString(),
                Role = "system",
                Content =
                    "You compress older coding-assistant conversation history into a compact working-memory block for the same model to read later. " +
                    "Output only terse bullet lines with no markdown fence and no leading header. " +
                    "Collapse repetition into one bullet, drop filler wording, and keep exact file paths or settings when they matter. " +
                    "Do not invent facts."
            },
            new()
            {
                Id = Guid.NewGuid().ToString(),
                Role = "user",
                Content =
                    $"Compact the following older conversation into a concise summary the assistant can rely on later. " +
                    $"Estimated tokens at compaction: {estimatedTokens}. Safe threshold: {triggerTokens}. " +
                    $"Stay under {targetCharacters} characters total. If a detail is repetitive or low value, omit it.\n\n" +
                    SerializeMessagesForCompression(messages)
            }
        };

        var response = await SummaryProvider(aiProvider).GenerateResponseAsync(
            promptMessages,
            new Dictionary<string, JsonSchema>(),
            _llmConfig.Model,
            temperature: 0.1,
            maxTokens: EffectiveOutputTokens,
            cancellationToken: cancellationToken);

        cancellationToken.ThrowIfCancellationRequested();
        return ClampCompressionResponse(response.Text, targetCharacters);
    }

    private async Task<string?> GenerateShorthandSummaryAsync(
        IAIProvider aiProvider,
        IReadOnlyList<Message> messages,
        ConversationCompressionSettings settings,
        int estimatedTokens,
        int triggerTokens,
        CancellationToken cancellationToken)
    {
        if (messages.Count == 0)
        {
            return null;
        }

        var targetCharacters = settings.GetAdaptiveShorthandCharacterLimit();
        var promptMessages = new List<Message>
        {
            new()
            {
                Id = Guid.NewGuid().ToString(),
                Role = "system",
                Content =
                    "You compress older coding-assistant conversation history into a dense shorthand memory block for the same model to read later. " +
                    "Output only shorthand lines with no markdown fence and no explanatory prose. " +
                    "Use short factual lines. Preferred tags: USR, AST, TOOL, FILE, CMD, DEC, FIX, TEST, ERR, RISK, OPEN. " +
                    "Preserve concrete file paths, commands, settings, tool arguments, outcomes, failures, and unresolved work. " +
                    "Do not invent facts. If multiple facts are unrelated, use multiple lines instead of long sentences."
            },
            new()
            {
                Id = Guid.NewGuid().ToString(),
                Role = "user",
                Content =
                    $"Compact the following older conversation into shorthand the assistant can rely on later. " +
                    $"Estimated tokens before compaction: {estimatedTokens}. Safe threshold: {triggerTokens}. " +
                    $"Stay under {targetCharacters} characters total. If information is repeated or low value, drop it.\n\n" +
                    SerializeMessagesForCompression(messages)
            }
        };

        var response = await SummaryProvider(aiProvider).GenerateResponseAsync(
            promptMessages,
            new Dictionary<string, JsonSchema>(),
            _llmConfig.Model,
            temperature: 0.1,
            maxTokens: EffectiveOutputTokens,
            cancellationToken: cancellationToken);

        cancellationToken.ThrowIfCancellationRequested();
        return ClampCompressionResponse(response.Text, targetCharacters);
    }

    private static string SerializeMessagesForCompression(IReadOnlyList<Message> messages)
    {
        var builder = new System.Text.StringBuilder();
        for (var index = 0; index < messages.Count; index++)
        {
            var message = messages[index];
            builder.AppendLine($"[{index + 1}] {message.Role.ToUpperInvariant()}");

            var toolPart = message.Parts.FirstOrDefault(part => part.Type == "tool");
            if (toolPart != null)
            {
                builder.AppendLine(
                    $"tool={toolPart.Tool ?? "unknown"} status={toolPart.State?.Status ?? "unknown"} args={CompressionSupport.SummarizeToolInput(toolPart.State?.Input, 120)} title={CompressionSupport.Truncate(toolPart.State?.Title, 80)}");
            }

            builder.AppendLine(GetMessageContentForCompression(message, toolPart));
            builder.AppendLine();
        }

        return builder.ToString().TrimEnd();
    }

    private static string GetMessageContentForCompression(Message message, MessagePart? toolPart)
    {
        if (message.Role == "tool")
        {
            var detail = !string.IsNullOrWhiteSpace(toolPart?.State?.Error)
                ? toolPart.State.Error
                : !string.IsNullOrWhiteSpace(toolPart?.State?.Output)
                    ? toolPart.State.Output
                    : message.Content;

            return CompressionSupport.NormalizeInlineText(detail, 4000);
        }

        return CompressionSupport.NormalizeInlineText(message.Content, 4000);
    }

    private static string BuildFallbackSuffix(CompressionOperationResult result)
    {
        return result.UsedFallback ? ", fallback formatter used" : string.Empty;
    }

    /// <summary>
    /// The provider a compaction summary is asked of: the chat's own, with thinking off where
    /// the endpoint is known to take that (ReasoningEffortSettings.WithThinkingOff). A summary
    /// has no reply limit of its own either - the old one, the summary's size in tokens, was
    /// spent on reasoning by any model that thinks first, leaving no summary.
    /// </summary>
    private IAIProvider SummaryProvider(IAIProvider chatProvider)
    {
        var providerId = string.IsNullOrWhiteSpace(_llmConfig.Provider)
            ? _appConfig.DefaultProvider
            : _llmConfig.Provider;

        if (!_appConfig.Providers.TryGetValue(providerId, out var providerConfig))
        {
            return chatProvider;
        }

        var withoutThinking = ReasoningEffortSettings.WithThinkingOff(
            ReasoningEffortSettings.ApplyTo(providerConfig, _reasoningEffort));
        if (withoutThinking == null)
        {
            return chatProvider;
        }

        var providerFactory = _serviceProvider.GetRequiredService<Automaton.AI.Interfaces.IProviderFactory>();
        return providerFactory.CreateProvider(providerId, withoutThinking);
    }

    private static string? ClampCompressionResponse(string? text, int targetCharacters)
    {
        var trimmed = text?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return trimmed;
        }

        if (trimmed.Length <= targetCharacters)
        {
            return trimmed;
        }

        var lastNewLine = trimmed.LastIndexOf('\n', Math.Min(trimmed.Length, targetCharacters) - 1);
        if (lastNewLine >= targetCharacters / 2)
        {
            return trimmed[..lastNewLine].TrimEnd();
        }

        return CompressionSupport.Truncate(trimmed, targetCharacters);
    }

    private string BuildContextSnapshot(ToolContext context)
    {
        var builder = new System.Text.StringBuilder();
        var estimatedTokens = ConversationContextCompressor.EstimateTokens(context.Messages);
        var shorthandPresent = context.Messages.Count > 0 &&
            context.Messages[0].Content.Contains("[Compressed shorthand context]", StringComparison.Ordinal);

        builder.AppendLine("Context Snapshot");
        builder.AppendLine($"Compression mode: {ContextCompressor.GetDisplayName(_compressionMode)}");
        builder.AppendLine($"Estimated tokens: {estimatedTokens:n0}");
        builder.AppendLine($"Messages: {context.Messages.Count:n0}");
        builder.AppendLine($"Shorthand block present: {(shorthandPresent ? "yes" : "no")}");

        for (var index = 0; index < context.Messages.Count; index++)
        {
            var message = context.Messages[index];
            builder.AppendLine();
            builder.AppendLine($"[{index + 1}] {message.Role.ToUpperInvariant()}");

            foreach (var part in message.Parts.Where(part => part.Type == "tool"))
            {
                builder.AppendLine(
                    $"tool={part.Tool ?? "unknown"} status={part.State?.Status ?? "unknown"} args={CompressionSupport.SummarizeToolInput(part.State?.Input, 120)} title={CompressionSupport.Truncate(part.State?.Title, 80)}");
            }

            builder.AppendLine(string.IsNullOrWhiteSpace(message.Content) ? "(empty)" : message.Content);
        }

        return builder.ToString().TrimEnd();
    }

    private static void AppendTurnToConversation(ChatPage chatConsole, ToolContext context, ConversationTurn turn,
        List<ChatAttachment>? attachments = null, string? content = null)
    {
        if (turn.IsAutomation)
        {
            chatConsole.AddSystemMessage("Automaton injected a continuation prompt.");
        }
        else
        {
            chatConsole.AddUserMessage(turn.Text + (attachments?.Count > 0 ? "\n[Attached: " + string.Join(", ", attachments.Select(item => item.FileName)) + "]" : string.Empty));
        }

        context.Messages.Add(new Message
        {
            Id = Guid.NewGuid().ToString(),
            Role = "user",
            Content = content ?? turn.Text,
            Attachments = attachments ?? []
        });
    }

    private async Task CompressConversationIfNeededAsync(ChatPage chatConsole, ToolContext context, IAIProvider aiProvider)
    {
        var result = await TryCompactConversationAsync(chatConsole, context, aiProvider, force: false);
        if (result.Applied)
        {
            chatConsole.AddSystemMessage(
                $"Context compressed with {ContextCompressor.GetDisplayName(_compressionMode)} mode at ~{result.EstimatedTokens} estimated tokens (safe threshold {result.TriggerTokens}, configured limit {ActiveCompressionSettings.ContextLimitTokens}){BuildFallbackSuffix(result)}.");
        }
    }

    private void UpdateContextUsageIndicator(ChatPage chatConsole, ToolContext context)
    {
        var estimatedTokens = ConversationContextCompressor.EstimateTokens(context.Messages);
        var triggerTokens = ActiveCompressionSettings.GetCompressionTriggerTokens();
        chatConsole.SetContextUsage(estimatedTokens, triggerTokens, ActiveCompressionSettings.ContextLimitTokens);
    }

    private static void SyncAutomationUiState(ChatPage chatConsole, IAutomatonControlService automatonControlService)
    {
        chatConsole.SetAutomationEnabled(automatonControlService.GetStatus().IsRunning);
    }

    private async Task<ConversationTurn?> WaitForNextTurnAsync(
        ChatPage chatConsole,
        IAutomatonControlService automatonControlService,
        ToolContext context,
        CancellationToken cancellationToken = default)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            if (chatConsole.TryDequeueInput(out var queuedInput) && queuedInput != null)
            {
                return new ConversationTurn(queuedInput.Text, IsAutomation: false, null, queuedInput);
            }

            if (PeekWorkerReport(context) is { } report)
                return new ConversationTurn(CliWorkerReports.Format(report), false, null, WorkerReport: report);

            var now = DateTimeOffset.UtcNow;
            var injectedTurn = automatonControlService.TryBeginIteration(context.Directory, now);
            if (injectedTurn != null)
            {
                return new ConversationTurn(injectedTurn.Prompt, IsAutomation: true, injectedTurn.SystemMessage);
            }

            var delay = automatonControlService.GetDelayUntilNextIteration(context.Directory, now);
            if (delay == null)
            {
                var input = await chatConsole.ReadInputAsync(cancellationToken);
                return input == null ? null : new ConversationTurn(input.Text, IsAutomation: false, null, input);
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(delay.Value <= TimeSpan.Zero ? TimeSpan.FromMilliseconds(1) : delay.Value);

            try
            {
                var input = await chatConsole.ReadInputAsync(timeoutCts.Token);
                return input == null ? null : new ConversationTurn(input.Text, IsAutomation: false, null, input);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
            }
        }

        return null;
    }

    private static Message CreateAssistantMessage(AIResponse response)
    {
        var assistantMessage = new Message
        {
            Id = Guid.NewGuid().ToString(),
            Role = "assistant",
            Content = response.Text ?? string.Empty
        };

        if (!string.IsNullOrWhiteSpace(response.Reasoning))
        {
            assistantMessage.Parts.Add(new MessagePart
            {
                Id = Guid.NewGuid().ToString(),
                Type = "reasoning",
                Text = response.Reasoning
            });
        }

        foreach (var toolCall in response.ToolCalls)
        {
            assistantMessage.Parts.Add(new MessagePart
            {
                Id = Guid.NewGuid().ToString(),
                Type = "tool",
                Tool = toolCall.Tool,
                CallId = toolCall.Id,
                State = new ToolCallState
                {
                    Status = "pending",
                    Input = DeserializeToolArgumentsSafely(toolCall.Arguments)
                }
            });
        }

        return assistantMessage;
    }

    private static Message CreateToolMessage(ToolCallRequest toolCall, ToolResult result)
    {
        var contextResult = ToolResultContextSanitizer.SanitizeForConversation(toolCall.Tool, result);
        var toolMessage = new Message
        {
            Id = Guid.NewGuid().ToString(),
            Role = "tool",
            Content = contextResult.Output ?? string.Empty
        };

        toolMessage.Parts.Add(new MessagePart
        {
            Id = Guid.NewGuid().ToString(),
            Type = "tool",
            Tool = toolCall.Tool,
            CallId = toolCall.Id,
            State = new ToolCallState
            {
                Status = "completed",
                Input = DeserializeToolArgumentsSafely(toolCall.Arguments),
                Output = contextResult.Output,
                Title = contextResult.Title
            }
        });

        return toolMessage;
    }

    private static Message CreateToolErrorMessage(ToolCallRequest toolCall, Exception ex)
    {
        var toolMessage = new Message
        {
            Id = Guid.NewGuid().ToString(),
            Role = "tool",
            Content = $"Error: {ex.Message}"
        };

        toolMessage.Parts.Add(new MessagePart
        {
            Id = Guid.NewGuid().ToString(),
            Type = "tool",
            Tool = toolCall.Tool,
            CallId = toolCall.Id,
            State = new ToolCallState
            {
                Status = "error",
                Input = DeserializeToolArgumentsSafely(toolCall.Arguments),
                Error = ex.Message
            }
        });

        return toolMessage;
    }

    private async Task<Dictionary<string, JsonSchema>> GetToolSchemasAsync(IToolRegistry toolRegistry)
    {
        var toolIds = await toolRegistry.GetToolIdsAsync();
        var schemas = new Dictionary<string, JsonSchema>();
        var shouldExposeSecondOpinion = _appConfig.Providers.Values.Count(provider => provider.Enabled) > 1;

        foreach (var toolId in toolIds)
        {
            if (toolId == "get_second_opinion" && !shouldExposeSecondOpinion)
            {
                continue;
            }

            var tool = await toolRegistry.GetToolAsync(toolId);
            if (tool != null)
            {
                schemas[toolId] = tool.Parameters;
            }
        }

        return schemas;
    }

    private static Dictionary<string, object> DeserializeToolArgumentsSafely(string? arguments)
    {
        if (string.IsNullOrWhiteSpace(arguments))
        {
            return new();
        }

        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, object>>(arguments) ?? new();
        }
        catch (JsonException)
        {
            return new Dictionary<string, object>
            {
                ["_raw"] = arguments
            };
        }
    }

    /// <summary>
    /// Opens the provider setup as a shell page (no modal). The conversation
    /// loop awaits the page's Save / Use-Now close before creating the AI
    /// provider, so first-run setup stays interactive inside the normal shell.
    /// </summary>
    internal async Task<bool> OpenProviderSettingsAsync(AppShell shell, ChatPage chatConsole, bool isInitialSetup)
    {
        var tcs = new TaskCompletionSource<ProviderSettingsDialogResult?>(TaskCreationOptions.RunContinuationsAsynchronously);

        shell.Provider.Configure(
            () => (_appConfig, _configService.GetConfigPath(), isInitialSetup),
            async result =>
            {
                if (result.Saved && result.UpdatedConfig != null)
                {
                    if (!await _turns.TryActivateAsync(() =>
                    {
                        ApplyUpdatedConfig(result.UpdatedConfig, result.OriginalConfig);
                        return Task.CompletedTask;
                    }, _runtimeToken))
                    {
                        throw new InvalidOperationException("Stop the current turn and wait before saving providers.");
                    }
                    chatConsole.AddSystemMessage($"Provider settings saved. Active provider: {_appConfig.DefaultProvider}.");
                }
                else
                {
                    chatConsole.AddSystemMessage(isInitialSetup
                        ? "Provider setup was skipped. Open it again with /providers or the Settings page."
                        : "Provider settings were not changed.");
                }

                tcs.TrySetResult(result);
            });

        void OnClosed() => tcs.TrySetResult(null);
        shell.Provider.CloseRequested += OnClosed;
        try
        {
            shell.Navigate("providers");
            var result = await tcs.Task.WaitAsync(_runtimeToken);
            return result is { Saved: true, UpdatedConfig: not null };
        }
        finally
        {
            shell.Provider.CloseRequested -= OnClosed;
        }
    }

    private (AppConfig Config, ConnectionConfig Connection, SyslogConfig Syslog, string ConfigPath, DeviceIdentity? DeviceIdentity) BuildSettingsSnapshot()
    {
        var connectionConfig = _connectionConfigService!.LoadOrCreate();
        // Load syslog settings from database, or use defaults
        var savedSyslogConfig = ConfigDatabase.Instance.GetSyslogSettings();
        var syslogConfig = savedSyslogConfig ?? new SyslogConfig
        {
            SyslogEnabled = false,
            SyslogServerIp = "",
            SyslogServerPort = 514,
            SyslogMinimumSeverity = "Debug",
            SyslogAsyncLogging = true,
            SyslogIncludeTimestamp = true,
            SyslogIncludeSeverity = true,
            SyslogIncludeHostname = true,
            SyslogIncludeThreadId = true
        };

        return (_appConfig, connectionConfig, syslogConfig, _configService.GetConfigPath(), _deviceIdentityService?.LoadOrCreate());
    }

    /// <summary>
    /// Applies a saved settings result (provider config, connection config,
    /// syslog). Returns true when provider settings changed, so the caller can
    /// schedule a provider reload before the next turn.
    /// </summary>
    private async Task<bool> ApplySettingsResultAsync(ChatPage chatConsole, SettingsDialogResult result, AppShell? shell = null)
    {
        if (!result.Saved)
        {
            return false;
        }

        if (_peerStartup != null && result.ConnectionConfig is { Mode: not ConnectionMode.Slave })
            throw new InvalidOperationException("A scoped peer client must remain in Slave mode. No settings were saved.");

        var providerChanged = false;

        // Apply provider settings
        if (result.Config != null)
        {
            providerChanged = true;
            var previousTheme = _appConfig.Theme;
            ApplyUpdatedConfig(result.Config, result.OriginalConfig, result.PromptEdit);
            chatConsole.RefreshPermissionPolicy();
            chatConsole.AddSystemMessage($"Provider settings saved. Active provider: {_appConfig.DefaultProvider}.");

            // Phase 4: a theme change re-paints the whole shell immediately.
            if (!string.Equals(previousTheme, _appConfig.Theme, StringComparison.OrdinalIgnoreCase))
            {
                shell?.ReapplyTheme(_appConfig.Theme);
                chatConsole.AddSystemMessage($"Theme changed to {_appConfig.Theme}.");
            }
        }

        // Apply remote settings
        if (result.ConnectionConfig != null)
        {
            CliRelayCertificatePolicy.SaveConnection(_connectionConfigService ??= _serviceProvider.GetRequiredService<ConnectionConfigService>(),
                result.ConnectionConfig, result.RelayPinEdit);
            var modeDescription = result.ConnectionConfig.Mode switch
            {
                ConnectionMode.None => "Disabled",
                ConnectionMode.Master => $"Master (port {result.ConnectionConfig.Master.ListenPort})",
                ConnectionMode.Slave => $"Slave (connect to {result.ConnectionConfig.Slave.Server}:{result.ConnectionConfig.Slave.Port})",
                _ => "Unknown"
            };
            chatConsole.AddSystemMessage($"Remote settings saved. Mode: {modeDescription}.");
        }

        // Apply syslog settings
        if (result.SyslogConfig != null)
        {
            // Persist to database
            ConfigDatabase.Instance.SaveSyslogSettings(result.SyslogConfig);
            // Apply at runtime
            AutomatonDebug.UpdateConfig(result.SyslogConfig);
            chatConsole.AddSystemMessage(result.SyslogConfig.SyslogEnabled
                ? $"Syslog enabled: {result.SyslogConfig.SyslogServerIp}:{result.SyslogConfig.SyslogServerPort}"
                : "Syslog disabled.");
        }

        // Apply device identity (the name peers see for this machine). Persisted via
        // the shared DeviceIdentityService — same mechanism as the desktop Settings.
        if (result.DeviceIdentity != null && _deviceIdentityService != null)
        {
            var current = _deviceIdentityService.LoadOrCreate();
            var newName = result.DeviceIdentity.DeviceName?.Trim();
            if (!string.IsNullOrWhiteSpace(newName) &&
                !string.Equals(current.DeviceName, newName, StringComparison.Ordinal))
            {
                current.DeviceName = newName;
                _deviceIdentityService.Save(current);
                chatConsole.AddSystemMessage($"Device name set to '{newName}'. Reconnect peers to see the change.");
            }
        }

        chatConsole.AddSystemMessage("All settings saved. Some changes may require restart to take effect.");

        // Unrelated settings must not disconnect an active remote conversation.
        // HasConfigChanged includes the CLI's endpoint-scoped trust snapshot.
        if (_connectionCoordinator != null && _connectionCoordinator.HasConfigChanged())
        {
            await _connectionCoordinator.ApplyCurrentConfigAsync();
        }

        return providerChanged;
    }

    /// <summary>
    /// Runs a local/remote conversation switch without allowing two tree/device
    /// activations to mutate the shared context at the same time. Switching while a
    /// turn is active is refused; the user can cancel the turn and retry.
    /// </summary>
    private async Task RunConversationSwitchAsync(ChatPage chatConsole, Func<Task> operation, bool propagateFailure = false, CancellationToken? cancellationToken = null)
    {
        try
        {
            if (!await _turns.TryActivateAsync(async () =>
            {
                var scope = chatConsole.BeginConversationSwitch();
                try { await chatConsole.ReplySuggestionCompletion.WaitAsync(cancellationToken ?? _runtimeToken); await operation(); }
                finally { await chatConsole.EndConversationSwitchAsync(scope, cancellationToken ?? _runtimeToken); }
            }, cancellationToken ?? _runtimeToken))
            {
                if (propagateFailure) throw new InvalidOperationException("Stop the current turn and wait before changing the active conversation.");
                chatConsole.AddSystemMessage("A turn or chat switch is still running. Stop it and wait before switching chats.");
            }
        }
        catch (OperationCanceledException) when ((cancellationToken ?? _runtimeToken).IsCancellationRequested)
        {
            if (propagateFailure) throw;
        }
        catch (Exception ex)
        {
            Debug.LogError($"[CHAT] Switching failed: {ex.Message}");
            chatConsole.AddErrorMessage($"Could not switch chats: {ex.Message}");
            if (propagateFailure) throw;
        }
    }

    /// <summary>
    /// Applies a project/thread/device selection from the persistent tree pane.
    /// Top-level selections navigate the shell to the corresponding page.
    /// </summary>
    private async Task<IAIProvider> ApplyProjectsSelectionAsync(
        AppShell shell,
        ChatPage chatConsole,
        ToolContext context,
        IAIProvider aiProvider,
        ProjectsTreeSelection selection,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        AutomatonDebug.Log("[TREE] ApplyProjectsSelectionAsync: entry");

        if (chatConsole == null)
        {
            AutomatonDebug.LogError("[TREE] ApplyProjectsSelectionAsync: chatConsole is null, aborting");
            return aiProvider;
        }

        if (selection == null)
        {
            AutomatonDebug.LogError("[TREE] ApplyProjectsSelectionAsync: selection is null, aborting");
            return aiProvider;
        }

        // Handle top-level page navigation (Inbox / Goals / Devices / Settings).
        if (selection.IsTopLevel)
        {
            AutomatonDebug.Log($"[TREE] ApplyProjectsSelectionAsync: opening page '{selection.TopLevelAction}'");
            shell.Navigate(selection.TopLevelAction!);
            chatConsole.AddSystemMessage($"Opened {selection.TopLevelAction} page.");
            AutomatonDebug.Log("[TREE] ApplyProjectsSelectionAsync: exit, page opened");
            return aiProvider;
        }

        // Handle remote conversation selection (a chat thread living on a peer).
        if (_peerStartup != null)
        {
            if (selection.RemoteDeviceId == null) RequireLocalSession();
            RequireSelectedPeer(selection.RemoteDeviceId!);
            if (selection.RemoteStateId == null) { shell.RevealPeer(selection.RemoteDeviceId!); return aiProvider; }
        }
        if (!string.IsNullOrEmpty(selection.RemoteStateId) && !string.IsNullOrEmpty(selection.RemoteDeviceId))
        {
            AutomatonDebug.Log($"[TREE] ApplyProjectsSelectionAsync: switching to remote conversation {selection.RemoteStateId} on {selection.RemoteDeviceId}");
            aiProvider = await SwitchToRemoteConversationAsync(
                chatConsole, context, aiProvider,
                selection.RemoteDeviceId, selection.RemoteDeviceName,
                selection.RemoteStateId, selection.RemoteStateName, selection.RemoteWorkingDirectory, cancellationToken, selection.ProjectId);
            AutomatonDebug.Log("[TREE] ApplyProjectsSelectionAsync: exit, remote conversation switched");
            return aiProvider;
        }

        // Handle remote session selection
        if (!string.IsNullOrEmpty(selection.RemoteDeviceId))
        {
            AutomatonDebug.Log($"[TREE] ApplyProjectsSelectionAsync: switching to remote device {selection.RemoteDeviceId}");
            aiProvider = await SwitchToRemoteSessionAsync(chatConsole, context, aiProvider, selection.RemoteDeviceId, selection.RemoteDeviceName);
            AutomatonDebug.Log("[TREE] ApplyProjectsSelectionAsync: exit, remote session switched");
            return aiProvider;
        }

        // Handle local thread creation
        if (selection.IsCreateNewThread)
        {
            if (string.IsNullOrEmpty(selection.ProjectId))
            {
                AutomatonDebug.LogError("[TREE] ApplyProjectsSelectionAsync: create-new-thread with no project id, aborting");
                return aiProvider;
            }

            // Refuse a missing/invalid project folder before creating a chat row.
            CliConversationLocation.Resolve(ConfigDatabase.Instance, null, Environment.CurrentDirectory, selection.ProjectId);

            var created = await new CliWorkspaceService().CreateChatAsync(selection.ProjectId, token: cancellationToken);
            var newThreadId = created.ThreadId!;
            var newStateFilePath = created.StateId;
            AutomatonDebug.Log($"[TREE] ApplyProjectsSelectionAsync: created thread {newThreadId} in project {selection.ProjectId}");

            chatConsole.AddSystemMessage($"Created new thread: {newThreadId}");
            aiProvider = await SwitchToLocalThreadAsync(
                chatConsole,
                context,
                aiProvider,
                selection.ProjectId,
                newThreadId,
                newStateFilePath,
                selection.ProjectName,
                "New Chat");
            AutomatonDebug.Log("[TREE] ApplyProjectsSelectionAsync: exit, new thread opened");
            return aiProvider;
        }

        // Handle existing local thread selection
        if (string.IsNullOrEmpty(selection.StateFilePath) || string.IsNullOrEmpty(selection.ThreadId) || string.IsNullOrEmpty(selection.ProjectId))
        {
            AutomatonDebug.Log($"[TREE] ApplyProjectsSelectionAsync: discarding selection, project={selection.ProjectId}, thread={selection.ThreadId}, state={selection.StateFilePath}");
            return aiProvider;
        }

        AutomatonDebug.Log($"[TREE] ApplyProjectsSelectionAsync: switching to local thread {selection.ThreadId}");
        aiProvider = await SwitchToLocalThreadAsync(
            chatConsole,
            context,
            aiProvider,
            selection.ProjectId,
            selection.ThreadId,
            selection.StateFilePath,
            selection.ProjectName,
            selection.ThreadName);
        AutomatonDebug.Log("[TREE] ApplyProjectsSelectionAsync: exit, local thread switched");
        return aiProvider;
    }

    /// <summary>
    /// Performs a complete context switch to a local thread.
    /// This clears the current conversation state and loads the target thread.
    /// </summary>
    private async Task<IAIProvider> SwitchToLocalThreadAsync(
        ChatPage chatConsole,
        ToolContext context,
        IAIProvider aiProvider,
        string projectId,
        string threadId,
        string stateFilePath,
        string? projectName = null,
        string? threadName = null)
    {
        RequireLocalSession();
        // Load and validate the target before changing the current chat or its
        // persistence owner. A stale selection/missing folder must be recoverable.
        var target = new CliChat(stateFilePath, threadName ?? threadId, threadId, projectId, projectName, false);
        return await OpenLocalWithReportOwnershipAsync(chatConsole, context, target,
            () => CliLocalConversationActivation.PrepareAsync(ConfigDatabase.Instance, projectId, threadId, stateFilePath));
    }

    internal async Task<IAIProvider> SwitchToSavedChatAsync(ChatPage chatConsole, ToolContext context, string stateId)
    {
        RequireLocalSession();
        if (_workers?.IsRunningState(stateId) == true) throw new InvalidOperationException("This worker owns its running chat. Stop it and wait before opening its saved history.");
        var chat = new CliWorkspaceService().ResolveChat(stateId);
        return await OpenLocalWithReportOwnershipAsync(chatConsole, context, chat,
            () => CliLocalConversationActivation.PrepareAsync(ConfigDatabase.Instance, chat));
    }

    private async Task<IAIProvider> ActivateLocalChatAsync(ChatPage chatConsole, ToolContext context,
        CliLocalConversationActivation activation, CliChat chat, bool refreshSameChat = false)
    {
        RequireLocalSession();
        var savedState = activation.State;
        CliModelSelection? selection = null;
        IAIProvider aiProvider;
        string? notice = null;
        try
        {
            selection = CliModelSelection.Resolve(_appConfig, savedState?.SelectedProviderKey, savedState?.SelectedModelId, savedState?.ReasoningEffort);
            aiProvider = CreateProvider(selection);
        }
        catch (InvalidOperationException ex) when (RequiresProviderSetup(_appConfig))
        {
            aiProvider = new CliUnconfiguredProvider(ex.Message);
            notice = ex.Message;
        }
        if (!refreshSameChat) await _serviceProvider.GetRequiredService<IAutomatonControlService>().StopAsync();
        if (selection != null) ApplySelection(selection);
        else { _modelSelectionNotice = notice; _reasoningEffort = null; }
        _pendingProviderReload = false;

        _activeRemoteConversation = null;
        _activeRemoteSession = null;
        _persistenceService = activation.Persistence;
        chatConsole.RestoreLocalPermissionMode(savedState?.FullPermissionMode ?? false);
        if (refreshSameChat) chatConsole.ReloadConversationTranscript();
        else chatConsole.ClearConversation();
        if (_persistenceService.RecoveryNotice != null) chatConsole.AddSystemMessage(_persistenceService.RecoveryNotice);
        if (_modelSelectionNotice != null) chatConsole.AddSystemMessage(_modelSelectionNotice);
        ResetConversationContext(context);
        activation.Location.Apply(context);
        chatConsole.SetAttachmentFolder(context.Directory);
        context.SessionId = string.IsNullOrWhiteSpace(savedState?.SessionId) ? chat.ThreadId ?? Guid.NewGuid().ToString() : savedState.SessionId;
        context.ConversationStateId = chat.StateId;
        _workerReports.ResumeDeferred(new(chat.StateId, context.ProjectId));
        if (!refreshSameChat) chatConsole.SetAutomationEnabled(false);
        chatConsole.AddSystemMessage($"{(refreshSameChat ? "Refreshed" : "Opened")} {chat.Name}.");

        if (savedState != null && savedState.Messages.Count > 0)
        {
            chatConsole.AddSystemMessage($"Restored conversation from {savedState.LastSavedAt:MMMM dd, yyyy HH:mm}");
            chatConsole.AddSystemMessage($"  Session: {savedState.SessionId[..Math.Min(8, savedState.SessionId.Length)]}... | Messages: {savedState.Messages.Count}");

            // Update context with restored messages
            context.Messages.Clear();
            foreach (var msg in savedState.Messages)
            {
                context.Messages.Add(msg);
            }

            // Display restored messages to the user
            DisplayRestoredMessages(chatConsole, savedState);
        }
        else
        {
            chatConsole.AddSystemMessage("Starting fresh conversation for this thread.");
        }

        _currentProjectLabel = activation.Location.ProjectName ?? "Workspace";
        _currentThreadLabel = chat.Name;
        _conversationActivity.SetLoaded(chat.StateId);
        chatConsole.SetChatHeader(_currentThreadLabel, _currentProjectLabel,
            aiProvider is CliUnconfiguredProvider ? "(not configured)" : _llmConfig.Model, _reasoningEffort);
        UpdateModelChoices(chatConsole);

        // Step 5: Refresh UI indicators
        UpdateContextUsageIndicator(chatConsole, context);

        // Step 6: Reset compression mode for new thread
        if (!refreshSameChat)
        {
            _compressionMode = ConversationCompressionMode.Summary;
            chatConsole.SetCompressionMode(_compressionMode);
            chatConsole.AddSystemMessage($"Context compaction mode: {ContextCompressor.GetDisplayName(_compressionMode)}.");
        }

        return aiProvider;
    }

    internal void ConfigureWorkspacePages(AppShell shell, ToolContext context, Func<IAIProvider> currentProvider, Action<IAIProvider> setProvider)
    {
        _setLocalProvider = setProvider;
        if (_scheduler != null)
        {
            if (_calendarRunningHandler != null) _scheduler.TaskRunningChanged -= _calendarRunningHandler;
            _calendarRunningHandler = (taskId, running) => { ObserveCalendarRun(taskId, running); shell.Calendar.Refresh(); };
            _scheduler.TaskRunningChanged += _calendarRunningHandler;
        }
        shell.Chats.IsActiveChat = stateId => _persistenceService?.StateId == stateId;
        shell.Chats.OpenRequested = async chat =>
        {
            await RunConversationSwitchAsync(shell.Chat, async () =>
            {
                setProvider(await SwitchToSavedChatAsync(shell.Chat, context, chat.StateId));
                shell.Navigate("chat");
            }, propagateFailure: true);
        };
        shell.Search.OpenRequested = shell.History.OpenRequested = state => shell.Chats.OpenRequested!(new CliWorkspaceService().ResolveChat(state));
        CliPeerMemoryClient PeerMemory() => new(_remoteSessionService ?? throw new InvalidOperationException("Peer connections are initializing."));
        shell.Search.ResolvePeer = value => PeerMemory().Resolve(value);
        shell.Search.ReadPage = (request, token) => request.Peer is { } peer
            ? PeerMemory().SearchAsync(peer, request, token) : SearchPage.ReadLocalAsync(request, token);
        shell.History.ReadPage = (request, token) => request.Peer is { } peer
            ? PeerMemory().HistoryAsync(peer, request, token) : HistoryPage.ReadLocalAsync(request, token);
        shell.Search.PeerResumeRequested = shell.History.PeerResumeRequested = async request =>
        {
            var peer = request.Peer ?? throw new InvalidOperationException("An exact peer owner is required.");
            await RunConversationSwitchAsync(shell.Chat, async () =>
            {
                setProvider(await SwitchToRemoteConversationAsync(shell.Chat, context, currentProvider(), peer.DeviceId,
                    peer.Name, request.Target, request.DisplayName, workingDirectory: null));
                shell.Navigate("chat");
            }, propagateFailure: true);
        };
        shell.Projects.MutationHandler = shell.Chats.MutationHandler = shell.Goals.MutationHandler = shell.Calendar.MutationHandler = async (changedState, operation) =>
        {
            if (!await _turns.TryActivateAsync(async () =>
            {
                await operation();
                if (changedState != null && _persistenceService?.StateId == changedState)
                    setProvider(await SwitchToSavedChatAsync(shell.Chat, context, changedState));
                else if (_persistenceService != null && context.ProjectId != null)
                {
                    var project = ConfigDatabase.Instance.GetProject(context.ProjectId);
                    context.ProjectName = project?["Name"] as string ?? context.ProjectName;
                    _currentProjectLabel = context.ProjectName ?? "Workspace";
                    shell.Chat.SetChatHeader(_currentThreadLabel, _currentProjectLabel,
                        currentProvider() is CliUnconfiguredProvider ? "(not configured)" : _llmConfig.Model, _reasoningEffort);
                }
            }, _runtimeToken)) throw new InvalidOperationException("Stop the current turn and wait before changing workspace records.");
        };
        shell.Goals.FocusRequested = async (project, goal, token) =>
        {
            if (_persistenceService == null || _activeRemoteConversation != null || _activeRemoteSession != null)
                throw new InvalidOperationException("Select a local project chat before focusing a local goal.");
            if (context.ProjectId != project) throw new InvalidOperationException("Open a chat in this goal's project before focusing it.");
            token.ThrowIfCancellationRequested();
            await SaveConversationStateAsync(context);
            token.ThrowIfCancellationRequested();
            new CliGoalService().Focus(project, goal, _persistenceService.StateId);
        };
        shell.Calendar.OpenSourceRequested = state => shell.Chats.OpenRequested!(new CliWorkspaceService().ResolveChat(state));
        shell.Calendar.RunRequested = id =>
        {
            if (RequiresProviderSetup(_appConfig)) throw new InvalidOperationException("Configure an enabled provider before running scheduled work.");
            var scheduler = _scheduler ?? throw new InvalidOperationException("The scheduler is not running in this host.");
            if (!scheduler.IsRunning) scheduler.Start();
            return scheduler.RunNowAsync(id);
        };
        shell.Calendar.StopRequested = id =>
        {
            var scheduler = _scheduler ?? throw new InvalidOperationException("The scheduler is not running in this host.");
            if (!scheduler.IsTaskRunning(id)) throw new InvalidOperationException("This host does not own a running instance of that entry.");
            scheduler.StopRun(id);
        };
        shell.Inbox.SourceRequested = async (source, token) =>
        {
            await RunConversationSwitchAsync(shell.Chat, async () =>
            {
                token.ThrowIfCancellationRequested();
                var selected = source.Local
                    ? await SwitchToSavedChatAsync(shell.Chat, context, source.StateId)
                    : await SwitchToRemoteConversationAsync(shell.Chat, context, currentProvider(), source.DeviceId,
                        _deviceTopologyService?.Devices.FirstOrDefault(device => device.DeviceId == source.DeviceId)?.DeviceName ?? source.DeviceId,
                        source.StateId, "Alert source", null);
                setProvider(selected); shell.Navigate("chat");
            }, propagateFailure: true);
        };
    }

    /// <summary>
    /// Performs a complete context switch to a remote session.
    /// This clears the current conversation state and loads the remote session.
    /// </summary>
    private CliPeerTarget ActiveMemoryPeer()
        => _activeRemoteConversation is { } chat ? new(chat.DeviceId, chat.DeviceName)
            : _activeRemoteSession is { } session ? new(session.DeviceId, session.DeviceName)
            : throw new InvalidOperationException("Select a peer chat/session first, or choose a device with d on Search.");

    private async Task<IAIProvider> SwitchToRemoteSessionAsync(
        ChatPage chatConsole,
        ToolContext context,
        IAIProvider aiProvider,
        string remoteDeviceId,
        string? remoteDeviceName)
    {
        RequireLocalSession();
        if (_remoteSessionService == null)
        {
            throw new InvalidOperationException("Remote session service is not available.");
        }
        _remoteSessionService.OpenSession(remoteDeviceId, remoteDeviceName ?? remoteDeviceId);
        await _serviceProvider.GetRequiredService<IAutomatonControlService>().StopAsync();
        // This is a remote command session, never a local LLM conversation.
        _activeRemoteConversation = null;
        _activeRemoteSession = (remoteDeviceId, remoteDeviceName ?? remoteDeviceId);
        chatConsole.SetPeerPermissionOwner(true);
        chatConsole.SetNamedModelChoices([], emptyLabel: "Managed on peer");
        ClearLocalOwnership(context);

        // Step 1: Clear the conversation display
        chatConsole.ClearConversation();

        // Step 2: Reset the conversation context
        chatConsole.SetAttachmentFolder(Environment.CurrentDirectory);
        ResetConversationContext(context);
        context.SessionId = remoteDeviceId;

        // Step 3: Open or get the remote session
        var session = _remoteSessionService?.GetSessionByRemoteDeviceId(remoteDeviceId);
        if (session == null)
        {
            // Open a new session for this remote device
            _remoteSessionService?.OpenSession(remoteDeviceId, remoteDeviceName ?? remoteDeviceId);
            session = _remoteSessionService?.GetSessionByRemoteDeviceId(remoteDeviceId);
        }

        chatConsole.AddSystemMessage($"Connected to remote session: {remoteDeviceName ?? remoteDeviceId} ({remoteDeviceId})");

        if (session != null && session.Messages.Count > 0)
        {
            chatConsole.AddSystemMessage($"Session has {session.Messages.Count} messages.");

            // Display session messages to the user
            foreach (var msg in session.Messages)
            {
                // Direction is "incoming", "outgoing", or "system"
                if (msg.Direction == "outgoing")
                {
                    chatConsole.AddUserMessage(msg.Text);
                }
                else if (msg.Direction == "incoming")
                {
                    chatConsole.AddAssistantMessage(msg.Text);
                }
                // Skip system messages
            }
        }
        else
        {
            chatConsole.AddSystemMessage("Starting fresh conversation for this remote session.");
        }

        _currentProjectLabel = "Remote";
        _currentThreadLabel = remoteDeviceName ?? remoteDeviceId;
        chatConsole.SetChatHeader(remoteDeviceName ?? remoteDeviceId, "Remote", "commands", null);
        chatConsole.AddSystemMessage("Remote command session active. Enter 'help' for commands available on the peer.");
        chatConsole.SetAutomationEnabled(false);

        // Step 4: Refresh UI indicators
        UpdateContextUsageIndicator(chatConsole, context);

        // Step 5: Reset compression mode for new session
        _compressionMode = ConversationCompressionMode.Summary;
        chatConsole.SetCompressionMode(_compressionMode);
        chatConsole.AddSystemMessage($"Context compaction mode: {ContextCompressor.GetDisplayName(_compressionMode)}.");

        return aiProvider;
    }

    /// <summary>
    /// Switches the chat to a specific conversation thread that lives on a
    /// connected peer device ("remote chat"). Loads the peer's transcript via a
    /// get_conversation RPC and routes subsequent user turns through
    /// <see cref="IRemoteConversationService"/> (the same client the desktop
    /// uses) until the user switches away. The 1:1 remote *session* path
    /// (<see cref="SwitchToRemoteSessionAsync"/>) is left untouched.
    /// </summary>
    internal async Task<IAIProvider> SwitchToRemoteConversationAsync(
        ChatPage chatConsole,
        ToolContext context,
        IAIProvider aiProvider,
        string remoteDeviceId,
        string? remoteDeviceName,
        string stateId,
        string? displayName,
        string? workingDirectory,
        CancellationToken cancellationToken = default,
        string? advertisedProjectId = null)
    {
        RequireSelectedPeer(remoteDeviceId);
        var token = cancellationToken.CanBeCanceled ? cancellationToken : _runtimeToken;
        token.ThrowIfCancellationRequested();
        var threadName = string.IsNullOrWhiteSpace(displayName) ? "Remote chat" : displayName;
        var deviceLabel = string.IsNullOrWhiteSpace(remoteDeviceName) ? remoteDeviceId : remoteDeviceName;

        // Fetch the peer's transcript for display.
        var transcript = await (_remoteConversations ?? throw new InvalidOperationException("Remote conversations are not initialized."))
            .FetchAsync(remoteDeviceId, deviceLabel, stateId, threadName, token, workingDirectory, advertisedProjectId: advertisedProjectId);
        var folder = string.IsNullOrWhiteSpace(transcript.Directory) ? workingDirectory : transcript.Directory;
        if (string.IsNullOrWhiteSpace(folder)) throw new InvalidOperationException("The peer did not provide an execution folder. Open the chat on its owning device first.");
        token.ThrowIfCancellationRequested();
        await _serviceProvider.GetRequiredService<IAutomatonControlService>().StopAsync();
        token.ThrowIfCancellationRequested();
        ClearLocalOwnership(context);
        _activeRemoteSession = null;
        chatConsole.ClearConversation();
        chatConsole.SetAttachmentFolder(Environment.CurrentDirectory);
        ResetConversationContext(context);
        context.SessionId = stateId;
        chatConsole.SetAutomationEnabled(false);
        _activeRemoteConversation = new ActiveRemoteConversation(
            remoteDeviceId,
            deviceLabel,
            transcript.StateId,
            threadName,
            folder,
            Guid.NewGuid(), transcript);
        ApplyRemoteTranscript(chatConsole, _activeRemoteConversation, transcript, freshRead: true);

        _currentProjectLabel = deviceLabel;
        _currentThreadLabel = threadName;
        chatConsole.AddSystemMessage("Remote conversation active — messages are sent to the peer device (local tools are not used).");
        chatConsole.SetPeerSelectionRequired(false);
        return aiProvider;
    }

    private void OnRemoteConversationUpdated(object? sender, RemoteConversationUpdatedEnvelope update)
    {
        var remote = _activeRemoteConversation;
        if (_runtimeToken.IsCancellationRequested || remote == null || update.SourceDeviceId != remote.DeviceId ||
            !(update.StateId == remote.StateId || update.StateId == remote.Transcript.SessionId)) return;
        if (update.IsStreamingFinal != true && update.Messages.Count == 0 && update.Revision <= remote.Transcript.Revision &&
            (update.IsProcessing == null || update.IsProcessing == remote.Transcript.IsProcessing)) return;
        if (Interlocked.Exchange(ref _remoteRefreshPending, 1) == 0) _remoteRefreshTimer?.Change(250, Timeout.Infinite);
    }

    private bool ApplyRemoteTranscript(ChatPage chat, ActiveRemoteConversation selected, RemoteConversationTranscript transcript, bool freshRead)
    {
        var current = _activeRemoteConversation;
        if (current?.BindingId != selected.BindingId) return false;
        if (!freshRead && transcript.Revision < current.Transcript.Revision) return false;
        var reset = freshRead && transcript.Revision < current.Transcript.Revision;
        _activeRemoteConversation = current with { Transcript = transcript,
            WorkingDirectory = string.IsNullOrWhiteSpace(transcript.Directory) ? current.WorkingDirectory : transcript.Directory };
        chat.ReplaceTranscript(CliRemoteConversationClient.Messages(transcript));
        chat.SetChatHeader(current.DisplayName, current.DeviceName, transcript.ResolvedModelId ?? transcript.SelectedModelId ?? "peer default", transcript.ReasoningEffort);
        chat.SetRemoteContextUsage(transcript.ContextUsage);
        chat.SetPeerPermissionOwner(true);
        var options = CliRemoteModelSettings.Options(transcript);
        var activeOption = CliRemoteModelSettings.Current(transcript);
        chat.SetNamedModelChoices(options.Select(option => (CliRemoteModelSettings.Id(current.BindingId, option),
            string.IsNullOrWhiteSpace(option.Label) ? option.IsDefault ? "Peer default" : $"{option.ProviderKey}: {option.ModelId}" : option.Label)).ToList(),
            activeOption == null ? null : CliRemoteModelSettings.Id(current.BindingId, activeOption),
            emptyLabel: $"{(string.IsNullOrWhiteSpace(transcript.ResolvedModelId) ? string.IsNullOrWhiteSpace(transcript.SelectedModelId) ? "Peer default" : transcript.SelectedModelId : transcript.ResolvedModelId)} (managed on peer)");
        if (!string.IsNullOrWhiteSpace(transcript.ModelSubstitutionReason)) chat.AddSystemMessage(transcript.ModelSubstitutionReason);
        if (reset) chat.AddSystemMessage("The peer's revision changed after a restart or restore. Reloaded its current transcript; no input was replayed.");
        return true;
    }

    internal Task SelectRemoteModelAsync(ChatPage chat, string choiceId)
        => ChangeRemoteSettingsAsync(chat, selected =>
        {
            var choice = CliRemoteModelSettings.Choice(selected.Transcript, selected.BindingId, choiceId);
            return new SessionInputBody
            {
                SelectedProviderKey = choice.ProviderKey ?? "", SelectedModelId = choice.ModelId ?? "",
                ReasoningEffort = "" // A new model must not inherit the previous model's ladder.
            };
        });

    internal Task CycleRemoteEffortAsync(ChatPage chat)
        => ChangeRemoteSettingsAsync(chat, selected => new SessionInputBody { ReasoningEffort = CliRemoteModelSettings.NextEffort(selected.Transcript) });

    private async Task ChangeRemoteSettingsAsync(ChatPage chat, Func<ActiveRemoteConversation, SessionInputBody> build)
    {
        if (!await _turns.TryActivateAsync(async () =>
        {
            var selected = _activeRemoteConversation ?? throw new InvalidOperationException("Select a peer conversation first.");
            var client = _remoteConversations ?? throw new InvalidOperationException("Peer conversation settings are unavailable.");
            if (selected.Transcript.IsProcessing) throw new InvalidOperationException("Wait for the peer turn to finish before changing its model settings.");
            var input = build(selected);
            input.Kind = SessionInputBody.KindConversationConfigure;
            input.StateId = selected.StateId;
            input.DisplayName = selected.DisplayName;
            input.FallbackWorkingDirectory = selected.WorkingDirectory;
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(_runtimeToken);
            chat.SetModelCancellation(stop);
            chat.SetAssistantBusy(true, "Updating peer settings");
            try
            {
                var transcript = await client.ConfigureAsync(selected.DeviceId, selected.DeviceName, input, stop.Token);
                if (!ApplyRemoteTranscript(chat, selected, transcript, freshRead: false))
                    await ReconcileRemoteAsync(chat, selected, _runtimeToken);
            }
            catch
            {
                // Configuration might have been saved before the connection or
                // cancellation ended the reply. Read once; never replay a mutation.
                await ReconcileRemoteAsync(chat, selected, _runtimeToken);
                throw;
            }
            finally
            {
                chat.SetModelCancellation(null);
                chat.SetAssistantBusy(false);
                chat.SetTransientStatus(null);
            }
        }, _runtimeToken)) throw new InvalidOperationException("Stop the current turn and wait before changing peer model settings.");
    }

    private async Task ReconcileRemoteAsync(ChatPage chat, ActiveRemoteConversation selected, CancellationToken token)
    {
        if (_activeRemoteConversation?.BindingId != selected.BindingId || _remoteConversations == null) return;
        try
        {
            var transcript = await _remoteConversations.FetchAsync(selected.DeviceId, selected.DeviceName, selected.StateId,
                selected.DisplayName, token, timeout: TimeSpan.FromSeconds(3));
            ApplyRemoteTranscript(chat, selected, transcript, freshRead: true);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            chat.AddErrorMessage($"Peer transcript is unconfirmed: {ex.Message} Reopen or refresh it before retrying uncertain work.");
        }
    }

    /// <summary>
    /// Routes one user turn to the selected peer through the existing remote-session
    /// streaming protocol. This must never fall back to the local conversation engine.
    /// </summary>
    internal async Task<List<ChatAttachment>> PreparePeerAttachmentsAsync(IReadOnlyList<string> paths, CancellationToken token)
    {
        var selected = _activeRemoteConversation ?? throw new InvalidOperationException("Attachments require a saved peer conversation, rather than a command session. No input was sent.");
        var fresh = await (_remoteConversations ?? throw new InvalidOperationException("Remote conversations are not initialized."))
            .FetchAsync(selected.DeviceId, selected.DeviceName, selected.StateId, selected.DisplayName, token);
        if (fresh.AttachmentCapabilities is not { Version: 1 })
            throw new InvalidOperationException("The peer has not advertised bounded attachment support. Update the owning host first. No input was sent.");
        var attachments = await CliAttachments.PrepareAsync(paths, Environment.CurrentDirectory, token);
        RemoteAttachmentPolicy.Validate(attachments, fresh.AttachmentCapabilities);
        if (_activeRemoteConversation?.BindingId != selected.BindingId) throw new InvalidOperationException("The selected peer chat changed during attachment preparation. No input was sent.");
        token.ThrowIfCancellationRequested();
        return attachments;
    }

    internal async Task ProcessRemoteConversationTurnAsync(ChatPage chatConsole, string text, CancellationToken cancellationToken,
        List<ChatAttachment>? attachments = null, Action? onDispatch = null)
    {
        GuardReadOnlyPeerSend();
        if (_activeRemoteConversation is not { } remote)
        {
            return;
        }

        chatConsole.AddUserMessage(text + (attachments?.Count > 0 ? "\n[Attached: " + string.Join(", ", attachments.Select(item => item.FileName)) + "]" : string.Empty));

        var remoteSessions = _remoteSessionService;
        if (remoteSessions == null)
        {
            chatConsole.AddErrorMessage("Remote session service is not available.");
            return;
        }

        chatConsole.BeginAssistantStream();

        try
        {
            var input = RemoteConversationRequestFactory.CreateStreamingSend(
                remote.StateId,
                remote.DisplayName,
                remote.WorkingDirectory,
                text,
                SystemPrompt, attachments, remote.Transcript.PromptProtocolVersion);

            cancellationToken.ThrowIfCancellationRequested();
            onDispatch?.Invoke();
            var result = await _remoteInteractions!.RunAsync(remote.DeviceId, input, token => remoteSessions.QueryStreamingAsync(
                remote.DeviceId,
                remote.DeviceName,
                input,
                onTextDelta: delta =>
                {
                    if (!string.IsNullOrEmpty(delta))
                    {
                        chatConsole.AppendAssistantStream(delta);
                    }
                },
                onStreamEvent: streamEvent =>
                {
                    if (streamEvent == null)
                    {
                        return;
                    }

                    // Surface tool activity / errors as transient status lines; text
                    // deltas arrive separately via onTextDelta.
                    switch (streamEvent.Kind?.ToLowerInvariant())
                    {
                        case "tool_call":
                        case "tool_call_started" when !string.IsNullOrWhiteSpace(streamEvent.ToolName):
                            chatConsole.SetTransientStatus($"Tool: {streamEvent.ToolName}");
                            break;
                        case "tool_result":
                        case "tool_call_completed" when !string.IsNullOrWhiteSpace(streamEvent.ToolName):
                            chatConsole.SetTransientStatus($"Tool finished: {streamEvent.ToolName}");
                            break;
                        case "error":
                        case "tool_call_failed" when !string.IsNullOrWhiteSpace(streamEvent.ErrorMessage):
                            chatConsole.SetTransientStatus($"Remote error: {streamEvent.ErrorMessage}");
                            break;
                    }
                },
                recordInSession: false,
                cancellationToken: token), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            if (!result.Success)
            {
                chatConsole.CommitAssistantStream(null);
                throw new InvalidOperationException($"Remote conversation failed: {result.Output}");
            }

            var transcript = CliRemoteConversationClient.Parse(result.Output, remote.StateId);
            if (!ApplyRemoteTranscript(chatConsole, remote, transcript, freshRead: false))
                await ReconcileRemoteAsync(chatConsole, remote, _runtimeToken);
        }
        catch (OperationCanceledException)
        {
            chatConsole.CommitAssistantStream(null);
            if (!_runtimeToken.IsCancellationRequested) await ReconcileRemoteAsync(chatConsole, remote, _runtimeToken);
            throw;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[REMOTE] remote conversation turn failed: {ex.Message}");
            chatConsole.CommitAssistantStream(null);
            if (!_runtimeToken.IsCancellationRequested) await ReconcileRemoteAsync(chatConsole, remote, _runtimeToken);
            throw;
        }
        finally
        {
            var passive = _activeRemoteConversation?.Transcript;
            chatConsole.SetTransientStatus(passive?.IsProcessing == true ? passive.StatusText ?? "Peer busy" : null);
        }
    }

    private void ClearLocalOwnership(ToolContext context)
    {
        _persistenceService = null;
        _conversationActivity.SetLoaded(null);
        context.ConversationStateId = null;
        context.ProjectId = null;
        context.ProjectName = null;
        context.ProjectPath = null;
        context.Directory = string.Empty;
        context.Worktree = string.Empty;
    }

    /// <summary>Renders one transcript message into the chat page (roles user/assistant).</summary>
    private static void RenderRemoteMessage(ChatPage chatConsole, Core.Interfaces.Message message)
    {
        if (message == null || string.IsNullOrWhiteSpace(message.Content))
        {
            return;
        }

        switch (message.Role?.ToLowerInvariant())
        {
            case "user":
                chatConsole.AddUserMessage(message.Content);
                break;
            case "assistant":
                chatConsole.AddAssistantMessage(message.Content);
                break;
        }
    }

    private IAIProvider CreateAiProvider()
    {
        return CreateAiProviderWithEffort();
    }
    /// <summary>
    /// Creates the active AI provider, applying the current per-conversation
    /// reasoning effort (if any) to the provider's request parameters.
    /// </summary>
    private IAIProvider CreateAiProviderWithEffort()
    {
        var selection = CliModelSelection.Resolve(_appConfig, _llmConfig.Provider, _llmConfig.Model, _reasoningEffort);
        var provider = CreateProvider(selection);
        ApplySelection(selection);
        return provider;
    }

    /// <summary>
    /// Applies a conversation state's stored provider/model/effort to the active
    /// configuration. Provider creation completes before changing live selection.
    /// </summary>
    internal IAIProvider ApplyConversationModelAndEffort(Core.Models.ConversationState? state, IAIProvider? aiProvider)
    {
        var selection = CliModelSelection.Resolve(_appConfig, state?.SelectedProviderKey, state?.SelectedModelId, state?.ReasoningEffort);
        var provider = CreateProvider(selection);
        ApplySelection(selection);
        return provider;
    }

    private IAIProvider CreateProvider(CliModelSelection selection)
        => _serviceProvider.GetRequiredService<IProviderFactory>().CreateProvider(selection.ProviderKey,
            ReasoningEffortSettings.ApplyTo(selection.Provider, selection.Effort));

    private void ApplySelection(CliModelSelection selection)
    {
        _llmConfig.Provider = selection.ProviderKey;
        _llmConfig.Model = selection.ModelId;
        _reasoningEffort = selection.Effort;
        _modelSelectionNotice = selection.Notice;
    }

    internal async Task<IAIProvider> SelectConversationModelAsync(ToolContext context, CliModelSelection selection)
    {
        var provider = CreateProvider(selection);
        using var lease = await BeginLocalConversationMutationAsync(context, _runtimeToken);
        var state = CreateConversationState(context);
        state.SelectedProviderKey = selection.ProviderKey;
        state.SelectedModelId = selection.ModelId;
        state.ReasoningEffort = selection.Effort;
        state.CompressionSettings = new ConversationCompressionSettings
        {
            ContextLimitTokens = selection.ContextTokens,
            RecentMessagesToKeep = _llmConfig.RecentMessagesToKeep,
            SummaryMaxCharacters = _llmConfig.SummaryMaxCharacters
        };
        if (!await _persistenceService!.SaveStateAsync(state))
            throw new IOException("The model selection could not be saved. The active model was not changed.");
        ApplySelection(selection);
        return provider;
    }

    private IAIProvider ThinkingSuppressedProvider(IAIProvider current)
    {
        if (!_appConfig.Providers.TryGetValue(_llmConfig.Provider, out var provider)) return current;
        return _serviceProvider.GetRequiredService<IProviderFactory>().CreateProvider(_llmConfig.Provider,
            ReasoningEffortSettings.ApplyTo(provider, ReasoningEffortSettings.None));
    }

    private void UpdateModelChoices(ChatPage chat)
        => chat.SetModelChoices(_appConfig.Providers.Where(item => item.Value.Enabled).Select(item =>
            (item.Key, item.Key == _llmConfig.Provider ? _llmConfig.Model : ConversationModelResolver.ResolveProviderModelId(_appConfig, item.Key, item.Value)))
            .ToList(), _llmConfig.Provider);

    internal void ConfigureModelPage(ModelsPage page, Func<string, Task> select)
    {
        page.Configure(() => _appConfig, select);
        page.ConfigurePeer(() =>
        {
            var remote = _activeRemoteConversation;
            if (remote == null) return _activeRemoteSession == null ? null : [];
            var current = CliRemoteModelSettings.Current(remote.Transcript);
            return CliRemoteModelSettings.Options(remote.Transcript).Select(option => new ModelsPage.PeerChoice(
                CliRemoteModelSettings.Id(remote.BindingId, option),
                string.IsNullOrWhiteSpace(option.Label) ? option.IsDefault ? "Peer default" : $"{option.ProviderKey}: {option.ModelId}" : option.Label,
                ReferenceEquals(current, option))).ToList();
        });
    }

    internal void ConfigureMcpPage(AppShell shell)
    {
        var registry = _serviceProvider.GetRequiredService<IToolRegistry>();
        _mcpHost ??= new CliMcpHost(registry);
        shell.Mcp.Configuration = new CliMcpConfiguration(_configService, _appConfig);
        shell.Mcp.Host = _mcpHost;
        shell.Mcp.Registry = registry;
        shell.Mcp.MutationHandler = async (_, operation) =>
        {
            if (!await _turns.TryActivateAsync(operation, _runtimeToken))
                throw new InvalidOperationException("Stop the current turn and wait before changing or testing local MCP servers.");
        };
    }

    private void ApplyUpdatedConfig(AppConfig updatedConfig, AppConfig? originalConfig = null, CliPromptTemplateEdit? promptEdit = null)
    {
        // Persist first: conflicts or a failed write must not alter live settings.
        CliConfigurationEdit.Save(_configService, _appConfig, originalConfig ?? _appConfig, updatedConfig, promptEdit);
        if (_scheduler is { IsRunning: false } && !RequiresProviderSetup(_appConfig)) _scheduler.Start();
    }

    private static bool RequiresProviderSetup(AppConfig config)
    {
        var selection = ConversationModelResolver.ResolveDefault(config);
        return !selection.ProviderConfig.Enabled || selection.ModelId == ConversationModelResolver.UnknownModelId;
    }

    private sealed record ConversationTurn(string Text, bool IsAutomation, string? SystemMessage, CliComposerInput? Input = null,
        CliWorkerReport? WorkerReport = null)
    {
        internal bool IsUserInput => !IsAutomation && WorkerReport == null;
    }
    private readonly record struct SlashCommandOutcome(SlashCommandResult Result, bool ReloadProvider);
    private enum SlashCommandResult
    {
        NotHandled,
        Handled,
        Exit
    }


    /// <summary>
    /// Loads the conversation state from disk if it exists.
    /// </summary>
    private async Task<Core.Models.ConversationState?> LoadConversationStateAsync()
    {
        if (_persistenceService == null)
        {
            return null;
        }

        return await _persistenceService.LoadStateAsync();
    }

    /// <summary>
    /// Saves the current conversation state to disk.
    /// </summary>
    private async Task SaveConversationStateAsync(ToolContext context)
    {
        if (_persistenceService == null)
        {
            return;
        }

        using var lease = await BeginLocalConversationMutationAsync(context, _runtimeToken);
        var state = CreateConversationState(context);

        if (!await _persistenceService.SaveStateAsync(state))
        {
            throw new IOException("The conversation could not be saved. Completed work may be unsaved; check the database and logs.");
        }
    }

    private ConversationState CreateConversationState(ToolContext context)
    {
        var state = _persistenceService!.CreateState(context);
        if (_permissionChat != null) state.FullPermissionMode = _permissionChat.FullPermissionMode;
        state.SelectedProviderKey = _llmConfig.Provider;
        state.SelectedModelId = _llmConfig.Model;
        state.ReasoningEffort = _reasoningEffort;
        state.CompressionSettings = new Core.Services.ConversationCompressionSettings
            {
                ContextLimitTokens = ActiveCompressionSettings.ContextLimitTokens,
                RecentMessagesToKeep = ActiveCompressionSettings.RecentMessagesToKeep,
                SummaryMaxCharacters = ActiveCompressionSettings.SummaryMaxCharacters
            };
        return state;
    }

    public void RequestStop() => _shutdown.Cancel();

    internal void InitializeSearchIndex(ChatPage page, SearchIndexerOptions? options = null, Func<IEmbeddingClient?>? createEmbeddings = null)
    {
        _shutdown.Token.ThrowIfCancellationRequested();
        // configcli.search.db belongs to this profile even when connection mode
        // is standalone or slave. Batch/management commands never call this.
        SearchDatabase.ConfigureWritable();
        if (_semanticBinding == null)
        {
            var client = createEmbeddings != null ? createEmbeddings() : SemanticSearchSetup.TryCreateClient();
            _ownedEmbeddings = client == null ? null : new CliEmbeddingClient(client, _hostedWork);
            _semanticBinding = ConversationSearchService.UseSemanticSearch(_ownedEmbeddings);
        }
        var previous = SearchIndexer.Current;
        var indexer = SearchIndexer.StartInThisProcess(options, _ownedEmbeddings);
        if (previous == null) _ownedSearchIndexer = indexer;
        page.AddSystemMessage(indexer != null
            ? "Search index maintained for this CLI profile."
            : "The local search index has another writer; fresh searches may be unavailable.");
    }

    public ValueTask DisposeAsync()
    {
        TaskCompletionSource? completion = null; Task dispose;
        lock (_disposeLock)
        {
            if (_disposeTask == null) { completion = new(TaskCreationOptions.RunContinuationsAsynchronously); _disposeTask = completion.Task; }
            dispose = _disposeTask;
        }
        if (completion != null) _ = FinishDisposalAsync(completion);
        return new(dispose);
    }

    private async Task FinishDisposalAsync(TaskCompletionSource completion)
    {
        try { await DisposeCoreAsync().ConfigureAwait(false); completion.TrySetResult(); }
        catch (Exception ex) { completion.TrySetException(ex); }
    }

    private async Task DisposeCoreAsync()
    {
        var cleanupErrors = new List<Exception>();
        async Task Cleanup(Func<Task> action)
        {
            try { await action().ConfigureAwait(false); }
            catch (Exception ex) { cleanupErrors.Add(ex); }
        }
        _hostedWork.StopAccepting();
        await Cleanup(() => { _shutdown.Cancel(); return Task.CompletedTask; });
        await Cleanup(() => { _scheduler?.Stop(); return Task.CompletedTask; });
        // Stop native trees before waiting for turns that may be blocked on their output.
        if (_processHost != null) await Cleanup(() => _processHost.DisposeAsync().AsTask());
        if (_workers != null) await Cleanup(() => _workers.DisposeAsync().AsTask());
        if (_inactiveReports != null) await Cleanup(() => _inactiveReports.DisposeAsync().AsTask());
        await Cleanup(() => _turns.DrainAsync());
        await Cleanup(() => _hostedWork.DisposeAsync().AsTask());
        if (_scheduler != null && _calendarRunningHandler != null) _scheduler.TaskRunningChanged -= _calendarRunningHandler;
        _remoteRefreshTimer?.Dispose();
        if (_inboxBridge != null)
        {
            _serviceProvider.GetRequiredService<CliMasterServerService>().LocalEnvelopeReceived -= _inboxBridge.OnInbound;
            _serviceProvider.GetRequiredService<SlaveConnectionService>().EnvelopeReceived -= _inboxBridge.OnInbound;
            _inboxBridge.Dispose();
        }
        _providerShareImport?.Dispose();
        if (_remoteSessionService != null)
        {
            _remoteSessionService.ConversationUpdatedReceived -= OnRemoteConversationUpdated;
            if (_remoteInteractions != null)
            {
                _remoteSessionService.OutboundMessageCreated -= _remoteInteractions.OnOutbound;
                _serviceProvider.GetRequiredService<CliMasterServerService>().LocalEnvelopeReceived -= _remoteInteractions.OnInbound;
                _serviceProvider.GetRequiredService<SlaveConnectionService>().EnvelopeReceived -= _remoteInteractions.OnInbound;
                _remoteInteractions.Dispose();
            }
        }
        if (_connectionCoordinator != null)
        {
            await Cleanup(async () =>
            {
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await _serviceProvider.GetRequiredService<CliMasterServerService>().StopAsync(stop.Token);
            });
            await Cleanup(async () =>
            {
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await _serviceProvider.GetRequiredService<SlaveConnectionService>().StopAsync(stop.Token);
            });
        }
        if (_mcpHost != null) await Cleanup(() => _mcpHost.DisposeAsync().AsTask());
        await Cleanup(() => _socketQueue.DisposeAsync().AsTask());
        if (_ownedSearchIndexer != null) await Cleanup(() => _ownedSearchIndexer.StopAsync());
        await Cleanup(() => { _semanticBinding?.Dispose(); return Task.CompletedTask; });
        await Cleanup(() => { _ownedEmbeddings?.Dispose(); return Task.CompletedTask; });
        await Cleanup(() => _serviceProvider.DisposeAsync().AsTask());
        _shutdown.Dispose();
        if (cleanupErrors.Count != 0) throw new AggregateException("CLI shutdown could not verify all cleanup.", cleanupErrors);
    }


    /// <summary>
    /// Displays restored conversation messages to the user
    /// </summary>
    private void DisplayRestoredMessages(ChatPage chatConsole, Core.Models.ConversationState savedState)
    {
        var restoredCount = 0;
        
        foreach (var message in savedState.Messages)
        {
            if (message.Role == "system") continue; // Skip system message
            
            if (message.Role == "user")
            {
                chatConsole.AddUserMessage(message.Content);
                restoredCount++;
            }
            else if (message.Role == "assistant")
            {
                // Add assistant message
                if (!string.IsNullOrWhiteSpace(message.Content))
                {
                    chatConsole.AddAssistantMessage(message.Content);
                    restoredCount++;
                }
                
                // Check for tool calls in assistant message
                foreach (var part in message.Parts)
                {
                    if (part.Type == "tool" && !string.IsNullOrEmpty(part.Tool))
                    {
                        var toolArgs = part.State?.Input;
                        var argsDisplay = toolArgs != null && toolArgs.Any() 
                            ? $"Arguments: {System.Text.Json.JsonSerializer.Serialize(toolArgs)}"
                            : "No arguments";
                        chatConsole.AddToolMessage($"Tool: {part.Tool} - {argsDisplay}");
                    }
                    else if (part.Type == "reasoning" && !string.IsNullOrWhiteSpace(part.Text))
                    {
                        chatConsole.AddToolMessage($"Reasoning: {Truncate(part.Text, 200)}");
                    }
                }
            }
            else if (message.Role == "tool")
            {
                // Add tool result message
                var toolName = message.Parts.FirstOrDefault()?.Tool ?? "unknown";
                var output = Truncate(message.Content, 500);
                chatConsole.AddToolMessage($"{toolName}: {output}");
            }
        }
        
        chatConsole.AddSystemMessage($"   Messages restored: {restoredCount}");
    }
    
    private static string Truncate(string? text, int maxLength)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        return text.Length > maxLength ? text.Substring(0, maxLength) + "..." : text;
    }

}
