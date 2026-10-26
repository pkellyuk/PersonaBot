using System;
using System.Collections.Concurrent;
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
using Automaton.Tools.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Debug = Automaton.Core.Services.AutomatonDebug;

namespace Automaton.Cli.Services;

public class Application
{
    private readonly IServiceProvider _serviceProvider;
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
    private Core.Services.ConversationPersistenceService? _persistenceService;

    // Per-conversation model/effort (Phase 2): the active reasoning-effort level
    // (null = provider default) and the labels shown in the chat header.
    private string? _reasoningEffort;
    private string _currentThreadLabel = string.Empty;
    private string _currentProjectLabel = string.Empty;

    // Connection-related services for slash commands
    private ConnectionConfigService? _connectionConfigService;
    private ConnectionRuntimeStatusService? _connectionRuntimeStatusService;
    private DeviceTopologyService? _deviceTopologyService;
    private RemoteSessionService? _remoteSessionService;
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
        string DisplayName);

    private ActiveRemoteConversation? _activeRemoteConversation;
    private readonly SemaphoreSlim _conversationSwitchGate = new(1, 1);

    // Transcript fetches in flight: keyed by "{deviceId}|{stateId}" and completed by
    // OnConversationResponseReceived when the peer answers a get_conversation request.
    private readonly ConcurrentDictionary<string, TaskCompletionSource<ConversationResponseEnvelope>> _pendingConversationFetches =
        new(StringComparer.Ordinal);

    private static string GetSystemPrompt()
    {
        var osDetails = OSUtility.GetOSDetails();
        var osGuidance = OSUtility.GetOSGuidance();
        var osPathExamples = OSUtility.GetOSPathExamples();
        
        return "You are a helpful AI assistant. You can use tools to read, write, and modify files, execute shell commands, ask questions, and build small runtime UI widgets for the current terminal session. Work step by step to help the user. " +
               "For potentially blocking shell or PowerShell commands, prefer launching them with background=true and then monitor them with process_wait, process_status, and process_cancel instead of waiting synchronously. " +
               "When using the read tool on any non-trivial or unknown-size file, prefer small chunked reads and continue with offset and limit instead of trying to load the whole file at once. " +
               "For file modifications, prefer the least brittle editing tool that fits the job: use csharp_ast_edit for C# declarations, and before any patch-style edit with apply_unified_diff you must call get_second_opinion first and incorporate that review into the patch plan. Use apply_unified_diff for patch-style edits with stable context, anchor_edit for region replacement between unique anchors, and exact edit only when you can match the target text precisely. " +
               "Keep each single response, including any tool-call arguments, within the configured output budget of about 8192 tokens. If a file body or edit would be large, split it into smaller writes or edits instead of emitting one huge payload. " +
               "After every tool result, continue the interaction deliberately: either call the next tool you need or send the user a normal assistant reply that explains what happened and what you are doing next. Do not stop silently after a tool call, and do not treat raw tool output as your final answer unless you also respond to the user in plain language. " +
               "If multiple enabled LLM providers are configured use the second opinion tool before applying any changes to the code when an independent cross-check would help. " +
               "If the leading system message contains a [Compressed shorthand context] block, treat it as authoritative compact memory for older turns and read its tags literally. " +
               "If a user message begins with [AUTOMATION], it was injected by the automaton scheduler rather than typed by the human user. Treat it as an autonomous continuation request, while keeping the human informed through normal responses and tool use. " +
               "When creating or updating goals, every goal must have a workingFolder. If the user has not provided one, or an existing goal is missing one, ask the user for the working folder and wait. Never guess or silently default it. " +
               "Use webfetch or download when outside references, API docs, or external files would materially improve accuracy, but do not treat a documentation pass as a prerequisite for using tools or editing code." +
               $"\n\n[OS Detection]\n{osDetails}\n\n{osGuidance}\n\n{osPathExamples}";
    }
    public Application()
    {
        _configService = new ConfigService();
        _configExistedAtStartup = File.Exists(_configService.GetCachedConfigPath());
        _appConfig = _configService.LoadOrCreateConfig();
        _llmConfig = _appConfig.Llm;
        _compressionSettings = new ConversationCompressionSettings
        {
            ContextLimitTokens = _llmConfig.ContextLimitTokens,
            RecentMessagesToKeep = _llmConfig.RecentMessagesToKeep,
            SummaryMaxCharacters = _llmConfig.SummaryMaxCharacters
        };

        _persistenceService = new Core.Services.ConversationPersistenceService();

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
                return ActivatorUtilities.CreateInstance<Automaton.AI.Services.RemoteConversationService>(provider);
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
                provider.GetRequiredService<InboxService>()));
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
        services.AddSingleton<SlaveConnectionService>();
        services.AddSingleton<IMasterCertificateService, CliMasterCertificateService>();
        services.AddSingleton<CliMasterServerService>();
        services.AddSingleton<IConnectionRuntimeCoordinator, CliConnectionRuntimeCoordinator>();
        services.AddSingleton<IToolRegistry, ToolRegistry>();
        services.AddSingleton<BackgroundProcessManager>();
        services.AddSingleton<CalendarService>();
        services.AddSingleton<InboxService>();
        services.AddSingleton<ITool, ReadTool>();
        services.AddSingleton<ITool, GlobTool>();
        services.AddSingleton<ITool, EditTool>();
        services.AddSingleton<ITool, AnchorEditTool>();
        services.AddSingleton<ITool, FuzzyEditTool>();
        services.AddSingleton<ITool, ApplyUnifiedDiffTool>();
        services.AddSingleton<ITool, CSharpAstEditTool>();
        services.AddSingleton<ITool, CSharpScriptTool>();
        services.AddSingleton<ITool, ShellTool>();
        services.AddSingleton<ITool, ProcessStatusTool>();
        services.AddSingleton<ITool, ProcessWaitTool>();
        services.AddSingleton<ITool, ProcessCancelTool>();
        services.AddSingleton<ITool, SshExecTool>();
        services.AddSingleton<ITool, WebFetchTool>();
        services.AddSingleton<ITool, DownloadTool>();
        services.AddSingleton<ITool, StartAutomatonTool>();
        services.AddSingleton<ITool, StopAutomatonTool>();
        services.AddSingleton<ITool, SetGoalsTool>();
        services.AddSingleton<ITool, GetGoalsTool>();
        services.AddSingleton<ITool, UpdateGoalsTool>();
        services.AddSingleton<ITool, DeleteGoalsTool>();
        services.AddSingleton<ITool, CalendarControlTool>();
        services.AddSingleton<ITool, QuestionTool>();
        services.AddSingleton<ITool, WriteTool>();
        services.AddSingleton<ITool, GetSecondOpinionTool>();
        services.AddSingleton<ITool, UiTreeGetTool>();
        services.AddSingleton<ITool, UiWidgetCreateTool>();
        services.AddSingleton<ITool, UiWidgetUpdateTool>();
        services.AddSingleton<ITool, UiWidgetRemoveTool>();
        // Conversation search tools
        services.AddSingleton<ITool, RememberTool>();
        services.AddSingleton<ITool, RememberGlobalTool>();
        services.AddSingleton<ITool, GetConversationTool>();
        services.AddSingleton<ITool, ConversationSummariesTool>();
        services.AddSingleton<ITool, ManageChatsTool>();
        services.AddSingleton<ITool, RebuildSearchIndexTool>();
        services.AddSingleton<ITool, DreamWriteTool>();
        services.AddSingleton<ITool, DreamReadTool>();
        services.AddSingleton<ITool, DreamListTool>();

        // WebView tools (using Carbonyl/Chrome headless)
        services.AddSingleton<CarbonylWebViewService>();
        services.AddSingleton<IRuntimeWebViewService>(provider => provider.GetRequiredService<CarbonylWebViewService>());
        services.AddSingleton<ITool, Automaton.Tools.Tools.WebViewOpenTool>();
        services.AddSingleton<ITool, Automaton.Tools.Tools.WebViewNavigateTool>();
        services.AddSingleton<ITool, Automaton.Tools.Tools.WebViewEvalTool>();
        services.AddSingleton<ITool, Automaton.Tools.Tools.WebViewSnapshotTool>();
        services.AddSingleton<ITool, Automaton.Tools.Tools.WebViewStatusTool>();
        services.AddSingleton<ITool, Automaton.Tools.Tools.WebViewDomQueryTool>();
        services.AddSingleton<ITool, Automaton.Tools.Tools.WebViewClickTool>();
        services.AddSingleton<ITool, Automaton.Tools.Tools.WebViewTypeTool>();
        services.AddSingleton<ITool, Automaton.Tools.Tools.WebViewScrollTool>();
        services.AddSingleton<ITool, Automaton.Tools.Tools.WebViewCloseTool>();

        services.AddSingleton<Automaton.AI.Interfaces.IProviderFactory, Automaton.AI.Services.ProviderFactory>();
        services.AddSingleton<Automaton.AI.Interfaces.IAIProvider>(provider =>
        {
            var providerFactory = provider.GetRequiredService<Automaton.AI.Interfaces.IProviderFactory>();
            var config = provider.GetRequiredService<AppConfig>();
            var llm = provider.GetRequiredService<LlmConfig>();
            var providerId = string.IsNullOrWhiteSpace(llm.Provider)
                ? config.DefaultProvider
                : llm.Provider;

            if (!config.Providers.TryGetValue(providerId, out var providerConfig))
            {
                throw new InvalidOperationException($"Provider '{providerId}' was not found in .automaton/config.json.");
            }

            return providerFactory.CreateProvider(providerId, providerConfig);
        });
        services.AddSingleton<Automaton.AI.Services.ConversationTurnProcessor>();

        services.AddSingleton(this);
    }

    public async Task RunAsync(string[] args, object? options = null)
    {
        // Apply connection configuration (starts Master or Slave mode based on config)
        var coordinator = _serviceProvider.GetRequiredService<IConnectionRuntimeCoordinator>();
        await coordinator.ApplyCurrentConfigAsync();

        var runtimeUiService = _serviceProvider.GetRequiredService<TerminalGuiRuntimeUiService>();
        using var shell = new AppShell();
        var chatConsole = shell.Chat;
        runtimeUiService.Attach(chatConsole);

        // Phase 4: the shell renders with the configured theme (AppConfig.Theme),
        // applied when the TUI initializes.
        shell.SetTheme(_appConfig.Theme);

        try
        {
            await shell.RunAsync(() => RunConversationLoopAsync(shell, chatConsole));
        }
        finally
        {
            runtimeUiService.Detach(chatConsole);
        }
    }

    private async Task RunConversationLoopAsync(AppShell shell, ChatPage chatConsole)
    {
        var toolRegistry = _serviceProvider.GetRequiredService<IToolRegistry>();
        var automatonControlService = _serviceProvider.GetRequiredService<IAutomatonControlService>();

        // Initialize connection-related services from ServiceProvider
        _remoteSessionService = _serviceProvider.GetRequiredService<RemoteSessionService>();
        _connectionCoordinator = _serviceProvider.GetRequiredService<IConnectionRuntimeCoordinator>();
        _connectionConfigService = _serviceProvider.GetRequiredService<ConnectionConfigService>();
        _connectionRuntimeStatusService = _serviceProvider.GetRequiredService<ConnectionRuntimeStatusService>();
        _deviceTopologyService = _serviceProvider.GetRequiredService<DeviceTopologyService>();

        // One process per machine writes search.db, and it is whichever one holds the indexer
        // lock. When this CLI is the master it takes that lock and reconciles the index against
        // config.db on a timer, which is what replaces the old empty-index rebuild. Otherwise it
        // only reads. See SEARCH.md.
        if (_connectionConfigService.LoadOrCreate().Mode == ConnectionMode.Master)
        {
            SearchDatabase.ConfigureWritable();
            var indexer = SearchIndexer.StartInThisProcess(null, SemanticSearchSetup.TryCreateClient());
            chatConsole.AddSystemMessage(indexer != null
                ? "🔍 Search index maintained by this process."
                : "🔍 Another process holds the search index; this one only reads it.");
        }

        ConversationSearchService.Initialize();
        ConversationSearchService.ConfigureSemanticSearch(SemanticSearchSetup.TryCreateClient());
        
        var tools = _serviceProvider.GetServices<ITool>();
        foreach (var tool in tools)
        {
            await toolRegistry.RegisterAsync(tool);
        }

        // Start the calendar watch scheduler now that tools are registered, so headless
        // watch checks have the full tool set available.
        _serviceProvider.GetRequiredService<CalendarSchedulerService>().Start();

        if (!_configExistedAtStartup || RequiresProviderSetup(_appConfig))
        {
            // Phase 3: provider setup is a page now, not a modal dialog. The shell
            // navigates to it; this method awaits the Save/Use-Current close.
            await OpenProviderSettingsAsync(shell, chatConsole, isInitialSetup: true);
        }

        Debug.Log("[RunConversationLoop] Starting conversation loop");

        var aiProvider = CreateAiProvider();

        // Try to load saved conversation state
        Debug.Log($"[RunConversationLoop] Loading saved state...");
        var savedState = await _persistenceService!.LoadStateAsync();

        // Restore the conversation's own model + effort (if any), recreating the
        // provider so the restored thread talks to the right backend.
        aiProvider = ApplyConversationModelAndEffort(savedState, aiProvider);

        if (savedState != null && savedState.Messages.Count > 0)
        {
            chatConsole.AddSystemMessage($"💬 Restored conversation from {savedState.LastSavedAt:MMMM dd, yyyy HH:mm}");
            chatConsole.AddSystemMessage($"  Session: {savedState.SessionId[..8]}... | Messages: {savedState.Messages.Count}");
            
            // Display restored messages to the user
            DisplayRestoredMessages(chatConsole, savedState);
            
            _compressionMode = ConversationCompressionMode.Summary;
        }
        else
        {
            chatConsole.AddSystemMessage("💬 Starting fresh conversation");
        }

        var context = new ToolContext
        {
            SessionId = savedState?.SessionId ?? Guid.NewGuid().ToString(),
            MessageId = Guid.NewGuid().ToString(),
            Agent = "chat",
            Directory = Environment.CurrentDirectory,
            Worktree = Environment.CurrentDirectory,
            CancellationToken = CancellationToken.None,
            UIMessageCallback = message => ForwardUiMessage(chatConsole, message),
            AskPermissionCallback = async request =>
            {
                var granted = await chatConsole.RequestPermissionAsync(request.Permission);
                if (!granted)
                {
                    throw new UnauthorizedAccessException($"Permission denied for {request.Permission}");
                }

            },
            Messages = savedState?.Messages ?? new List<Core.Interfaces.Message>()
        };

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
        shell.SetProjectsTreeHandler(async selection =>
        {
            await RunConversationSwitchAsync(chatConsole, async () =>
            {
                aiProvider = await ApplyProjectsSelectionAsync(shell, chatConsole, context, aiProvider, selection);
            });
        });

        // Phase 3: connecting to a device from the Devices page (press 'c') switches
        // the chat to that remote session and returns to the chat page.
        shell.SetDevicesConnectHandler((deviceId, deviceName) =>
        {
            _ = Task.Run(async () =>
            {
                await RunConversationSwitchAsync(chatConsole, async () =>
                {
                    aiProvider = await SwitchToRemoteSessionAsync(chatConsole, context, aiProvider, deviceId, deviceName);
                    shell.Navigate("chat");
                });
            });
        });

        shell.AttachTreeServices(_remoteSessionService, _deviceTopologyService);
        shell.AttachRemoteEvents(_remoteSessionService, _deviceTopologyService);

        // Phase 3: wire the shell pages' data sources (Inbox / Goals / Devices / Settings).
        shell.AttachPageServices(
            _serviceProvider.GetRequiredService<InboxService>(),
            _serviceProvider.GetRequiredService<CalendarService>(),
            _deviceTopologyService,
            _connectionRuntimeStatusService);

        // Remote chats: answer get_conversation requests so SwitchToRemoteConversationAsync
        // can load a peer thread's transcript on demand.
        if (_remoteSessionService != null)
        {
            _remoteSessionService.ConversationResponseReceived += OnConversationResponseReceived;
        }

        // Phase 3: the Settings page loads fresh config on every open and applies
        // saved results through this handler (no modal dialog anymore).
        shell.Settings.Configure(
            () => BuildSettingsSnapshot(),
            async result =>
            {
                var providerChanged = await ApplySettingsResultAsync(chatConsole, result, shell);
                if (providerChanged)
                {
                    _pendingProviderReload = true;
                    chatConsole.WakeInputLoop();
                }
            });

        // Phase 2: model picker (m) — list the configured providers/models and
        // switch the active backend on selection.
        chatConsole.SetModelChoices(
            _appConfig.Providers
                .Select(kv => (kv.Key, kv.Value.DefaultModel ?? "(default model)"))
                .ToList(),
            _llmConfig.Provider);

        async Task SelectProviderAsync(string providerId)
        {
            if (string.IsNullOrWhiteSpace(providerId) || !_appConfig.Providers.TryGetValue(providerId, out var providerConfig))
            {
                chatConsole.AddErrorMessage($"Provider '{providerId}' was not found.");
                return;
            }

            _llmConfig.Provider = providerId;
            _llmConfig.Model = providerConfig.DefaultModel ?? _llmConfig.Model;
            _configService.SaveConfig(_appConfig);

            aiProvider = CreateAiProviderWithEffort();
            await SaveConversationStateAsync(context);
            UpdateContextUsageIndicator(chatConsole, context);
            chatConsole.SetChatHeader(_currentThreadLabel, _currentProjectLabel, _llmConfig.Model, _reasoningEffort);
            chatConsole.SetActiveModelProvider(providerId);
            chatConsole.AddSystemMessage($"Switched model to {providerId} — {_llmConfig.Model}.");
        }

        chatConsole.SetModelPickerHandler(SelectProviderAsync);
        shell.Models.Configure(() => _appConfig, SelectProviderAsync);

        // Phase 2: reasoning-effort cycle (e) — low → medium → high → xhigh → off.
        chatConsole.SetReasoningEffortCycleHandler(async () =>
        {
            _reasoningEffort = ReasoningEffortSettings.Next(_reasoningEffort);

            aiProvider = CreateAiProviderWithEffort();
            await SaveConversationStateAsync(context);
            UpdateContextUsageIndicator(chatConsole, context);
            chatConsole.SetChatHeader(_currentThreadLabel, _currentProjectLabel, _llmConfig.Model, _reasoningEffort);
            chatConsole.AddSystemMessage(
                _reasoningEffort == ReasoningEffortSettings.None
                    ? "Reasoning effort: off."
                    : $"Reasoning effort: {_reasoningEffort}.");
        });

        // Phase 2: chat header (thread · project · model · effort).
        chatConsole.SetChatHeader(string.Empty, string.Empty, _llmConfig.Model, _reasoningEffort);

        // Phase 4: persist the tree pane width (- / + to adjust, clamped 20-48).
        shell.SetTreePaneWidth(_appConfig.TreePaneWidth);
        shell.TreePaneWidthChanged += width =>
        {
            _appConfig.TreePaneWidth = width;
            _configService.SaveConfig(_appConfig);
        };

        while (true)
        {
            AutomatonDebug.Log("[CHAT-LOOP] Waiting for next turn...");
            var nextTurn = await WaitForNextTurnAsync(chatConsole, automatonControlService, context.Directory);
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

            if (!nextTurn.IsAutomation && nextTurn.Text.Trim().Equals("exit", StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            if (string.IsNullOrWhiteSpace(nextTurn.Text))
            {
                continue;
            }

            if (!nextTurn.IsAutomation)
            {
                var slashCommandResult = await TryHandleSlashCommandAsync(nextTurn.Text, shell, chatConsole, context, aiProvider);
                if (slashCommandResult.Result == SlashCommandResult.Exit)
                {
                    break;
                }

                if (slashCommandResult.ReloadProvider || _pendingProviderReload)
                {
                    _pendingProviderReload = false;
                    aiProvider = CreateAiProvider();
                    UpdateContextUsageIndicator(chatConsole, context);
                }

                if (slashCommandResult.Result == SlashCommandResult.Handled)
                {
                    continue;
                }
            }

            // Remote conversation mode: the active chat lives on a connected peer.
            // Route the turn to IRemoteConversationService (same client the desktop
            // uses) instead of the local LLM loop.
            if (!nextTurn.IsAutomation && _activeRemoteConversation != null)
            {
                await ProcessRemoteConversationTurnAsync(chatConsole, nextTurn.Text);
                continue;
            }

            string? automationError = null;
            Exception? lastException = null;
            const int maxRetries = 20;
            const string llamaServerError = "Llama.cpp server error";
            bool success = false;

            for (int attempt = 1; attempt <= maxRetries; attempt++)
            {
                try
                {
                    AppendTurnToConversation(chatConsole, context, nextTurn);
                    UpdateContextUsageIndicator(chatConsole, context);
                    await ProcessConversationTurnAsync(chatConsole, aiProvider, toolRegistry, context);
                    SyncAutomationUiState(chatConsole, automatonControlService);
                    success = true;
                    break;
                }
                catch (Exception ex) when (ex.Message.Contains(llamaServerError, StringComparison.OrdinalIgnoreCase))
                {
                    lastException = ex;
                    Debug.LogWarning($"[RunConversationLoop] Llama.cpp server error on attempt {attempt}/{maxRetries}: {ex.Message}");

                    if (attempt < maxRetries)
                    {
                        // Exponential backoff: 1s, 2s, 4s, 8s, 10s (capped), etc.
                        var delayMs = Math.Min(1000 * (int)Math.Pow(2, attempt - 1), 10000);
                        chatConsole.AddSystemMessage($"Retrying in {delayMs / 1000}s... (attempt {attempt}/{maxRetries})");
                        await Task.Delay(delayMs);
                    }
                }
                catch (Exception ex)
                {
                    // Non-retryable error - fail immediately
                    chatConsole.AddErrorMessage($"Conversation turn failed: {ex.Message}");
                    automationError = nextTurn.IsAutomation ? ex.Message : null;
                    lastException = ex;
                    break;
                }
            }

            if (!success)
            {
                if (lastException != null && string.IsNullOrEmpty(automationError))
                {
                    chatConsole.AddErrorMessage($"Conversation turn failed after {maxRetries} retries: {lastException.Message}");
                    automationError = nextTurn.IsAutomation ? lastException.Message : null;
                }
            }

            if (nextTurn.IsAutomation)
            {
                automatonControlService.CompleteIteration(DateTimeOffset.UtcNow, automationError);
            }

            await CompressConversationIfNeededAsync(chatConsole, context, aiProvider);
            // Save conversation state after each turn
            await SaveConversationStateAsync(context);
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
                    $"Conversation compacted manually with {ContextCompressor.GetDisplayName(_compressionMode)} mode at ~{result.EstimatedTokens} estimated tokens (safe threshold {result.TriggerTokens}, configured limit {_compressionSettings.ContextLimitTokens}){BuildFallbackSuffix(result)}.");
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

        if (trimmed.Equals("/providers", StringComparison.OrdinalIgnoreCase))
        {
            shell.Navigate("providers");
            return new SlashCommandOutcome(SlashCommandResult.Handled, ReloadProvider: false);
        }

        // /projects - focus the persistent tree pane (replaces the modal dialog)
        if (trimmed.Equals("/projects", StringComparison.OrdinalIgnoreCase))
        {
            shell.FocusTreePane();
            chatConsole.AddSystemMessage("Projects tree focused. Enter opens a thread, 'n' creates one, 'r' refreshes.");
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
            await HandleSessionCommandAsync(chatConsole, deviceId);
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

    private static async Task<AIResponse?> RunModelRequestAsync(
        ChatPage chatConsole,
        Func<Action<string>, CancellationToken, Task<AIResponse>> operation)
    {
        using var llmCts = new CancellationTokenSource();
        chatConsole.SetModelCancellation(llmCts);
        chatConsole.SetTransientStatus("LLM busy.");
        chatConsole.SetAssistantBusy(true, "LLM busy");
        chatConsole.BeginAssistantStream();

        try
        {
            return await operation(chatConsole.AppendAssistantStream, llmCts.Token);
        }
        catch (OperationCanceledException)
        {
            chatConsole.AddSystemMessage("LLM generation cancelled.");
            chatConsole.ClearAssistantStream();
            return null;
        }
        finally
        {
            chatConsole.SetModelCancellation(null);
            chatConsole.SetAssistantBusy(false);
            chatConsole.SetTransientStatus(null);
        }
    }

    private async Task ProcessConversationTurnAsync(
        ChatPage chatConsole,
        IAIProvider aiProvider,
        IToolRegistry toolRegistry,
        ToolContext context)
    {
        var processor = _serviceProvider.GetRequiredService<ConversationTurnProcessor>();
        await processor.ProcessAsync(
            context,
            new ConversationTurnProcessorHooks
            {
                MaxToolRoundTripsPerUserMessage = MaxToolRoundTripsPerUserMessage,
                BeforeRoundTripAsync = async (toolContext, _, token) =>
                {
                    await CompressConversationIfNeededAsync(chatConsole, toolContext, aiProvider);
                    UpdateContextUsageIndicator(chatConsole, toolContext);
                },
                GenerateResponseAsync = (messages, toolSchemas, textDeltaCallback, token) =>
                    RunModelRequestAsync(
                        chatConsole,
                        (streamCallback, streamToken) => aiProvider.GenerateResponseAsync(
                            messages,
                            toolSchemas,
                            _llmConfig.Model,
                            temperature: _llmConfig.Temperature,
                            maxTokens: _llmConfig.MaxTokens,
                            cancellationToken: streamToken,
                            textDeltaCallback: streamCallback)),
                AfterAssistantResponse = response =>
                {
                    if (!string.IsNullOrWhiteSpace(response.Reasoning))
                    {
                        chatConsole.AddThinkingMessage(response.Reasoning);
                    }

                    chatConsole.CommitAssistantStream(response.Text);
                    UpdateContextUsageIndicator(chatConsole, context);
                },
                OnAssistantResponseRejected = (_, _) =>
                {
                    chatConsole.ClearAssistantStream();
                    chatConsole.AddSystemMessage("Retrying because the model answered without the required tool call.");
                },
                OnStreamingLoopAborted = (_, diagnosis) =>
                {
                    chatConsole.AddSystemMessage($"Stopped the model mid-response: it was repeating itself ({diagnosis}). Retrying with a different approach.");
                },
                OnToolCallStarting = toolCall => chatConsole.AddToolMessage($"Tool call: {toolCall.Tool}"),
                OnToolCallCompleted = (_, result) =>
                {
                    chatConsole.AddToolMessage($"Result: {result.Output ?? string.Empty}");
                    UpdateContextUsageIndicator(chatConsole, context);
                },
                OnToolCallFailed = (_, ex) =>
                {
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
            },
            context.CancellationToken);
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
        var triggerTokens = _compressionSettings.GetCompressionTriggerTokens();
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
            if (_compressionMode == ConversationCompressionMode.Shorthand)
            {
                return force
                    ? await ShorthandContextCompressor.ForceCompactAsync(
                        context,
                        _compressionSettings,
                        (messages, settings, currentEstimatedTokens, currentTriggerTokens, cancellationToken) =>
                            GenerateShorthandSummaryAsync(aiProvider, messages, settings, currentEstimatedTokens, currentTriggerTokens, cancellationToken),
                        context.CancellationToken)
                    : await ShorthandContextCompressor.CompressIfNeededAsync(
                        context,
                        _compressionSettings,
                        (messages, settings, currentEstimatedTokens, currentTriggerTokens, cancellationToken) =>
                            GenerateShorthandSummaryAsync(aiProvider, messages, settings, currentEstimatedTokens, currentTriggerTokens, cancellationToken),
                        context.CancellationToken);
            }

            return force
                ? await ConversationContextCompressor.ForceCompactAsync(
                    context,
                    _compressionSettings,
                    (messages, settings, currentEstimatedTokens, currentTriggerTokens, cancellationToken) =>
                        GenerateConversationSummaryAsync(aiProvider, messages, settings, currentEstimatedTokens, currentTriggerTokens, cancellationToken),
                    context.CancellationToken)
                : await ConversationContextCompressor.CompressIfNeededAsync(
                    context,
                    _compressionSettings,
                    (messages, settings, currentEstimatedTokens, currentTriggerTokens, cancellationToken) =>
                        GenerateConversationSummaryAsync(aiProvider, messages, settings, currentEstimatedTokens, currentTriggerTokens, cancellationToken),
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
            maxTokens: _llmConfig.MaxTokens,
            cancellationToken: cancellationToken);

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
            maxTokens: _llmConfig.MaxTokens,
            cancellationToken: cancellationToken);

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

    private static void AppendTurnToConversation(ChatPage chatConsole, ToolContext context, ConversationTurn turn)
    {
        if (turn.IsAutomation)
        {
            chatConsole.AddSystemMessage("Automaton injected a continuation prompt.");
        }
        else
        {
            chatConsole.AddUserMessage(turn.Text);
        }

        context.Messages.Add(new Message
        {
            Id = Guid.NewGuid().ToString(),
            Role = "user",
            Content = turn.Text
        });
    }

    private async Task CompressConversationIfNeededAsync(ChatPage chatConsole, ToolContext context, IAIProvider aiProvider)
    {
        var result = await TryCompactConversationAsync(chatConsole, context, aiProvider, force: false);
        if (result.Applied)
        {
            chatConsole.AddSystemMessage(
                $"Context compressed with {ContextCompressor.GetDisplayName(_compressionMode)} mode at ~{result.EstimatedTokens} estimated tokens (safe threshold {result.TriggerTokens}, configured limit {_compressionSettings.ContextLimitTokens}){BuildFallbackSuffix(result)}.");
        }
    }

    private void UpdateContextUsageIndicator(ChatPage chatConsole, ToolContext context)
    {
        var estimatedTokens = ConversationContextCompressor.EstimateTokens(context.Messages);
        var triggerTokens = _compressionSettings.GetCompressionTriggerTokens();
        chatConsole.SetContextUsage(estimatedTokens, triggerTokens, _compressionSettings.ContextLimitTokens);
    }

    private static void SyncAutomationUiState(ChatPage chatConsole, IAutomatonControlService automatonControlService)
    {
        chatConsole.SetAutomationEnabled(automatonControlService.GetStatus().IsRunning);
    }

    private static async Task<ConversationTurn?> WaitForNextTurnAsync(
        ChatPage chatConsole,
        IAutomatonControlService automatonControlService,
        string directory,
        CancellationToken cancellationToken = default)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            if (chatConsole.TryDequeueQueuedInput(out var queuedInput) && !string.IsNullOrWhiteSpace(queuedInput))
            {
                return new ConversationTurn(queuedInput, IsAutomation: false, null);
            }

            var now = DateTimeOffset.UtcNow;
            var injectedTurn = automatonControlService.TryBeginIteration(directory, now);
            if (injectedTurn != null)
            {
                return new ConversationTurn(injectedTurn.Prompt, IsAutomation: true, injectedTurn.SystemMessage);
            }

            var delay = automatonControlService.GetDelayUntilNextIteration(directory, now);
            if (delay == null)
            {
                var input = await chatConsole.ReadLineAsync(cancellationToken);
                return input == null ? null : new ConversationTurn(input, IsAutomation: false, null);
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(delay.Value <= TimeSpan.Zero ? TimeSpan.FromMilliseconds(1) : delay.Value);

            try
            {
                var input = await chatConsole.ReadLineAsync(timeoutCts.Token);
                return input == null ? null : new ConversationTurn(input, IsAutomation: false, null);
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
    private async Task<bool> OpenProviderSettingsAsync(AppShell shell, ChatPage chatConsole, bool isInitialSetup)
    {
        var tcs = new TaskCompletionSource<ProviderSettingsDialogResult?>(TaskCreationOptions.RunContinuationsAsynchronously);

        shell.Provider.Configure(
            () => (_appConfig, _configService.GetConfigPath(), isInitialSetup),
            result =>
            {
                if (result.Saved && result.UpdatedConfig != null)
                {
                    ApplyUpdatedConfig(result.UpdatedConfig);
                    _configService.SaveConfig(_appConfig);
                    chatConsole.AddSystemMessage($"Provider settings saved. Active provider: {_appConfig.DefaultProvider}.");
                }
                else
                {
                    chatConsole.AddSystemMessage(isInitialSetup
                        ? "Provider setup was skipped. Open it again with /providers or the Settings page."
                        : "Provider settings were not changed.");
                }

                tcs.TrySetResult(result);
                return Task.CompletedTask;
            });

        shell.Navigate("providers");
        var result = await tcs.Task;
        return result is { Saved: true, UpdatedConfig: not null };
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

        var providerChanged = false;

        // Apply provider settings
        if (result.Config != null)
        {
            providerChanged = true;
            var previousTheme = _appConfig.Theme;
            ApplyUpdatedConfig(result.Config);
            _configService.SaveConfig(_appConfig);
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
            _connectionConfigService.Save(result.ConnectionConfig);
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

        // Notify the coordinator of the config change
        if (_connectionCoordinator != null)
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
    private async Task RunConversationSwitchAsync(ChatPage chatConsole, Func<Task> operation)
    {
        if (chatConsole.AssistantBusy)
        {
            chatConsole.AddSystemMessage("A response is still running. Stop it before switching chats.");
            return;
        }

        if (!await _conversationSwitchGate.WaitAsync(0))
        {
            chatConsole.AddSystemMessage("Another chat switch is already in progress.");
            return;
        }

        try
        {
            if (chatConsole.AssistantBusy)
            {
                chatConsole.AddSystemMessage("A response started before the switch could run. Stop it and retry.");
                return;
            }

            await operation();
        }
        finally
        {
            _conversationSwitchGate.Release();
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
        ProjectsTreeSelection selection)
    {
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
        if (!string.IsNullOrEmpty(selection.RemoteStateId) && !string.IsNullOrEmpty(selection.RemoteDeviceId))
        {
            AutomatonDebug.Log($"[TREE] ApplyProjectsSelectionAsync: switching to remote conversation {selection.RemoteStateId} on {selection.RemoteDeviceId}");
            aiProvider = await SwitchToRemoteConversationAsync(
                chatConsole, context, aiProvider,
                selection.RemoteDeviceId, selection.RemoteDeviceName,
                selection.RemoteStateId, selection.RemoteStateName);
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

            var newThreadId = Guid.NewGuid().ToString();
            var stateDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".automaton", "conversations", selection.ProjectId);
            Directory.CreateDirectory(stateDir);
            var newStateFilePath = Path.Combine(stateDir, $"{newThreadId}.json");
            var now = DateTime.UtcNow;

            ConfigDatabase.Instance.SaveThread(newThreadId, selection.ProjectId, "New Chat", newStateFilePath, false, now, now);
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
        // Leaving any remote conversation mode: the next turns are local again.
        _activeRemoteConversation = null;

        // Step 1: Clear the conversation display
        chatConsole.ClearConversation();

        // Step 2: Create a new persistence service for the selected thread
        var oldPersistence = _persistenceService;
        _persistenceService = new Core.Services.ConversationPersistenceService(stateFilePath, projectId);

        // Step 3: Reset the conversation context
        ResetConversationContext(context);
        context.SessionId = Guid.NewGuid().ToString();
        chatConsole.AddSystemMessage($"Switched to project/thread: {projectId}/{threadId}");

        // Step 4: Load the conversation state for this thread
        var savedState = await _persistenceService.LoadStateAsync();

        // Restore the thread's own model + effort (if any) and refresh the header.
        aiProvider = ApplyConversationModelAndEffort(savedState, aiProvider);

        if (savedState != null && savedState.Messages.Count > 0)
        {
            chatConsole.AddSystemMessage($"Restored conversation from {savedState.LastSavedAt:MMMM dd, yyyy HH:mm}");
            chatConsole.AddSystemMessage($"  Session: {savedState.SessionId[..Math.Min(8, savedState.SessionId.Length)]}... | Messages: {savedState.Messages.Count}");

            // Update context with restored messages
            context.SessionId = savedState.SessionId;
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

        _currentProjectLabel = string.IsNullOrWhiteSpace(projectName) ? projectId : projectName;
        _currentThreadLabel = string.IsNullOrWhiteSpace(threadName) ? threadId : threadName;
        chatConsole.SetChatHeader(_currentThreadLabel, _currentProjectLabel, _llmConfig.Model, _reasoningEffort);

        // Step 5: Refresh UI indicators
        UpdateContextUsageIndicator(chatConsole, context);

        // Step 6: Reset compression mode for new thread
        _compressionMode = ConversationCompressionMode.Summary;
        chatConsole.SetCompressionMode(_compressionMode);
        chatConsole.AddSystemMessage($"Context compaction mode: {ContextCompressor.GetDisplayName(_compressionMode)}.");

        return aiProvider;
    }

    /// <summary>
    /// Performs a complete context switch to a remote session.
    /// This clears the current conversation state and loads the remote session.
    /// </summary>
    private async Task<IAIProvider> SwitchToRemoteSessionAsync(
        ChatPage chatConsole,
        ToolContext context,
        IAIProvider aiProvider,
        string remoteDeviceId,
        string? remoteDeviceName)
    {
        // Leaving remote-conversation mode: the 1:1 session path takes over.
        _activeRemoteConversation = null;

        // Step 1: Clear the conversation display
        chatConsole.ClearConversation();

        // Step 2: Reset the conversation context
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
        chatConsole.SetChatHeader(remoteDeviceName ?? remoteDeviceId, "Remote", _llmConfig.Model, _reasoningEffort);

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
    private async Task<IAIProvider> SwitchToRemoteConversationAsync(
        ChatPage chatConsole,
        ToolContext context,
        IAIProvider aiProvider,
        string remoteDeviceId,
        string? remoteDeviceName,
        string stateId,
        string? displayName)
    {
        chatConsole.ClearConversation();
        ResetConversationContext(context);
        context.SessionId = stateId;

        var threadName = string.IsNullOrWhiteSpace(displayName) ? "Remote chat" : displayName;
        var deviceLabel = string.IsNullOrWhiteSpace(remoteDeviceName) ? remoteDeviceId : remoteDeviceName;

        // Fetch the peer's transcript for display.
        var transcript = await FetchRemoteTranscriptAsync(chatConsole, remoteDeviceId, stateId, threadName);
        if (transcript != null)
        {
            chatConsole.AddSystemMessage($"Restored remote conversation from {deviceLabel}: {transcript.DisplayName} ({transcript.Messages?.Count ?? 0} messages)");
            foreach (var message in transcript.Messages ?? [])
            {
                RenderRemoteMessage(chatConsole, message);
            }
        }
        else
        {
            chatConsole.AddSystemMessage($"Starting fresh conversation with {deviceLabel}: {threadName}.");
        }

        _activeRemoteConversation = new ActiveRemoteConversation(
            remoteDeviceId,
            deviceLabel,
            stateId,
            threadName);

        _currentProjectLabel = deviceLabel;
        _currentThreadLabel = threadName;
        chatConsole.SetChatHeader(threadName, deviceLabel, _llmConfig.Model, _reasoningEffort);

        UpdateContextUsageIndicator(chatConsole, context);
        chatConsole.AddSystemMessage("Remote conversation active — messages are sent to the peer device (local tools are not used).");
        return aiProvider;
    }

    /// <summary>
    /// Sends a get_conversation request to the peer and waits for the matching
    /// response (bounded by a timeout). Returns null when the peer cannot answer.
    /// </summary>
    private async Task<ConversationResponseEnvelope?> FetchRemoteTranscriptAsync(
        ChatPage chatConsole,
        string remoteDeviceId,
        string stateId,
        string threadName)
    {
        var remoteSessions = _remoteSessionService;
        if (remoteSessions == null)
        {
            chatConsole.AddErrorMessage("Remote session service not initialized.");
            return null;
        }

        var key = $"{remoteDeviceId}|{stateId}";
        var tcs = new TaskCompletionSource<ConversationResponseEnvelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingConversationFetches[key] = tcs;
        remoteSessions.SendGetConversationRequest(remoteDeviceId, stateId, 0);

        try
        {
            var completed = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(15)));
            if (completed != tcs.Task)
            {
                chatConsole.AddSystemMessage($"Timed out waiting for the transcript of '{threadName}'; starting fresh.");
                return null;
            }

            var envelope = await tcs.Task;
            return envelope;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[REMOTE] transcript fetch failed: {ex.Message}");
            chatConsole.AddErrorMessage($"Could not load the remote transcript: {ex.Message}");
            return null;
        }
        finally
        {
            _pendingConversationFetches.TryRemove(key, out _);
        }
    }

    /// <summary>Completes a pending transcript fetch when the peer answers get_conversation.</summary>
    private void OnConversationResponseReceived(object? sender, ConversationResponseEnvelope envelope)
    {
        if (envelope == null || string.IsNullOrWhiteSpace(envelope.StateId))
        {
            return;
        }

        var key = $"{envelope.SourceDeviceId}|{envelope.StateId}";
        if (_pendingConversationFetches.TryGetValue(key, out var tcs))
        {
            tcs.TrySetResult(envelope);
        }
    }

    /// <summary>
    /// Routes one user turn to the selected peer through the existing remote-session
    /// streaming protocol. This must never fall back to the local conversation engine.
    /// </summary>
    private async Task ProcessRemoteConversationTurnAsync(ChatPage chatConsole, string text)
    {
        if (_activeRemoteConversation is not { } remote)
        {
            return;
        }

        chatConsole.AddUserMessage(text);

        var remoteSessions = _remoteSessionService;
        if (remoteSessions == null)
        {
            chatConsole.AddErrorMessage("Remote session service is not available.");
            return;
        }

        using var remoteCts = new CancellationTokenSource();
        chatConsole.SetModelCancellation(remoteCts);
        chatConsole.SetAssistantBusy(true, "Remote LLM busy");
        chatConsole.BeginAssistantStream();

        try
        {
            var input = RemoteConversationRequestFactory.CreateStreamingSend(
                remote.StateId,
                remote.DisplayName,
                Environment.CurrentDirectory,
                text,
                SystemPrompt);

            var result = await remoteSessions.QueryStreamingAsync(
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
                cancellationToken: remoteCts.Token);

            if (!result.Success)
            {
                chatConsole.CommitAssistantStream(null);
                chatConsole.AddErrorMessage($"Remote conversation failed: {result.Output}");
                return;
            }

            var transcript = JsonSerializer.Deserialize<RemoteConversationTranscript>(
                result.Output,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            var final = transcript?.Messages?.LastOrDefault(m =>
                string.Equals(m.Role, "assistant", StringComparison.OrdinalIgnoreCase));
            chatConsole.CommitAssistantStream(final?.Content);
        }
        catch (OperationCanceledException)
        {
            chatConsole.CommitAssistantStream(null);
            chatConsole.AddSystemMessage("Remote generation cancelled.");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[REMOTE] remote conversation turn failed: {ex.Message}");
            chatConsole.CommitAssistantStream(null);
            chatConsole.AddErrorMessage($"Remote conversation failed: {ex.Message}");
        }
        finally
        {
            chatConsole.SetModelCancellation(null);
            chatConsole.SetAssistantBusy(false);
            chatConsole.SetTransientStatus(null);
        }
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
        var providerFactory = _serviceProvider.GetRequiredService<Automaton.AI.Interfaces.IProviderFactory>();
        var providerId = string.IsNullOrWhiteSpace(_llmConfig.Provider)
            ? _appConfig.DefaultProvider
            : _llmConfig.Provider;

        if (!_appConfig.Providers.TryGetValue(providerId, out var providerConfig))
        {
            throw new InvalidOperationException($"Provider '{providerId}' was not found in .automaton/config.json.");
        }

        var effectiveConfig = ReasoningEffortSettings.ApplyTo(providerConfig, _reasoningEffort);
        return providerFactory.CreateProvider(providerId, effectiveConfig);
    }

    /// <summary>
    /// Applies a conversation state's stored provider/model/effort to the active
    /// configuration. Returns the provider to use - a freshly created one when
    /// anything changed, otherwise the one passed in.
    /// </summary>
    private IAIProvider ApplyConversationModelAndEffort(Core.Models.ConversationState? state, IAIProvider aiProvider)
    {
        if (state == null)
        {
            return aiProvider;
        }

        var changed = false;

        if (!string.IsNullOrWhiteSpace(state.SelectedProviderKey) &&
            _appConfig.Providers.ContainsKey(state.SelectedProviderKey) &&
            !string.Equals(state.SelectedProviderKey, _llmConfig.Provider, StringComparison.Ordinal))
        {
            _llmConfig.Provider = state.SelectedProviderKey;
            changed = true;
        }

        if (!string.IsNullOrWhiteSpace(state.SelectedModelId) &&
            !string.Equals(state.SelectedModelId, _llmConfig.Model, StringComparison.Ordinal))
        {
            _llmConfig.Model = state.SelectedModelId;
            changed = true;
        }

        var effort = ReasoningEffortSettings.Normalize(state.ReasoningEffort);
        if (!string.Equals(effort, _reasoningEffort, StringComparison.Ordinal))
        {
            _reasoningEffort = effort;
            changed = true;
        }

        return changed ? CreateAiProviderWithEffort() : aiProvider;
    }

    private void ApplyUpdatedConfig(AppConfig updatedConfig)
    {
        _appConfig.DefaultProvider = updatedConfig.DefaultProvider;
        _appConfig.DefaultAgent = updatedConfig.DefaultAgent;
        _appConfig.Theme = updatedConfig.Theme;

        _appConfig.Agents.Clear();
        foreach (var agent in updatedConfig.Agents)
        {
            _appConfig.Agents[agent.Key] = agent.Value;
        }

        _appConfig.Providers.Clear();
        foreach (var provider in updatedConfig.Providers)
        {
            _appConfig.Providers[provider.Key] = provider.Value;
        }

        _appConfig.Permissions.Clear();
        foreach (var permission in updatedConfig.Permissions)
        {
            _appConfig.Permissions[permission.Key] = permission.Value;
        }

        _appConfig.Experimental = updatedConfig.Experimental;

        _llmConfig.Provider = updatedConfig.Llm.Provider;
        _llmConfig.Model = updatedConfig.Llm.Model;
        _llmConfig.Temperature = updatedConfig.Llm.Temperature;
        _llmConfig.MaxTokens = updatedConfig.Llm.MaxTokens;
        _llmConfig.ContextLimitTokens = updatedConfig.Llm.ContextLimitTokens;
        _llmConfig.RecentMessagesToKeep = updatedConfig.Llm.RecentMessagesToKeep;
        _llmConfig.SummaryMaxCharacters = updatedConfig.Llm.SummaryMaxCharacters;

    }

    private static bool RequiresProviderSetup(AppConfig config)
    {
        if (config.Providers.Count == 0 || string.IsNullOrWhiteSpace(config.DefaultProvider))
        {
            return true;
        }

        return !config.Providers.ContainsKey(config.DefaultProvider);
    }

    private sealed record ConversationTurn(string Text, bool IsAutomation, string? SystemMessage);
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

        var state = new Core.Models.ConversationState
        {
            SessionId = context.SessionId,
            MessageId = context.MessageId,
            Agent = context.Agent,
            Directory = context.Directory,
            Worktree = context.Worktree,
            SelectedProviderKey = _llmConfig.Provider,
            SelectedModelId = _llmConfig.Model,
            ReasoningEffort = _reasoningEffort,
            Messages = context.Messages,
            CompressionSettings = new Core.Services.ConversationCompressionSettings
            {
                ContextLimitTokens = _compressionSettings.ContextLimitTokens,
                RecentMessagesToKeep = _compressionSettings.RecentMessagesToKeep,
                SummaryMaxCharacters = _compressionSettings.SummaryMaxCharacters
            }
        };

        await _persistenceService.SaveStateAsync(state);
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
