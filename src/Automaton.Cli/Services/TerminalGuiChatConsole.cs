using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Automaton.Cli.Shell;
using Automaton.Cli.Widgets;
using Automaton.Core.Interfaces;
using Automaton.Core.Services;
using Microsoft.Extensions.Logging;
using Terminal.Gui;
using TAttribute = Terminal.Gui.Attribute;
using TuiApplication = Terminal.Gui.Application;

namespace Automaton.Cli.Services;

internal sealed class TerminalGuiChatConsole : IDisposable
{
    private static readonly ILoggerFactory LoggerFactory = Microsoft.Extensions.Logging.LoggerFactory.Create(builder => builder.AddConsole().SetMinimumLevel(LogLevel.Debug));
    private static readonly ILogger Logger = LoggerFactory.CreateLogger<TerminalGuiChatConsole>();

    private const int RightPanePercent = 35;
    private const int TranscriptPercent = 100 - RightPanePercent;
    private const int ControlsFrameHeight = 5;
    private const int InputFrameHeight = 6;
    private const int InputMinVisibleLines = 1;
    private const int InputMaxVisibleLines = 3;
    private const int QueueFrameHeight = 6;
    private const int QueueVisibleRows = 3;
    private const int QueueCancelButtonWidth = 10;
    private const int QueueImmediateButtonWidth = 13;
    private const int QueueActionButtonSpacing = 1;
    private const int MaxPersistedInputHistoryEntries = 200;
    private const int CompactionDialogWidth = 48;
    private const int CompactionDialogHeight = 6;
    private const int TreePaneWidth = 28;
    private const int TreeRefreshIntervalMs = 5000;
    private const string DefaultCompactionStatusText = "Compaction in process.";
    private static readonly TimeSpan EscapeCancellationWindow = TimeSpan.FromSeconds(1.5);
    private static readonly TimeSpan StreamUpdateInterval = TimeSpan.FromMilliseconds(33); // ~30fps
    private static readonly ColorScheme TextAreaScheme = CreateColorScheme(Color.White, Color.Black, Color.White, Color.Black);
    private static readonly ColorScheme TranscriptScheme = CreateColorScheme(Color.White, Color.Black, Color.White, Color.Black, Color.White, Color.Black);

    private readonly object _lock = new();
    private readonly Channel<string?> _inputChannel = Channel.CreateUnbounded<string?>();
    private readonly List<ChatEntry> _history = [];
    private readonly List<string> _inputHistory = [];
    private readonly List<QueuedInputItem> _queuedInputs = [];
    private readonly HashSet<string> _expandedTranscriptGroups = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, RuntimeWidgetState> _runtimeWidgets = new(StringComparer.OrdinalIgnoreCase);

    private bool _disposed;
    private bool _initialized;
    private bool _automationEnabled;
    private bool _fullPermissionMode;
    private bool _isCodePreviewDismissed;
    private bool _isAssistantBusy;
    private bool _isCompactionInProgress;
    private bool _inputRequestedEnabled = true;
    private string _streamingAssistantText = string.Empty;
    private string? _transientStatus;
    private string _busyIndicatorText = "LLM busy";
    private string _compactionStatusText = DefaultCompactionStatusText;
    private int _contextEstimatedTokens;
    private int _contextTriggerTokens;
    private int _contextLimitTokens;
    private ConversationCompressionMode _compressionMode = ConversationCompressionMode.Summary;
    private string? _latestAssistantCodeLanguage;
    private string? _latestAssistantCodeText;
    private CancellationTokenSource? _modelCancellation;
    private Exception? _backgroundException;
    private object? _busyPulseToken;
    private object? _streamUpdateTimerToken;
    private DateTimeOffset? _lastEscapePressAt;
    private int _inputHistoryIndex = -1;
    private int _inputVisibleLineCount = InputMinVisibleLines;
    private string _inputHistoryDraft = string.Empty;

    private Toplevel? _top;
    private FrameView? _transcriptFrame;
    private TranscriptView? _transcriptView;
    private ScrollBarView? _transcriptScrollBar;
    private ComposerView? _inputField;
    private FrameView? _inputFrame;
    private FrameView? _queueFrame;
    private View? _queueHost;
    private Button? _automationButton;
    private Button? _permissionButton;
    private FrameView? _controlsFrame;
    private Label? _busyLabel;
    private ProgressBar? _busyIndicator;
    private Label? _statusLabel;
    private Button? _pageUpButton;
    private Button? _pageDownButton;
    private Button? _compressionButton;
    private Button? _settingsButton;
    private Button? _remoteButton;
    private Button? _projectsButton;
    private View? _compactionOverlay;
    private Dialog? _compactionDialog;
    private Label? _compactionDialogLabel;
    private FrameView? _codeFrame;
    private TextView? _codeView;
    private View? _widgetHost;
    private Func<Task>? _automationToggleHandler;
    private Func<Task>? _compressionModeToggleHandler;
    private Func<Task>? _settingsHandler;
    private Func<Task>? _remoteSettingsHandler;
    private Func<Task>? _projectsHandler;
    private TreePane? _treePane;
    private View? _contentArea;
    private Func<ProjectsTreeSelection, Task>? _projectsTreeHandler;
    private Timer? _treeRefreshTimer;
    private Dialog? _helpDialog;
    private bool _treeVisible = true;
    private readonly List<(string ProviderId, string Model)> _modelChoices = [];
    private Func<string, Task>? _modelPickerHandler;
    private Func<Task>? _reasoningEffortCycleHandler;
    private string _headerThreadName = string.Empty;
    private string _headerProjectName = string.Empty;
    private string _headerModel = string.Empty;
    private string _headerEffort = string.Empty;
    private Dialog? _modelPickerDialog;
    private ListView? _modelPickerList;

    private readonly record struct ChatEntry(string Id, string Timestamp, string Role, string Text);
    private readonly record struct QueuedInputItem(string Id, string Text, DateTimeOffset CreatedAt);
    private readonly record struct AssistantCodeBlock(string Language, string Code);
    private readonly record struct TranscriptRoleStyle(string Prefix, TAttribute PrefixAttribute, TAttribute TextAttribute);

    private sealed class RuntimeWidgetState
    {
        public required string Id { get; init; }
        public required string Type { get; init; }
        public required View View { get; init; }
        public string? Text { get; set; }
        public string? Title { get; set; }
        public int X { get; set; }
        public int Y { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public bool? IsChecked { get; set; }
        public bool? IsReadOnly { get; set; }
        public int EventCount { get; set; }
        public string? LastEvent { get; set; }
        public DateTimeOffset? LastEventAt { get; set; }
    }

    private sealed class BlockingOverlayView : View
    {
        public BlockingOverlayView()
        {
            CanFocus = true;
            WantMousePositionReports = true;
            WantContinuousButtonPressed = true;
        }

        public override void Redraw(Rect bounds)
        {
        }

        public override void PositionCursor()
        {
            TuiApplication.Driver?.SetCursorVisibility(CursorVisibility.Invisible);
        }

        public override bool MouseEvent(MouseEvent mouseEvent)
        {
            return true;
        }
    }

    public async Task RunAsync(Func<Task> appLoop)
    {
        if (_initialized)
        {
            throw new InvalidOperationException("The Terminal.Gui chat console is already running.");
        }

        LoadPersistedInputHistory();
        InitializeUi();
        _initialized = true;

        var workerTask = Task.Run(async () =>
        {
            try
            {
                await appLoop();
            }
            catch (Exception ex)
            {
                _backgroundException = ex;
                AddErrorMessage(ex.Message);
            }
            finally
            {
                RequestStop();
            }
        });

        try
        {
            TuiApplication.Run();
        }
        finally
        {
            _inputChannel.Writer.TryWrite(null);
            await workerTask;

            try
            {
                TuiApplication.Shutdown();
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError("Exception in RunAsync(): " + ex.Message + ex.InnerException + ex.StackTrace);
            }
        }

        if (_backgroundException != null)
        {
            ExceptionDispatchInfo.Capture(_backgroundException).Throw();
        }
    }

    public void AddSystemMessage(string message) => AddLines("System", message);

    public void AddUserMessage(string message) => AddLines("You", message);

    public void AddAssistantMessage(string message)
    {
        lock (_lock)
        {
            AddAssistantContentUnsafe(message);
        }

        UpdateUi();
    }

    public void AddThinkingMessage(string message) => AddLines("Thinking", message);

    public void AddToolMessage(string message) => AddLines("Tool", message);

    public void AddErrorMessage(string message) => AddLines("Error", message);

    public void SetTransientStatus(string? status)
    {
        lock (_lock)
        {
            _transientStatus = status;
        }

        UpdateUi();
    }

    public void SetModelCancellation(CancellationTokenSource? modelCancellation)
    {
        lock (_lock)
        {
            _modelCancellation = modelCancellation;
        }
    }

    public void BeginAssistantStream()
    {
        AutomatonDebug.Log("[STREAM] BeginAssistantStream called");
        lock (_lock)
        {
            _streamingAssistantText = string.Empty;
        }

        // Stop any existing timer and start a fresh one for streaming updates
        StopStreamUpdateTimer();
        StartStreamUpdateTimer();
        UpdateUi();
        AutomatonDebug.Log("[STREAM] BeginAssistantStream completed - timer started");
    }

    public void AppendAssistantStream(string delta)
    {
        if (string.IsNullOrEmpty(delta))
        {
            return;
        }

        // Just append to buffer - UI update happens via timer
        lock (_lock)
        {
            var previousLength = _streamingAssistantText.Length;
            _streamingAssistantText += delta;
            AutomatonDebug.Log($"[STREAM] AppendAssistantStream: delta={delta.Length} chars, total={_streamingAssistantText.Length} chars");
        }
        // NO UpdateUi() call here - batching via timer
    }

    public void CommitAssistantStream(string? finalText)
    {
        AutomatonDebug.Log($"[STREAM] CommitAssistantStream called: finalText={finalText != null}");
        StopStreamUpdateTimer();

        lock (_lock)
        {
            var message = string.IsNullOrWhiteSpace(finalText) ? _streamingAssistantText : finalText;
            var streamedLength = _streamingAssistantText.Length;
            _streamingAssistantText = string.Empty;

            if (!string.IsNullOrWhiteSpace(message))
            {
                AutomatonDebug.Log($"[STREAM] Committing message: length={message.Length}, streamedFromBuffer={string.IsNullOrWhiteSpace(finalText) && streamedLength > 0}");
                AddAssistantContentUnsafe(message);
            }
            else
            {
                AutomatonDebug.Log("[STREAM] No message to commit (empty)");
            }
        }

        UpdateUi();
        AutomatonDebug.Log("[STREAM] CommitAssistantStream completed");
    }

    public void ClearAssistantStream()
    {
        AutomatonDebug.Log("[STREAM] ClearAssistantStream called");
        StopStreamUpdateTimer();

        lock (_lock)
        {
            _streamingAssistantText = string.Empty;
        }

        UpdateUi();
        AutomatonDebug.Log("[STREAM] ClearAssistantStream completed");
    }

    private void StartStreamUpdateTimer()
    {
        RunOnUiThread(() =>
        {
            if (_disposed || TuiApplication.MainLoop == null || _streamUpdateTimerToken != null)
            {
                return;
            }

            _streamUpdateTimerToken = TuiApplication.MainLoop.AddTimeout(StreamUpdateInterval, _ =>
            {
                if (_disposed)
                {
                    AutomatonDebug.Log("[TIMER] Stream update timer fired but disposed");
                    _streamUpdateTimerToken = null;
                    return false;
                }

                // Check if there's streaming text to display
                bool hasStreamingText;
                int textLength;
                lock (_lock)
                {
                    hasStreamingText = !string.IsNullOrEmpty(_streamingAssistantText);
                    textLength = _streamingAssistantText.Length;
                }

                if (hasStreamingText)
                {
                    AutomatonDebug.Log($"[TIMER] Stream update: triggering UI update for {textLength} chars");
                    UpdateUi();
                }
                else
                {
                    AutomatonDebug.Log("[TIMER] Stream update: no text to display");
                }

                // Return false to stop timer (will be restarted on next AppendAssistantStream if needed)
                _streamUpdateTimerToken = null;
                return false;
            });
        });
    }

    private void StopStreamUpdateTimer()
    {
        if (_streamUpdateTimerToken == null || TuiApplication.MainLoop == null)
        {
            _streamUpdateTimerToken = null;
            return;
        }

        RunOnUiThread(() =>
        {
            if (_streamUpdateTimerToken != null)
            {
                TuiApplication.MainLoop.RemoveTimeout(_streamUpdateTimerToken);
                _streamUpdateTimerToken = null;
            }
        });
    }

    public async Task<string?> ReadLineAsync(CancellationToken cancellationToken = default)
    {
        EnableInput(true);
        return await _inputChannel.Reader.ReadAsync(cancellationToken);
    }

    public bool TryDequeueQueuedInput(out string? text)
    {
        text = null;
        var removed = false;

        lock (_lock)
        {
            if (_queuedInputs.Count == 0)
            {
                return false;
            }

            text = _queuedInputs[0].Text;
            _queuedInputs.RemoveAt(0);
            removed = true;
        }

        if (removed)
        {
            UpdateUi();
        }

        return true;
    }

    public void WakeInputLoop()
    {
        _inputChannel.Writer.TryWrite(string.Empty);
    }

    public void SetAutomationEnabled(bool isEnabled)
    {
        lock (_lock)
        {
            _automationEnabled = isEnabled;
        }

        UpdateUi();
    }

    public void SetContextUsage(int estimatedTokens, int triggerTokens, int limitTokens)
    {
        lock (_lock)
        {
            _contextEstimatedTokens = Math.Max(0, estimatedTokens);
            _contextTriggerTokens = Math.Max(0, triggerTokens);
            _contextLimitTokens = Math.Max(0, limitTokens);
        }

        UpdateUi();
    }

    public void SetCompressionMode(ConversationCompressionMode mode)
    {
        lock (_lock)
        {
            _compressionMode = mode;
        }

        UpdateUi();
    }

    public void SetCompactionInProgress(bool isInProgress, string? message = null)
    {
        lock (_lock)
        {
            _isCompactionInProgress = isInProgress;
            _compactionStatusText = isInProgress
                ? string.IsNullOrWhiteSpace(message)
                    ? DefaultCompactionStatusText
                    : NormalizeInputText(message)
                : DefaultCompactionStatusText;
        }

        UpdateUi();
    }

    public void SetAutomationToggleHandler(Func<Task> handler)
    {
        _automationToggleHandler = handler;
    }

    public void SetCompressionModeToggleHandler(Func<Task> handler)
    {
        _compressionModeToggleHandler = handler;
    }

    public void SetSettingsHandler(Func<Task> handler)
    {
        _settingsHandler = handler;
    }

    public void SetRemoteSettingsHandler(Func<Task> handler)
    {
        _remoteSettingsHandler = handler;
    }

    public void SetProjectsHandler(Func<Task> handler)
    {
        _projectsHandler = handler;
    }

    /// <summary>
    /// Registers the handler invoked when a node is activated in the persistent
    /// left-hand tree pane (thread, remote device, or "+ New Thread").
    /// </summary>
    public void SetProjectsTreeHandler(Func<ProjectsTreeSelection, Task> handler)
    {
        AutomatonDebug.Log("[TREE] SetProjectsTreeHandler: entry");

        if (handler == null)
        {
            AutomatonDebug.LogError("[TREE] SetProjectsTreeHandler: handler is null, ignoring");
            return;
        }

        _projectsTreeHandler = handler;
        AutomatonDebug.Log("[TREE] SetProjectsTreeHandler: exit, handler registered");
    }

    /// <summary>
    /// Supplies the tree pane with the remote/topology services it needs to show
    /// remote sessions and discovered devices, then performs an initial refresh.
    /// </summary>
    public void AttachTreeServices(
        Core.Services.RemoteSessionService? remoteSessionService,
        Core.Services.DeviceTopologyService? deviceTopologyService)
    {
        AutomatonDebug.Log($"[TREE] AttachTreeServices: entry, remoteSessions={remoteSessionService != null}, topology={deviceTopologyService != null}");

        if (_treePane == null)
        {
            AutomatonDebug.Log("[TREE] AttachTreeServices: tree pane not built yet, nothing to attach");
            return;
        }

        TuiApplication.MainLoop.Invoke(() =>
        {
            try
            {
                _treePane.AttachData(remoteSessionService, deviceTopologyService);
                AutomatonDebug.Log("[TREE] AttachTreeServices: tree data attached and refreshed");
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"[TREE] AttachTreeServices: refresh failed: {ex.Message}");
            }
        });

        AutomatonDebug.Log("[TREE] AttachTreeServices: exit");
    }

    /// <summary>
    /// Updates the chat header row (thread · project · model · effort) shown as the
    /// transcript frame title. Called by Application on startup and thread switches.
    /// </summary>
    public void SetChatHeader(string threadName, string projectName, string model, string? effort)
    {
        lock (_lock)
        {
            _headerThreadName = threadName ?? string.Empty;
            _headerProjectName = projectName ?? string.Empty;
            _headerModel = model ?? string.Empty;
            _headerEffort = effort ?? string.Empty;
        }

        UpdateUi();
    }

    /// <summary>Supplies the list of selectable provider/model pairs for the model picker.</summary>
    public void SetModelChoices(IReadOnlyList<(string ProviderId, string Model)> choices)
    {
        lock (_lock)
        {
            _modelChoices.Clear();
            _modelChoices.AddRange(choices);
        }
    }

    /// <summary>Registers the handler invoked when a model is picked (receives the provider id).</summary>
    public void SetModelPickerHandler(Func<string, Task> handler)
    {
        _modelPickerHandler = handler;
    }

    /// <summary>Registers the handler invoked when the user cycles reasoning effort (e key).</summary>
    public void SetReasoningEffortCycleHandler(Func<Task> handler)
    {
        _reasoningEffortCycleHandler = handler;
    }

    /// <summary>Opens (or closes) the model picker overlay (m key).</summary>
    private void ToggleModelPicker()
    {
        RunOnUiThread(() =>
        {
            if (_modelPickerDialog == null)
            {
                return;
            }

            if (_modelChoices.Count == 0)
            {
                AddSystemMessage("No configured providers/models to pick from. Use /settings to add one.");
                return;
            }

            _modelPickerDialog.Visible = !_modelPickerDialog.Visible;
            if (_modelPickerDialog.Visible)
            {
                PopulateModelPickerUnsafe();
                _top?.BringSubviewToFront(_modelPickerDialog);
                _modelPickerList?.SetFocus();
            }
            else
            {
                FocusContent();
            }

            _top?.SetNeedsDisplay();
        });
    }

    private void PopulateModelPickerUnsafe()
    {
        if (_modelPickerList == null)
        {
            return;
        }

        var items = _modelChoices
            .Select(c => $"{c.ProviderId} — {c.Model}")
            .ToList();
        _modelPickerList.SetSource(items);
    }

    /// <summary>Cycles reasoning effort via the registered handler (e key).</summary>
    private void CycleReasoningEffort()
    {
        if (_reasoningEffortCycleHandler == null)
        {
            AddSystemMessage("Reasoning-effort control is not available.");
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await _reasoningEffortCycleHandler();
            }
            catch (Exception ex)
            {
                AddErrorMessage($"Failed to cycle reasoning effort: {ex.Message}");
            }
        });
    }

    /// <summary>Toggles the code preview pane (F9 key).</summary>
    private void ToggleCodePreview()
    {
        RunOnUiThread(() =>
        {
            if (_codeFrame == null)
            {
                return;
            }

            if (_codeFrame.Visible)
            {
                _isCodePreviewDismissed = true;
                _codeFrame.Visible = false;
            }
            else
            {
                _isCodePreviewDismissed = false;
                _codeFrame.Visible = ShouldShowCodeUnsafe();
            }

            UpdateSidePaneLayoutUnsafe(ShouldShowCodeUnsafe());
            _top?.SetNeedsDisplay();
        });
    }

    public async Task<RemoteSettingsDialogResult> ShowRemoteSettingsAsync(
        Automaton.Core.Models.ConnectionConfig config,
        CancellationToken cancellationToken = default)
    {
        return await InvokeOnUiThreadAsync(() =>
        {
            var dialog = new RemoteSettingsDialog(config);
            return dialog.Show();
        }, cancellationToken);
    }

    public async Task<SettingsDialogResult> ShowSettingsDialogAsync(
        Automaton.Core.Models.AppConfig appConfig,
        Automaton.Core.Models.ConnectionConfig connectionConfig,
        Automaton.Core.Services.SyslogConfig syslogConfig,
        string configPath,
        CancellationToken cancellationToken = default)
    {
        return await InvokeOnUiThreadAsync(() =>
        {
            var dialog = new SettingsDialog(appConfig, connectionConfig, syslogConfig, configPath);
            return dialog.Show();
        }, cancellationToken);
    }

    public async Task<ProjectsDialogResult> ShowProjectsDialogAsync(
        Core.Services.RemoteSessionService? remoteSessionService = null,
        Core.Services.DeviceTopologyService? deviceTopologyService = null,
        CancellationToken cancellationToken = default)
    {
        return await InvokeOnUiThreadAsync(() =>
        {
            var dialog = remoteSessionService != null
                ? new ProjectsDialog(remoteSessionService, deviceTopologyService)
                : new ProjectsDialog();
            return dialog.Show();
        }, cancellationToken);
    }

    public async Task<ProviderSettingsDialogResult> ShowProviderSettingsAsync(
        Automaton.Core.Models.AppConfig config,
        string configPath,
        bool isInitialSetup,
        CancellationToken cancellationToken = default)
    {
        return await InvokeOnUiThreadAsync(() =>
        {
            var dialog = new ProviderSettingsDialog(config, configPath, isInitialSetup);
            return dialog.Show();
        }, cancellationToken);
    }

    public async Task<bool> RequestPermissionAsync(string permission)
    {
        lock (_lock)
        {
            if (_fullPermissionMode)
            {
                AddLinesUnsafe("System", $"Permission auto-approved (FULL): {permission}");
                UpdateUi();
                return true;
            }
        }

        AddSystemMessage($"Permission requested: {permission}");

        var permissionResult = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        RunOnUiThread(() =>
        {
            var result = MessageBox.Query(70, 10, "Permission Request", permission, "Allow", "Deny", "Full Permission");
            if (result == 2)
            {
                SetPermissionMode(isFullPermission: true, announce: true, message: "Permission mode: FULL (auto-approve).");
                permissionResult.TrySetResult(true);
                return;
            }

            permissionResult.TrySetResult(result == 0);
        });

        var granted = await permissionResult.Task;
        AddSystemMessage(granted ? "Permission granted." : "Permission denied.");
        return granted;
    }

    public void ClearCodePreview()
    {
        DismissCodePreview();
    }

    public void ClearConversation()
    {
        lock (_lock)
        {
            _history.Clear();
            _queuedInputs.Clear();
            _expandedTranscriptGroups.Clear();
            _streamingAssistantText = string.Empty;
            _latestAssistantCodeLanguage = null;
            _latestAssistantCodeText = null;
            _isCodePreviewDismissed = false;
            _lastEscapePressAt = null;
            ResetInputHistoryNavigationUnsafe();

            if (_widgetHost != null)
            {
                foreach (var widget in _runtimeWidgets.Values)
                {
                    _widgetHost.Remove(widget.View);
                }
            }

            _runtimeWidgets.Clear();
        }

        UpdateUi();
    }

    public async Task<IReadOnlyList<UiWidgetSnapshot>> ListRuntimeWidgetsAsync(CancellationToken cancellationToken = default)
    {
        return await InvokeOnUiThreadAsync(() =>
        {
            lock (_lock)
            {
                return (IReadOnlyList<UiWidgetSnapshot>)_runtimeWidgets.Values
                    .OrderBy(widget => widget.Id, StringComparer.OrdinalIgnoreCase)
                    .Select(CreateSnapshotUnsafe)
                    .ToList()
                    .AsReadOnly();
            }
        }, cancellationToken);
    }

    public async Task<UiWidgetSnapshot> CreateRuntimeWidgetAsync(UiWidgetCreateRequest request, CancellationToken cancellationToken = default)
    {
        return await InvokeOnUiThreadAsync(() =>
        {
            ArgumentNullException.ThrowIfNull(request);

            lock (_lock)
            {
                var widgetId = request.Id?.Trim();
                if (string.IsNullOrWhiteSpace(widgetId))
                {
                    throw new ArgumentException("Widget id is required.", nameof(request));
                }

                if (_runtimeWidgets.ContainsKey(widgetId))
                {
                    throw new InvalidOperationException($"A widget with id '{widgetId}' already exists.");
                }

                var widgetType = NormalizeWidgetType(request.Type);
                var state = CreateRuntimeWidgetStateUnsafe(widgetId, widgetType, request);

                _runtimeWidgets.Add(widgetId, state);
                _widgetHost?.Add(state.View);
                UpdateSidePaneLayoutUnsafe(ShouldShowCodeUnsafe());

                return CreateSnapshotUnsafe(state);
            }
        }, cancellationToken);
    }

    public async Task<UiWidgetSnapshot> UpdateRuntimeWidgetAsync(
        string widgetId,
        UiWidgetUpdateRequest request,
        CancellationToken cancellationToken = default)
    {
        return await InvokeOnUiThreadAsync(() =>
        {
            ArgumentNullException.ThrowIfNull(request);

            lock (_lock)
            {
                if (!_runtimeWidgets.TryGetValue(widgetId, out var state))
                {
                    throw new InvalidOperationException($"Widget '{widgetId}' was not found.");
                }

                if (request.Text != null)
                {
                    state.Text = request.Text;
                }

                if (request.Title != null)
                {
                    state.Title = request.Title;
                }

                if (request.X.HasValue)
                {
                    state.X = request.X.Value;
                }

                if (request.Y.HasValue)
                {
                    state.Y = request.Y.Value;
                }

                if (request.Width.HasValue)
                {
                    state.Width = request.Width.Value;
                }

                if (request.Height.HasValue)
                {
                    state.Height = request.Height.Value;
                }

                if (request.IsChecked.HasValue)
                {
                    state.IsChecked = request.IsChecked.Value;
                }

                if (request.IsReadOnly.HasValue)
                {
                    state.IsReadOnly = request.IsReadOnly.Value;
                }

                ApplyStateToViewUnsafe(state);
                UpdateSidePaneLayoutUnsafe(ShouldShowCodeUnsafe());

                return CreateSnapshotUnsafe(state);
            }
        }, cancellationToken);
    }

    public async Task<bool> RemoveRuntimeWidgetAsync(string widgetId, CancellationToken cancellationToken = default)
    {
        return await InvokeOnUiThreadAsync(() =>
        {
            lock (_lock)
            {
                if (!_runtimeWidgets.TryGetValue(widgetId, out var state))
                {
                    return false;
                }

                _widgetHost?.Remove(state.View);
                _runtimeWidgets.Remove(widgetId);
                UpdateSidePaneLayoutUnsafe(ShouldShowCodeUnsafe());
                return true;
            }
        }, cancellationToken);
    }

    public void RequestStop()
    {
        if (_disposed || !_initialized)
        {
            return;
        }

        _inputChannel.Writer.TryWrite(null);
        RunOnUiThread(() => TuiApplication.RequestStop());
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        StopBusyPulse();
        _disposed = true;
        _treeRefreshTimer?.Dispose();
        _treeRefreshTimer = null;
        _inputChannel.Writer.TryComplete();
        GC.SuppressFinalize(this);
    }

    private void InitializeUi()
    {
        // Use the NetDriver on all platforms for better terminal compatibility
        // Curses driver on Linux can cause terminal corruption issues
        TuiApplication.UseSystemConsole = true;

        TuiApplication.Init();
        ApplyAmberGreenTheme();
        _top = TuiApplication.Top;
        _top.KeyPress += OnTopLevelKeyPress;

        _statusLabel = new Label("Ready")
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            ColorScheme = Colors.Menu
        };

        _contentArea = new View
        {
            X = TreePaneWidth,
            Y = 1,
            Width = Dim.Fill(),
            Height = Dim.Fill(InputFrameHeight),
            CanFocus = false
        };

        _treePane = new TreePane
        {
            X = 0,
            Y = 1,
            Width = Dim.Sized(TreePaneWidth),
            Height = Dim.Fill(InputFrameHeight),
            CanFocus = true
        };
        _treePane.NodeActivated += OnProjectsTreeActivated;

        _permissionButton = new Button(GetPermissionButtonText())
        {
            X = 1,
            Y = 0,
            Width = 14,
            ColorScheme = Colors.Base
        };
        _permissionButton.Clicked += TogglePermissionMode;
        _permissionButton.KeyPress += OnNonInputKeyPress;

        _automationButton = new Button(GetAutomationButtonText())
        {
            X = Pos.Right(_permissionButton) + 1,
            Y = 0,
            Width = 12,
            ColorScheme = Colors.Base
        };
        _automationButton.Clicked += ToggleAutomationMode;
        _automationButton.KeyPress += OnNonInputKeyPress;

        _controlsFrame = new FrameView("Controls")
        {
            X = Pos.Percent(TranscriptPercent),
            Y = 0,
            Width = Dim.Fill(),
            Height = ControlsFrameHeight,
            ColorScheme = Colors.Base
        };

        _transcriptFrame = new FrameView("Chat")
        {
            X = 0,
            Y = 0,
            Width = Dim.Percent(TranscriptPercent),
            Height = Dim.Fill(),
            ColorScheme = Colors.Base
        };

        _transcriptView = new TranscriptView
        {
            X = 0,
            Y = 1,
            Width = Dim.Fill(1),
            Height = Dim.Fill(),
            ColorScheme = TranscriptScheme,
            CanFocus = true
        };
        _transcriptFrame.Add(_transcriptView);
        _transcriptView.KeyPress += OnTranscriptKeyPress;
        _transcriptView.ToggleEntryRequested = ToggleTranscriptGroup;

        // Add scrollbar for the transcript view
        _transcriptScrollBar = new ScrollBarView(_transcriptView, isVertical: true, showBothScrollIndicator: false)
        {
            X = Pos.AnchorEnd(1),
            Y = 1,
            Width = 1,
            Height = Dim.Fill(),
            Size = 1  // Will be updated in UpdateUi
        };
        _transcriptScrollBar.ChangedPosition += () =>
        {
            if (_transcriptView != null)
            {
                _transcriptView.SetTopRow(_transcriptScrollBar.Position);
            }
        };
        _transcriptFrame.Add(_transcriptScrollBar);

        _codeFrame = new FrameView("Code")
        {
            X = Pos.Percent(65),
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(),
            ColorScheme = Colors.Base,
            Visible = false
        };

        _codeView = new TextView
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(),
            ReadOnly = true,
            WordWrap = false,
            ColorScheme = TextAreaScheme,
            WantMousePositionReports = true,
            WantContinuousButtonPressed = true
        };
        _codeView.KeyPress += OnNonInputKeyPress;
        _codeFrame.Add(_codeView);

        _widgetHost = new View
        {
            X = Pos.Percent(65),
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(),
            ColorScheme = TranscriptScheme,
            CanFocus = false,
            Visible = false
        };

        _queueFrame = new FrameView("Queue")
        {
            X = 0,
            Y = Pos.AnchorEnd(InputFrameHeight + QueueFrameHeight),
            Width = Dim.Fill(),
            Height = QueueFrameHeight,
            ColorScheme = Colors.Base,
            Visible = false
        };

        _queueHost = new View
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(),
            ColorScheme = TranscriptScheme,
            CanFocus = false
        };
        _queueFrame.Add(_queueHost);

        _inputFrame = new FrameView
        {
            X = 0,
            Y = Pos.AnchorEnd(InputFrameHeight),
            Width = Dim.Fill(),
            Height = InputFrameHeight,
            ColorScheme = Colors.Base
        };

        _busyLabel = new Label(_busyIndicatorText)
        {
            X = 1,
            Y = 0,
            Width = 12,
            ColorScheme = Colors.Base,
            Visible = false
        };

        _busyIndicator = new ProgressBar
        {
            X = Pos.Right(_busyLabel) + 1,
            Y = 0,
            Width = Dim.Percent(12),
            Height = 1,
            ColorScheme = Colors.Base,
            ProgressBarStyle = ProgressBarStyle.MarqueeContinuous,
            ProgressBarFormat = ProgressBarFormat.Simple,
            BidirectionalMarquee = true,
            Visible = false
        };

        _inputField = new ComposerView
        {
            X = 1,
            Y = 1,
            Width = Dim.Fill(1),
            Height = InputMinVisibleLines,
            ColorScheme = TextAreaScheme,
            DesiredCursorVisibility = CursorVisibility.Default,
            WantMousePositionReports = true,
            WantContinuousButtonPressed = true
        };
        if (_inputField.ContextMenu != null)
        {
            _inputField.ContextMenu.MouseFlags =
                MouseFlags.Button2Pressed |
                MouseFlags.Button2Released |
                MouseFlags.Button2Clicked |
                MouseFlags.Button3Pressed |
                MouseFlags.Button3Released |
                MouseFlags.Button3Clicked;
        }
        _inputField.ContextMenuRequested = ShowInputContextMenu;
        _inputField.KeyPress += OnInputKeyPress;
        _inputField.TextChanged += UpdateInputFieldHeight;

        _compactionOverlay = new BlockingOverlayView
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(),
            ColorScheme = Colors.Dialog,
            Visible = false
        };
        _compactionOverlay.KeyPress += args => args.Handled = true;

        _compactionDialog = new Dialog("Compaction", CompactionDialogWidth, CompactionDialogHeight)
        {
            ColorScheme = Colors.Dialog,
            CanFocus = false,
            Modal = true,
            Visible = false
        };

        _compactionDialogLabel = new Label(DefaultCompactionStatusText)
        {
            X = 1,
            Y = 0,
            Width = Dim.Fill(1),
            Height = 2,
            ColorScheme = Colors.Dialog,
            CanFocus = false
        };
        _compactionDialog.Add(_compactionDialogLabel);

        _pageUpButton = new Button("PgUp")
        {
            X = 1,
            Y = 1,
            Width = 8,
            ColorScheme = Colors.Base
        };
        _pageUpButton.Clicked += () =>
        {
            PageTranscript(-1);
            FocusInput();
        };
        _pageUpButton.KeyPress += OnNonInputKeyPress;

        _compressionButton = new Button(GetCompressionButtonText())
        {
            X = Pos.Right(_pageUpButton) + 1,
            Y = 1,
            Width = 11,
            ColorScheme = Colors.Base
        };
        _compressionButton.Clicked += ToggleCompressionMode;
        _compressionButton.KeyPress += OnNonInputKeyPress;

        _pageDownButton = new Button("PgDown")
        {
            X = Pos.Right(_compressionButton) + 1,
            Y = 1,
            Width = 10,
            ColorScheme = Colors.Base
        };
        _pageDownButton.Clicked += () =>
        {
            PageTranscript(1);
            FocusInput();
        };
        _pageDownButton.KeyPress += OnNonInputKeyPress;

        _settingsButton = new Button("Settings")
        {
            X = 1,
            Y = 2,
            Width = 10,
            ColorScheme = Colors.Base
        };
        _settingsButton.Clicked += OpenSettings;
        _settingsButton.KeyPress += OnNonInputKeyPress;

        _projectsButton = new Button("Projects")
        {
            X = Pos.Right(_settingsButton) + 1,
            Y = 2,
            Width = 10,
            ColorScheme = Colors.Base
        };
        _projectsButton.Clicked += OpenProjects;
        _projectsButton.KeyPress += OnNonInputKeyPress;

        _controlsFrame.Add(_permissionButton, _automationButton, _pageUpButton, _compressionButton, _pageDownButton, _settingsButton, _projectsButton);
        _inputFrame.Add(_busyLabel, _busyIndicator, _inputField);
        _contentArea.Add(_transcriptFrame, _controlsFrame, _codeFrame, _widgetHost);
        _top.Add(_statusLabel, _treePane, _contentArea, _queueFrame, _inputFrame, _compactionOverlay, _compactionDialog);

        _helpDialog = CreateHelpDialog();
        _top.Add(_helpDialog);
        _modelPickerDialog = CreateModelPickerDialog();
        _top.Add(_modelPickerDialog);

        _treeRefreshTimer = new Timer(OnTreeRefreshTick, null, TreeRefreshIntervalMs, TreeRefreshIntervalMs);

        UpdateInputFieldHeight();
        UpdateSidePaneLayoutUnsafe(false);
        UpdateUi();
    }

    private static void ApplyAmberGreenTheme()
    {
        Colors.TopLevel = CreateColorScheme(Color.BrightYellow, Color.Black, Color.Black, Color.Brown);
        Colors.Base = CreateColorScheme(Color.BrightGreen, Color.Black, Color.Black, Color.Brown);
        Colors.Dialog = CreateColorScheme(Color.BrightYellow, Color.Black, Color.Black, Color.Green);
        Colors.Menu = CreateColorScheme(Color.BrightYellow, Color.Black, Color.Black, Color.Green);
        Colors.Error = CreateColorScheme(Color.BrightRed, Color.Black, Color.White, Color.Red);
    }

    private static ColorScheme CreateColorScheme(Color foreground, Color background, Color focusForeground, Color focusBackground)
    {
        return CreateColorScheme(foreground, background, focusForeground, focusBackground, Color.DarkGray, background);
    }

    private static ColorScheme CreateColorScheme(
        Color foreground,
        Color background,
        Color focusForeground,
        Color focusBackground,
        Color disabledForeground,
        Color disabledBackground)
    {
        return new ColorScheme
        {
            Normal = Terminal.Gui.Attribute.Make(foreground, background),
            Focus = Terminal.Gui.Attribute.Make(focusForeground, focusBackground),
            HotNormal = Terminal.Gui.Attribute.Make(Color.BrightYellow, background),
            HotFocus = Terminal.Gui.Attribute.Make(Color.White, focusBackground),
            Disabled = Terminal.Gui.Attribute.Make(disabledForeground, disabledBackground)
        };
    }

    private void TogglePermissionMode()
    {
        SetPermissionMode(
            isFullPermission: !_fullPermissionMode,
            announce: true,
            message: !_fullPermissionMode
                ? "Permission mode: FULL (auto-approve)."
                : "Permission mode: ASK (confirmation required).");
    }

    private void OpenSettings()
    {
        if (_settingsHandler == null)
        {
            return;
        }

        _ = Task.Run(_settingsHandler);
    }

    private void OpenRemoteSettings()
    {
        if (_remoteSettingsHandler == null)
        {
            return;
        }

        _ = Task.Run(_remoteSettingsHandler);
    }

    private void OpenProjects()
    {
        // The persistent left tree replaces the modal Projects dialog: focus it.
        FocusTreePane();
    }

    /// <summary>Focuses the persistent tree pane (used by the Projects button and /projects).</summary>
    public void FocusTreePane()
    {
        RunOnUiThread(() =>
        {
            if (_treePane == null)
            {
                return;
            }

            if (!_treeVisible)
            {
                _treeVisible = true;
                ApplyTreeVisibilityUnsafe();
            }

            _treePane.FocusTree();
            _top?.SetNeedsDisplay();
        });
    }

    /// <summary>Focuses the content pane (chat area).</summary>
    private void FocusContent()
    {
        RunOnUiThread(() =>
        {
            if (_inputRequestedEnabled)
            {
                _inputField?.SetFocus();
            }
            else
            {
                _transcriptView?.SetFocus();
            }

            _top?.SetNeedsDisplay();
        });
    }

    /// <summary>Cycles focus between the tree pane and the content area (Tab / F6).</summary>
    private void CycleFocus()
    {
        RunOnUiThread(() =>
        {
            if (_treePane == null || _inputField == null)
            {
                return;
            }

            if (_treePane.IsFocused())
            {
                FocusContent();
            }
            else
            {
                FocusTreePane();
            }

            _top?.SetNeedsDisplay();
        });
    }

    /// <summary>Toggles the persistent tree pane visibility (t key, spec §3.1 narrow terminals).</summary>
    private void ToggleTreeVisibility()
    {
        RunOnUiThread(() =>
        {
            _treeVisible = !_treeVisible;
            ApplyTreeVisibilityUnsafe();
            _top?.SetNeedsDisplay();
        });
    }

    private void ApplyTreeVisibilityUnsafe()
    {
        if (_treePane == null || _contentArea == null)
        {
            return;
        }

        _treePane.Visible = _treeVisible;
        // When the tree is hidden, the content area takes the full width.
        _contentArea.X = _treeVisible ? TreePaneWidth : 0;
    }

    private void ToggleHelpDialog()
    {
        RunOnUiThread(() =>
        {
            if (_helpDialog == null)
            {
                return;
            }

            _helpDialog.Visible = !_helpDialog.Visible;
            if (_helpDialog.Visible)
            {
                _top?.BringSubviewToFront(_helpDialog);
                _helpDialog.SetFocus();
            }
            else
            {
                FocusContent();
            }

            _top?.SetNeedsDisplay();
        });
    }

    private static Dialog CreateHelpDialog()
    {
        var helpText = string.Join(Environment.NewLine,
            "Automaton CLI — keybindings",
            "",
            "Tree pane:",
            "  ↑/↓            move selection",
            "  ←/→ or +/-     collapse / expand",
            "  Enter          open node (thread, device, page)",
            "  r              refresh tree",
            "  n              new thread under project",
            "",
            "Global:",
            "  Tab / F6       cycle focus (tree ↔ content)",
            "  t              toggle tree visibility",
            "  m              switch model (provider — model)",
            "  ?              this help",
            "  Ctrl+Q         quit",
            "  Esc            cancel current model run / dismiss",
            "",
            "Content pane (existing keys unchanged):",
            "  PgUp/PgDn      scroll transcript",
            "  Ctrl+C/A/V/X   clipboard",
            "  F4             dismiss code preview",
            "",
            "Slash commands: /clear /compact /showcontext /settings",
            "  /connection /devices /session /projects /quit");

        var dialog = new Dialog("Help", 72, 20)
        {
            ColorScheme = Colors.Dialog,
            CanFocus = true,
            Modal = false,
            Visible = false
        };

        var label = new Label(helpText)
        {
            X = 1,
            Y = 1,
            Width = Dim.Fill(1),
            Height = Dim.Fill(1),
            ColorScheme = Colors.Dialog
        };
        dialog.Add(label);
        dialog.KeyPress += args =>
        {
            if (args.KeyEvent.Key == Key.Esc || args.KeyEvent.Key == Key.Q)
            {
                args.Handled = true;
                dialog.Visible = false;
                dialog.SuperView?.SetNeedsDisplay();
            }
        };
        return dialog;
    }

    private Dialog CreateModelPickerDialog()
    {
        var dialog = new Dialog("Select model (Enter picks, Esc closes)", 62, 14)
        {
            ColorScheme = Colors.Dialog,
            CanFocus = true,
            Modal = false,
            Visible = false
        };

        _modelPickerList = new ListView
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(2),
            ColorScheme = Colors.Base
        };
        _modelPickerList.OpenSelectedItem += _ => SelectModelFromPicker();
        dialog.Add(_modelPickerList);

        var okButton = new Button("Select")
        {
            X = 1,
            Y = Pos.Bottom(_modelPickerList),
            ColorScheme = Colors.Base
        };
        okButton.Clicked += SelectModelFromPicker;

        var cancelButton = new Button("Cancel")
        {
            X = Pos.Right(okButton) + 1,
            Y = Pos.Bottom(_modelPickerList),
            ColorScheme = Colors.Base
        };
        cancelButton.Clicked += () =>
        {
            dialog.Visible = false;
            FocusContent();
            dialog.SuperView?.SetNeedsDisplay();
        };
        dialog.Add(okButton, cancelButton);

        dialog.KeyPress += args =>
        {
            if (args.KeyEvent.Key == Key.Esc)
            {
                args.Handled = true;
                dialog.Visible = false;
                FocusContent();
                dialog.SuperView?.SetNeedsDisplay();
            }
        };

        return dialog;
    }

    private void SelectModelFromPicker()
    {
        if (_modelPickerList == null || _modelPickerDialog == null || _modelPickerHandler == null)
        {
            return;
        }

        var index = _modelPickerList.SelectedItem;
        if (index < 0 || index >= _modelChoices.Count)
        {
            return;
        }

        var providerId = _modelChoices[index].ProviderId;
        _modelPickerDialog.Visible = false;
        _modelPickerDialog.SuperView?.SetNeedsDisplay();
        FocusContent();

        var handler = _modelPickerHandler;
        _ = Task.Run(async () =>
        {
            try
            {
                await handler(providerId);
            }
            catch (Exception ex)
            {
                AddErrorMessage($"Failed to switch model: {ex.Message}");
            }
        });
    }

    /// <summary>
    /// Handles activation of a node in the persistent tree pane. Runs the
    /// registered handler off the UI thread so the switch cannot deadlock the
    /// main loop.
    /// </summary>
    private void OnProjectsTreeActivated(ProjectsTreeSelection selection)
    {
        AutomatonDebug.Log("[TREE] OnProjectsTreeActivated: entry");

        if (selection == null)
        {
            AutomatonDebug.LogError("[TREE] OnProjectsTreeActivated: selection is null, discarding");
            return;
        }

        if (_projectsTreeHandler == null)
        {
            AutomatonDebug.Log("[TREE] OnProjectsTreeActivated: no handler registered, discarding activation");
            return;
        }

        AutomatonDebug.Log($"[TREE] OnProjectsTreeActivated: project={selection.ProjectId}, thread={selection.ThreadId}, device={selection.RemoteDeviceId}, newThread={selection.IsCreateNewThread}, topLevel={selection.TopLevelAction}");

        var handler = _projectsTreeHandler;
        _ = Task.Run(async () =>
        {
            try
            {
                await handler(selection);
                AutomatonDebug.Log("[TREE] OnProjectsTreeActivated: handler completed");
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"[TREE] OnProjectsTreeActivated: handler failed: {ex.Message}");
            }
        });

        AutomatonDebug.Log("[TREE] OnProjectsTreeActivated: exit");
    }

    /// <summary>
    /// Periodic tree refresh so newly created threads and device
    /// connect/disconnect events show up without a manual refresh.
    /// </summary>
    private void OnTreeRefreshTick(object? state)
    {
        if (_treePane == null)
        {
            return;
        }

        if (_disposed || !_initialized)
        {
            AutomatonDebug.Log("[TREE] OnTreeRefreshTick: console disposed or not initialized, skipping refresh");
            return;
        }

        TuiApplication.MainLoop.Invoke(() =>
        {
            try
            {
                _treePane.Refresh();
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"[TREE] OnTreeRefreshTick: refresh failed: {ex.Message}");
            }
        });
    }

    private void OnInputKeyPress(View.KeyEventEventArgs args)
    {
        if (TryHandleCompactionDialogKeyPress(args))
        {
            return;
        }

        if (TryHandleInputClipboardShortcut(args))
        {
            return;
        }

        if (TryHandleTranscriptNavigation(args))
        {
            return;
        }

        if (TryClearInputOnEscape(args))
        {
            return;
        }

        if (TryHandleEscapeCancellation(args))
        {
            return;
        }

        if (MatchesSpecialKey(args.KeyEvent, Key.CursorUp, requireCtrl: true))
        {
            NavigateInputHistory(-1);
            args.Handled = true;
            return;
        }

        if (MatchesSpecialKey(args.KeyEvent, Key.CursorDown, requireCtrl: true))
        {
            NavigateInputHistory(1);
            args.Handled = true;
            return;
        }

        if (MatchesSpecialKey(args.KeyEvent, Key.CursorLeft))
        {
            _inputField?.MoveCursorLeft();
            args.Handled = true;
            return;
        }

        if (MatchesSpecialKey(args.KeyEvent, Key.CursorRight))
        {
            _inputField?.MoveCursorRight();
            args.Handled = true;
            return;
        }

        if (TryHandleBoundaryHistoryNavigation(args))
        {
            return;
        }

        if (MatchesSpecialKey(args.KeyEvent, Key.CursorUp))
        {
            _inputField?.MoveCursorUp();
            args.Handled = true;
            return;
        }

        if (MatchesSpecialKey(args.KeyEvent, Key.CursorDown))
        {
            _inputField?.MoveCursorDown();
            args.Handled = true;
            return;
        }

        if (MatchesSpecialKey(args.KeyEvent, Key.Home))
        {
            _inputField?.MoveCursorHome();
            args.Handled = true;
            return;
        }

        if (MatchesSpecialKey(args.KeyEvent, Key.End))
        {
            _inputField?.MoveCursorEnd();
            args.Handled = true;
            return;
        }

        if (args.KeyEvent.KeyValue == 8)
        {
            _inputField?.DeleteBackward();
            args.Handled = true;
            return;
        }

        if (args.KeyEvent.Key == Key.Delete || args.KeyEvent.KeyValue == 127)
        {
            _inputField?.DeleteForward();
            args.Handled = true;
            return;
        }

        if (args.KeyEvent.Key == Key.Enter)
        {
            SubmitInput();
            args.Handled = true;
            return;
        }

        if (TryHandleDirectInputTyping(args))
        {
            return;
        }

        if (ShouldResetInputHistoryNavigation(args.KeyEvent))
        {
            lock (_lock)
            {
                if (_inputHistoryIndex >= 0 && _inputField != null)
                {
                    _inputHistoryDraft = _inputField.Text?.ToString() ?? string.Empty;
                    _inputHistoryIndex = -1;
                }
            }
        }

        TryRedirectTypingToInput(args);
    }

    private void OnTopLevelKeyPress(View.KeyEventEventArgs args)
    {
        if (TryHandleCompactionDialogKeyPress(args))
        {
            return;
        }

        // Global shell keys (keyboard-first navigation, spec §3.2).
        if (args.KeyEvent.IsCtrl && (args.KeyEvent.Key & Key.Q) == Key.Q)
        {
            args.Handled = true;
            AddSystemMessage("Quitting...");
            RequestStop();
            return;
        }

        if (MatchesSpecialKey(args.KeyEvent, Key.Tab) || MatchesSpecialKey(args.KeyEvent, Key.F6))
        {
            args.Handled = true;
            CycleFocus();
            return;
        }

        if (MatchesSpecialKey(args.KeyEvent, Key.t) || MatchesSpecialKey(args.KeyEvent, Key.T))
        {
            args.Handled = true;
            ToggleTreeVisibility();
            return;
        }

        if (MatchesSpecialKey(args.KeyEvent, Key.m) || MatchesSpecialKey(args.KeyEvent, Key.M))
        {
            args.Handled = true;
            ToggleModelPicker();
            return;
        }

        if (MatchesSpecialKey(args.KeyEvent, (Key)'?'))
        {
            args.Handled = true;
            ToggleHelpDialog();
            return;
        }

        if (args.KeyEvent.IsAlt)
        {
            var altKey = (Key)((uint)args.KeyEvent.Key & ~((uint)Key.AltMask | (uint)Key.CtrlMask | (uint)Key.ShiftMask));
            if (altKey >= Key.D1 && altKey <= Key.D6)
            {
                args.Handled = true;
                // Alt+1..6: page shortcuts. Only the chat page exists today;
                // route everything to content focus for now (pages arrive in Phase 3).
                FocusContent();
                return;
            }
        }

        if (TryHandleTranscriptNavigation(args))
        {
            return;
        }

        if (TryClearInputOnEscape(args))
        {
            return;
        }

        if (TryHandleEscapeCancellation(args))
        {
            return;
        }

        if (args.KeyEvent.Key == Key.F4)
        {
            DismissCodePreview();
            args.Handled = true;
            return;
        }

        TryRedirectTypingToInput(args);
    }

    private void OnNonInputKeyPress(View.KeyEventEventArgs args)
    {
        if (TryHandleCompactionDialogKeyPress(args))
        {
            return;
        }

        if (TryHandleTranscriptNavigation(args))
        {
            return;
        }

        if (TryClearInputOnEscape(args))
        {
            return;
        }

        if (TryHandleEscapeCancellation(args))
        {
            return;
        }

        TryRedirectTypingToInput(args);
    }

    private void OnTranscriptKeyPress(View.KeyEventEventArgs args)
    {
        if (TryHandleCompactionDialogKeyPress(args))
        {
            return;
        }

        if (_transcriptView != null && TryHandleTranscriptClipboardShortcut(args, _transcriptView))
        {
            return;
        }

        OnNonInputKeyPress(args);
    }

    private void OnInputMouseClick(View.MouseEventArgs args)
    {
        if (_inputField == null)
        {
            return;
        }

        var flags = args.MouseEvent.Flags;
        if ((flags & (MouseFlags.Button2Pressed |
                      MouseFlags.Button2Released |
                      MouseFlags.Button2Clicked |
                      MouseFlags.Button3Pressed |
                      MouseFlags.Button3Released |
                      MouseFlags.Button3Clicked)) == 0)
        {
            return;
        }

        ShowInputContextMenu(args.MouseEvent.X, args.MouseEvent.Y);
        args.Handled = true;
    }

    private void SubmitInput()
    {
        if (IsCompactionInProgress())
        {
            return;
        }

        var text = _inputField?.Text?.ToString() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        RecordInputHistory(text);

        if (_inputField != null)
        {
            _inputField.Text = string.Empty;
            SetInputCursorPosition(0);
            UpdateInputFieldHeight();
        }

        if (IsAssistantBusy())
        {
            lock (_lock)
            {
                _queuedInputs.Add(new QueuedInputItem(Guid.NewGuid().ToString(), text, DateTimeOffset.Now));
            }

            UpdateUi();
            FocusInput();
            return;
        }

        _inputChannel.Writer.TryWrite(text);
        FocusInput();
    }

    private void AddLines(string role, string message)
    {
        lock (_lock)
        {
            AddLinesUnsafe(role, message);
        }

        UpdateUi();
    }

    private void AddLinesUnsafe(string role, string message)
    {
        foreach (var line in message.Replace("\r\n", "\n").Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            _history.Add(new ChatEntry(Guid.NewGuid().ToString(), DateTime.Now.ToString("HH:mm:ss"), role, line));
        }

        if (_history.Count > 2000)
        {
            _history.RemoveRange(0, _history.Count - 2000);
        }
    }

    private void AddAssistantContentUnsafe(string message)
    {
        var transcriptMessage = PrepareAssistantTranscriptUnsafe(message, out var codeBlock);
        if (codeBlock.HasValue)
        {
            _isCodePreviewDismissed = false;
        }

        _latestAssistantCodeLanguage = codeBlock?.Language;
        _latestAssistantCodeText = codeBlock?.Code;
        AddLinesUnsafe("Assistant", transcriptMessage);
    }

    private void DismissCodePreview()
    {
        lock (_lock)
        {
            _isCodePreviewDismissed = true;
        }

        UpdateUi();
    }

    private RuntimeWidgetState CreateRuntimeWidgetStateUnsafe(string widgetId, string widgetType, UiWidgetCreateRequest request)
    {
        var text = request.Text ?? string.Empty;
        var title = request.Title;
        var x = Math.Max(0, request.X ?? 0);
        var y = Math.Max(0, request.Y ?? 0);
        var width = Math.Max(1, request.Width ?? GetDefaultWidth(widgetType, text));
        var height = Math.Max(1, request.Height ?? GetDefaultHeight(widgetType));
        var isChecked = request.IsChecked;
        var isReadOnly = request.IsReadOnly;

        View view = widgetType switch
        {
            "label" => new Label(text)
            {
                ColorScheme = TranscriptScheme,
                CanFocus = false
            },
            "button" => new Button(text)
            {
                ColorScheme = Colors.Base
            },
            "checkbox" => new CheckBox
            {
                ColorScheme = Colors.Base
            },
            "textfield" => new TextField(text)
            {
                ColorScheme = TextAreaScheme,
                WantMousePositionReports = true,
                WantContinuousButtonPressed = true
            },
            "textarea" => new TextView
            {
                Text = text,
                WordWrap = true,
                ColorScheme = TextAreaScheme,
                WantMousePositionReports = true,
                WantContinuousButtonPressed = true
            },
            "frame" => new FrameView
            {
                ColorScheme = Colors.Base
            },
            _ => throw new InvalidOperationException($"Unsupported widget type '{widgetType}'.")
        };

        var state = new RuntimeWidgetState
        {
            Id = widgetId,
            Type = widgetType,
            View = view,
            Text = text,
            Title = title,
            X = x,
            Y = y,
            Width = width,
            Height = height,
            IsChecked = isChecked,
            IsReadOnly = isReadOnly
        };

        ApplyStateToViewUnsafe(state);
        HookWidgetEventsUnsafe(state);

        return state;
    }

    private void HookWidgetEventsUnsafe(RuntimeWidgetState state)
    {
        state.View.KeyPress += OnNonInputKeyPress;

        if (state.View is Button button)
        {
            button.Clicked += () => OnRuntimeWidgetEvent(state.Id, "clicked");
        }

        if (state.View is CheckBox checkBox)
        {
            checkBox.Toggled += isChecked =>
            {
                lock (_lock)
                {
                    if (_runtimeWidgets.TryGetValue(state.Id, out var widgetState))
                    {
                        widgetState.IsChecked = isChecked;
                        RecordWidgetEventUnsafe(widgetState, isChecked ? "checked" : "unchecked");
                    }
                }

                AddSystemMessage($"UI widget event: {state.Id} {(isChecked ? "checked" : "unchecked")}.");
            };
        }
    }

    private void ApplyStateToViewUnsafe(RuntimeWidgetState state)
    {
        state.X = Math.Max(0, state.X);
        state.Y = Math.Max(0, state.Y);
        state.Width = Math.Max(1, state.Width);
        state.Height = Math.Max(1, state.Height);

        var view = state.View;
        view.X = state.X;
        view.Y = state.Y;
        view.Width = state.Width;
        view.Height = state.Height;

        switch (view)
        {
            case Label label:
                label.Text = state.Text ?? string.Empty;
                break;

            case Button button:
                button.Text = state.Text ?? string.Empty;
                break;

            case CheckBox checkBox:
                checkBox.Text = state.Text ?? string.Empty;
                checkBox.Checked = state.IsChecked ?? false;
                break;

            case TextField textField:
                textField.Text = state.Text ?? string.Empty;
                textField.ReadOnly = state.IsReadOnly ?? false;
                break;

            case TextView textView:
                textView.Text = state.Text ?? string.Empty;
                textView.ReadOnly = state.IsReadOnly ?? false;
                break;

            case FrameView frameView:
                frameView.Title = state.Title ?? state.Text ?? string.Empty;
                break;
        }

        _top?.SetNeedsDisplay();
    }

    private void UpdateSidePaneLayoutUnsafe(bool hasCode)
    {
        if (_transcriptView == null || _widgetHost == null || _codeFrame == null || _inputFrame == null || _queueFrame == null || _controlsFrame == null)
        {
            return;
        }

        var hasWidgets = _runtimeWidgets.Count > 0;
        var bottomReservedHeight = GetBottomReservedHeightUnsafe();
        var hasSidePane = hasCode || hasWidgets;
        var sidePaneTop = Pos.Bottom(_controlsFrame);

        _transcriptView.Width = Dim.Percent(TranscriptPercent);
        _transcriptView.Height = Dim.Fill(bottomReservedHeight);
        _controlsFrame.X = Pos.Percent(TranscriptPercent);
        _controlsFrame.Y = 0;
        _controlsFrame.Width = Dim.Fill();
        _controlsFrame.Height = ControlsFrameHeight;
        _codeFrame.Visible = hasCode;
        _widgetHost.Visible = hasWidgets;
        _queueFrame.Visible = _queuedInputs.Count > 0;
        _queueFrame.Y = Pos.AnchorEnd(bottomReservedHeight);
        _inputFrame.Y = Pos.AnchorEnd(InputFrameHeight);

        if (!hasSidePane)
        {
            _top?.SetNeedsDisplay();
            return;
        }

        if (hasCode && hasWidgets)
        {
            _codeFrame.X = Pos.Percent(TranscriptPercent);
            _codeFrame.Y = sidePaneTop;
            _codeFrame.Width = Dim.Fill();
            _codeFrame.Height = Dim.Fill();

            _widgetHost.X = Pos.Percent(TranscriptPercent);
            _widgetHost.Y = Pos.Bottom(_codeFrame);
            _widgetHost.Width = Dim.Fill();
            _widgetHost.Height = Dim.Fill();
        }
        else if (hasCode)
        {
            _codeFrame.X = Pos.Percent(TranscriptPercent);
            _codeFrame.Y = sidePaneTop;
            _codeFrame.Width = Dim.Fill();
            _codeFrame.Height = Dim.Fill();
        }
        else
        {
            _widgetHost.X = Pos.Percent(TranscriptPercent);
            _widgetHost.Y = sidePaneTop;
            _widgetHost.Width = Dim.Fill();
            _widgetHost.Height = Dim.Fill();
        }

        _top?.SetNeedsDisplay();
    }

    private void UpdateQueueUiUnsafe(IReadOnlyList<QueuedInputItem> queuedInputs)
    {
        if (_queueFrame == null || _queueHost == null)
        {
            return;
        }

        _queueFrame.Title = queuedInputs.Count == 0 ? "Queue" : $"Queue ({queuedInputs.Count})";
        _queueFrame.Visible = queuedInputs.Count > 0;
        _queueHost.RemoveAll();

        var visibleItems = queuedInputs.Take(QueueVisibleRows).ToList();
        for (var index = 0; index < visibleItems.Count; index++)
        {
            var queuedItem = visibleItems[index];
            var row = index;

            var label = new Label(BuildQueuedInputLabel(index, queuedItem.Text))
            {
                X = 0,
                Y = row,
                Width = Dim.Fill(QueueCancelButtonWidth + QueueImmediateButtonWidth + QueueActionButtonSpacing + 2),
                ColorScheme = TranscriptScheme,
                CanFocus = false
            };

            var cancelButton = new Button("Cancel")
            {
                X = Pos.AnchorEnd(QueueCancelButtonWidth + QueueImmediateButtonWidth + QueueActionButtonSpacing + 1),
                Y = row,
                Width = QueueCancelButtonWidth,
                ColorScheme = Colors.Base
            };
            cancelButton.Clicked += () => CancelQueuedInput(queuedItem.Id);
            cancelButton.KeyPress += OnNonInputKeyPress;

            var immediateButton = new Button("Immediate")
            {
                X = Pos.AnchorEnd(QueueImmediateButtonWidth + 1),
                Y = row,
                Width = QueueImmediateButtonWidth,
                ColorScheme = Colors.Base
            };
            immediateButton.Clicked += () => MakeQueuedInputImmediate(queuedItem.Id);
            immediateButton.KeyPress += OnNonInputKeyPress;

            _queueHost.Add(label, cancelButton, immediateButton);
        }

        if (queuedInputs.Count > QueueVisibleRows)
        {
            _queueHost.Add(new Label($"... {queuedInputs.Count - QueueVisibleRows} more queued")
            {
                X = 0,
                Y = QueueVisibleRows,
                Width = Dim.Fill(),
                ColorScheme = TranscriptScheme,
                CanFocus = false
            });
        }
    }

    private static string BuildQueuedInputLabel(int index, string text)
    {
        var cleaned = text.Replace("\r\n", " ").Replace('\n', ' ').Trim();
        if (cleaned.Length > 44)
        {
            cleaned = cleaned[..44] + "...";
        }

        return $"{index + 1}. {cleaned}";
    }

    private int GetBottomReservedHeightUnsafe()
    {
        return InputFrameHeight + (_queuedInputs.Count > 0 ? QueueFrameHeight : 0);
    }

    private UiWidgetSnapshot CreateSnapshotUnsafe(RuntimeWidgetState state)
    {
        return new UiWidgetSnapshot
        {
            Id = state.Id,
            Type = state.Type,
            Text = GetWidgetTextUnsafe(state),
            Title = state.Type == "frame" ? state.Title : null,
            X = state.X,
            Y = state.Y,
            Width = state.Width,
            Height = state.Height,
            IsChecked = state.View is CheckBox checkBox ? checkBox.Checked : state.IsChecked,
            IsReadOnly = state.IsReadOnly,
            EventCount = state.EventCount,
            LastEvent = state.LastEvent,
            LastEventAt = state.LastEventAt
        };
    }

    private static string GetWidgetTextUnsafe(RuntimeWidgetState state)
    {
        return state.View switch
        {
            TextField textField => textField.Text?.ToString() ?? string.Empty,
            TextView textView => textView.Text?.ToString() ?? string.Empty,
            Label label => label.Text?.ToString() ?? string.Empty,
            Button button => button.Text?.ToString() ?? string.Empty,
            CheckBox checkBox => checkBox.Text?.ToString() ?? string.Empty,
            _ => state.Text ?? string.Empty
        };
    }

    private void OnRuntimeWidgetEvent(string widgetId, string eventName)
    {
        lock (_lock)
        {
            if (_runtimeWidgets.TryGetValue(widgetId, out var state))
            {
                RecordWidgetEventUnsafe(state, eventName);
            }
        }

        AddSystemMessage($"UI widget event: {widgetId} {eventName}.");
    }

    private static void RecordWidgetEventUnsafe(RuntimeWidgetState state, string eventName)
    {
        state.EventCount++;
        state.LastEvent = eventName;
        state.LastEventAt = DateTimeOffset.Now;
    }

    private static string NormalizeWidgetType(string widgetType)
    {
        var normalized = widgetType?.Trim().ToLowerInvariant();
        return normalized switch
        {
            "label" or "button" or "checkbox" or "textfield" or "textarea" or "frame" => normalized,
            _ => throw new InvalidOperationException("Widget type must be one of: label, button, checkbox, textfield, textarea, frame.")
        };
    }

    private static int GetDefaultWidth(string widgetType, string text)
    {
        return widgetType switch
        {
            "label" => Math.Max(1, text.Length),
            "button" => Math.Max(10, text.Length + 4),
            "checkbox" => Math.Max(12, text.Length + 4),
            "textfield" => 32,
            "textarea" => 40,
            "frame" => 40,
            _ => 20
        };
    }

    private static int GetDefaultHeight(string widgetType)
    {
        return widgetType switch
        {
            "textarea" => 6,
            "frame" => 8,
            _ => 1
        };
    }

    private AssistantCodeBlock? GetCurrentAssistantCodeUnsafe()
    {
        var streamingCode = ExtractLatestAssistantCodeBlockUnsafe(_streamingAssistantText);
        if (streamingCode.HasValue)
        {
            return streamingCode;
        }

        return string.IsNullOrWhiteSpace(_latestAssistantCodeText)
            ? null
            : new AssistantCodeBlock(_latestAssistantCodeLanguage ?? string.Empty, _latestAssistantCodeText);
    }

    private bool HasVisibleCodeUnsafe() => GetCurrentAssistantCodeUnsafe().HasValue;

    private bool ShouldShowCodeUnsafe() => !_isCodePreviewDismissed && HasVisibleCodeUnsafe();

    private static string PrepareAssistantTranscriptUnsafe(string message, out AssistantCodeBlock? latestCodeBlock)
    {
        latestCodeBlock = null;
        if (string.IsNullOrWhiteSpace(message) || !message.Contains("```", StringComparison.Ordinal))
        {
            return message;
        }

        var transcript = new StringBuilder();
        var cursor = 0;

        while (cursor < message.Length)
        {
            var fenceStart = message.IndexOf("```", cursor, StringComparison.Ordinal);
            if (fenceStart < 0)
            {
                transcript.Append(message.AsSpan(cursor));
                break;
            }

            transcript.Append(message.AsSpan(cursor, fenceStart - cursor));

            var fenceLineEnd = message.IndexOf('\n', fenceStart + 3);
            if (fenceLineEnd < 0)
            {
                transcript.Append(message.AsSpan(fenceStart));
                break;
            }

            var closingFence = message.IndexOf("```", fenceLineEnd + 1, StringComparison.Ordinal);
            if (closingFence < 0)
            {
                transcript.Append(message.AsSpan(fenceStart));
                break;
            }

            var language = message.Substring(fenceStart + 3, fenceLineEnd - fenceStart - 3).Trim();
            var code = message.Substring(fenceLineEnd + 1, closingFence - fenceLineEnd - 1).Trim('\r', '\n');
            latestCodeBlock = new AssistantCodeBlock(language, code);

            transcript.Append(string.IsNullOrWhiteSpace(language)
                ? "[code shown in panel]"
                : $"[code shown in panel: {language}]");

            cursor = closingFence + 3;
        }

        return transcript.ToString();
    }

    private static AssistantCodeBlock? ExtractLatestAssistantCodeBlockUnsafe(string message)
    {
        PrepareAssistantTranscriptUnsafe(message, out var latestCodeBlock);
        return latestCodeBlock;
    }

    private void UpdateUi(bool preserveScrollPosition = false)
    {
        RunOnUiThread(() =>
        {
            if (_transcriptView == null || _statusLabel == null || _codeFrame == null || _codeView == null)
            {
                return;
            }

            var previousTopRow = _transcriptView.TopRow;
            var shouldStickToBottom = _transcriptView.IsScrolledToEnd();

            IReadOnlyList<TranscriptRenderEntry> transcriptEntries;
            IReadOnlyList<QueuedInputItem> queuedInputs;
            string status;
            string compactionStatusText;
            bool isCompactionInProgress;
            bool inputRequestedEnabled;
            AssistantCodeBlock? codeBlock;

            lock (_lock)
            {
                transcriptEntries = BuildTranscriptEntriesUnsafe();
                queuedInputs = _queuedInputs.ToList();
                status = BuildStatusTextUnsafe();
                compactionStatusText = _compactionStatusText;
                isCompactionInProgress = _isCompactionInProgress;
                inputRequestedEnabled = _inputRequestedEnabled;
                codeBlock = GetCurrentAssistantCodeUnsafe();
            }

            _transcriptView.SetEntries(transcriptEntries);
            if (preserveScrollPosition || !shouldStickToBottom)
            {
                _transcriptView.SetTopRow(previousTopRow);
            }
            else
            {
                _transcriptView.MoveToEnd();
            }
            
            // Update scrollbar size and position
            if (_transcriptScrollBar != null)
            {
                _transcriptScrollBar.Size = Math.Max(_transcriptView.TotalLineCount, 1);
                _transcriptScrollBar.Position = _transcriptView.TopRow;
            }
            
            _statusLabel.Text = status;
            UpdateBusyIndicatorUnsafe();
            UpdateQueueUiUnsafe(queuedInputs);
            if (_automationButton != null)
            {
                _automationButton.Text = GetAutomationButtonText();
            }
            if (_compressionButton != null)
            {
                _compressionButton.Text = GetCompressionButtonText();
            }
            if (_permissionButton != null)
            {
                _permissionButton.Text = GetPermissionButtonText();
            }
            _codeFrame.Title = string.IsNullOrWhiteSpace(codeBlock?.Language)
                ? "Code"
                : $"Code ({codeBlock.Value.Language})";
            _codeView.Text = codeBlock?.Code ?? string.Empty;
            _codeView.MoveHome();
            UpdateSidePaneLayoutUnsafe(ShouldShowCodeUnsafe());
            UpdateCompactionDialogUnsafe(isCompactionInProgress, compactionStatusText, inputRequestedEnabled);
            _top?.SetNeedsDisplay();
        });
    }

    private IReadOnlyList<TranscriptRenderEntry> BuildTranscriptEntriesUnsafe()
    {
        var lines = new List<TranscriptRenderEntry>();

        for (var index = 0; index < _history.Count; index++)
        {
            var entry = _history[index];
            if (!ShouldRollUpRole(entry.Role))
            {
                lines.Add(CreateTranscriptRenderEntry(entry.Role, entry.Text));
                continue;
            }

            var groupedEntries = new List<ChatEntry> { entry };
            while (index + 1 < _history.Count && string.Equals(_history[index + 1].Role, entry.Role, StringComparison.Ordinal))
            {
                groupedEntries.Add(_history[index + 1]);
                index++;
            }

            if (groupedEntries.Count == 1)
            {
                lines.Add(CreateTranscriptRenderEntry(entry.Role, entry.Text));
                continue;
            }

            var groupId = groupedEntries[0].Id;
            var isExpanded = _expandedTranscriptGroups.Contains(groupId);
            lines.Add(CreateRollupEntry(entry.Role, groupedEntries, groupId, isExpanded));

            if (!isExpanded)
            {
                continue;
            }

            foreach (var groupedEntry in groupedEntries)
            {
                lines.Add(CreateTranscriptRenderEntry(entry.Role, $"  {groupedEntry.Text}"));
            }
        }

        if (!string.IsNullOrWhiteSpace(_streamingAssistantText))
        {
            var streamingTranscript = PrepareAssistantTranscriptUnsafe(_streamingAssistantText, out _);
            foreach (var line in streamingTranscript.Replace("\r\n", "\n").Split('\n'))
            {
                if (!string.IsNullOrWhiteSpace(line))
                {
                    lines.Add(CreateTranscriptRenderEntry("Assistant", line));
                }
            }
        }

        return lines;
    }

    private bool ToggleTranscriptGroup(string groupId)
    {
        lock (_lock)
        {
            if (!_expandedTranscriptGroups.Add(groupId))
            {
                _expandedTranscriptGroups.Remove(groupId);
            }
        }

        UpdateUi(preserveScrollPosition: true);
        return true;
    }

    private static bool ShouldRollUpRole(string role)
    {
        return string.Equals(role, "Tool", StringComparison.Ordinal) ||
               string.Equals(role, "System", StringComparison.Ordinal) ||
               string.Equals(role, "Thinking", StringComparison.Ordinal);
    }

    private string BuildStatusTextUnsafe()
    {
        var permission = _fullPermissionMode ? "Permissions: FULL" : "Permissions: ASK";
        var activity = string.IsNullOrWhiteSpace(_transientStatus) ? "Ready" : _transientStatus!;
        var contextUsage = BuildContextUsageTextUnsafe();
        return string.IsNullOrWhiteSpace(contextUsage)
            ? $"{permission} | {activity}"
            : $"{permission} | {activity} | {contextUsage}";
    }

    private string BuildContextUsageTextUnsafe()
    {
        if (_contextTriggerTokens <= 0)
        {
            return string.Empty;
        }

        var percentage = Math.Clamp((int)Math.Round((_contextEstimatedTokens / (double)_contextTriggerTokens) * 100), 0, 999);
        if (_contextLimitTokens > 0)
        {
            return $"Ctx {_contextEstimatedTokens:n0}/{_contextTriggerTokens:n0} ({percentage}%, limit {_contextLimitTokens:n0})";
        }

        return $"Ctx {_contextEstimatedTokens:n0}/{_contextTriggerTokens:n0} ({percentage}%)";
    }

    private void SetPermissionMode(bool isFullPermission, bool announce, string? message = null)
    {
        lock (_lock)
        {
            _fullPermissionMode = isFullPermission;
            if (announce && !string.IsNullOrWhiteSpace(message))
            {
                AddLinesUnsafe("System", message);
            }
        }

        UpdateUi();
    }

    private string GetPermissionButtonText()
    {
        return _fullPermissionMode ? "Perm: FULL" : "Perm: ASK";
    }

    private string GetAutomationButtonText()
    {
        return _automationEnabled ? "Auto: ON" : "Auto: OFF";
    }

    private string GetCompressionButtonText()
    {
        return _compressionMode == ConversationCompressionMode.Shorthand
            ? "Cmp: SH"
            : "Cmp: SUM";
    }

    public void SetAssistantBusy(bool isBusy, string? message = null)
    {
        lock (_lock)
        {
            _isAssistantBusy = isBusy;
            if (!isBusy)
            {
                _lastEscapePressAt = null;
            }
            if (!string.IsNullOrWhiteSpace(message))
            {
                _busyIndicatorText = message!;
            }
        }

        if (isBusy)
        {
            StartBusyPulse();
        }
        else
        {
            StopBusyPulse();
        }

        UpdateUi();
        if (isBusy)
        {
            FocusInput();
        }
    }

    private void ToggleAutomationMode()
    {
        var handler = _automationToggleHandler;
        if (handler == null)
        {
            AddErrorMessage("Automation toggle is not configured.");
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await handler();
            }
            catch (Exception ex)
            {
                AddErrorMessage($"Failed to toggle automation: {ex.Message}");
            }
        });
    }

    private void ToggleCompressionMode()
    {
        var handler = _compressionModeToggleHandler;
        if (handler == null)
        {
            AddErrorMessage("Compression toggle is not configured.");
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await handler();
            }
            catch (Exception ex)
            {
                AddErrorMessage($"Failed to toggle compression mode: {ex.Message}");
            }
        });
    }

    private static TranscriptRenderEntry CreateTranscriptRenderEntry(string role, string text)
    {
        var style = GetTranscriptRoleStyle(role);
        return new TranscriptRenderEntry(role, style.Prefix, text, style.PrefixAttribute, style.TextAttribute, null);
    }

    private static TranscriptRenderEntry CreateRollupEntry(string role, IReadOnlyList<ChatEntry> entries, string groupId, bool isExpanded)
    {
        var style = GetTranscriptRoleStyle(role);
        var firstDetail = entries[0].Text;
        if (firstDetail.Length > 80)
        {
            firstDetail = firstDetail[..80] + "...";
        }

        string summary;
        if (string.Equals(role, "Tool", StringComparison.Ordinal))
        {
            var toolCallCount = entries.Count(entry => entry.Text.StartsWith("Tool call:", StringComparison.OrdinalIgnoreCase));
            var toolResultCount = entries.Count(entry => entry.Text.StartsWith("Result:", StringComparison.OrdinalIgnoreCase));
            summary = $"{(isExpanded ? "[-]" : "[+]")} {entries.Count} tool updates";
            if (toolCallCount > 0 || toolResultCount > 0)
            {
                summary += $" ({toolCallCount} calls, {toolResultCount} results)";
            }
        }
        else
        {
            var label = role switch
            {
                "System" => "system messages",
                "Thinking" => "thinking messages",
                _ => $"{role.ToLowerInvariant()} messages"
            };
            summary = $"{(isExpanded ? "[-]" : "[+]")} {entries.Count} {label}";
        }

        summary += $": {firstDetail}";
        summary += isExpanded ? " Click to collapse." : " Click to expand.";

        return new TranscriptRenderEntry(role, style.Prefix, summary, style.PrefixAttribute, style.TextAttribute, groupId);
    }

    private static TranscriptRoleStyle GetTranscriptRoleStyle(string role)
    {
        return role switch
        {
            "You" => new TranscriptRoleStyle("> ", TAttribute.Make(Color.BrightYellow, Color.Black), TAttribute.Make(Color.White, Color.Black)),
            "Assistant" => new TranscriptRoleStyle("AI ", TAttribute.Make(Color.BrightGreen, Color.Black), TAttribute.Make(Color.BrightCyan, Color.Black)),
            "Thinking" => new TranscriptRoleStyle("[thinking] ", TAttribute.Make(Color.Gray, Color.Black), TAttribute.Make(Color.Gray, Color.Black)),
            "Tool" => new TranscriptRoleStyle("[tool] ", TAttribute.Make(Color.BrightBlue, Color.Black), TAttribute.Make(Color.White, Color.Black)),
            "System" => new TranscriptRoleStyle("[system] ", TAttribute.Make(Color.BrightYellow, Color.Black), TAttribute.Make(Color.Gray, Color.Black)),
            "Error" => new TranscriptRoleStyle("[error] ", TAttribute.Make(Color.BrightRed, Color.Black), TAttribute.Make(Color.White, Color.Black)),
            _ => new TranscriptRoleStyle(string.Empty, TAttribute.Make(Color.White, Color.Black), TAttribute.Make(Color.White, Color.Black))
        };
    }

    private void EnableInput(bool enabled)
    {
        lock (_lock)
        {
            _inputRequestedEnabled = enabled;
        }

        RunOnUiThread(() =>
        {
            var isCompactionInProgress = IsCompactionInProgressUnsafe();
            ApplyInputEnabledStateUnsafe(enabled, isCompactionInProgress);

            if (isCompactionInProgress)
            {
                _compactionDialog?.SetFocus();
            }
            else if (enabled)
            {
                _inputField?.SetFocus();
            }

            _top?.SetNeedsDisplay();
        });
    }

    private void PageTranscript(int direction)
    {
        RunOnUiThread(() =>
        {
            if (_transcriptView == null)
            {
                return;
            }

            _transcriptView.ScrollPage(direction);
            _top?.SetNeedsDisplay();
        });
    }

    private bool TryHandleTranscriptNavigation(View.KeyEventEventArgs args)
    {
        switch (args.KeyEvent.Key)
        {
            case Key.PageUp:
                PageTranscript(-1);
                args.Handled = true;
                return true;

            case Key.PageDown:
                PageTranscript(1);
                args.Handled = true;
                return true;
        }

        return false;
    }

    private bool TryHandleBoundaryHistoryNavigation(View.KeyEventEventArgs args)
    {
        if (_inputField == null)
        {
            return false;
        }

        if (MatchesSpecialKey(args.KeyEvent, Key.CursorUp))
        {
            if (_inputField.CursorPosition.Y > 0)
            {
                return false;
            }

            NavigateInputHistory(-1);
            args.Handled = true;
            return true;
        }

        if (MatchesSpecialKey(args.KeyEvent, Key.CursorDown))
        {
            if (_inputField.CursorPosition.Y < _inputField.WrappedLineCount - 1)
            {
                return false;
            }

            NavigateInputHistory(1);
            args.Handled = true;
            return true;
        }

        return false;
    }

    private bool TryHandleCompactionDialogKeyPress(View.KeyEventEventArgs args)
    {
        if (!IsCompactionInProgress())
        {
            return false;
        }

        _compactionDialog?.SetFocus();
        _top?.SetNeedsDisplay();
        args.Handled = true;
        return true;
    }

    private static bool TryHandleTranscriptClipboardShortcut(View.KeyEventEventArgs args, TranscriptView transcriptView)
    {
        if (!args.KeyEvent.IsCtrl)
        {
            if (args.KeyEvent.Key == Key.Esc && transcriptView.HasSelection)
            {
                transcriptView.ClearSelection();
                args.Handled = true;
                return true;
            }

            return false;
        }

        switch (args.KeyEvent.Key)
        {
            case Key.C:
            case Key.c:
                if (!transcriptView.HasSelection)
                {
                    return false;
                }

                transcriptView.CopySelection();
                args.Handled = true;
                return true;

            case Key.A:
            case Key.a:
                transcriptView.SelectAll();
                args.Handled = true;
                return true;

            default:
                return false;
        }
    }

    private void CancelQueuedInput(string queuedInputId)
    {
        lock (_lock)
        {
            _queuedInputs.RemoveAll(item => string.Equals(item.Id, queuedInputId, StringComparison.Ordinal));
        }

        UpdateUi();
        FocusInput();
    }

    private void MakeQueuedInputImmediate(string queuedInputId)
    {
        CancellationTokenSource? cancellation = null;
        var shouldCancelCurrentResponse = false;

        lock (_lock)
        {
            var index = _queuedInputs.FindIndex(item => string.Equals(item.Id, queuedInputId, StringComparison.Ordinal));
            if (index < 0)
            {
                return;
            }

            var item = _queuedInputs[index];
            _queuedInputs.RemoveAt(index);
            _queuedInputs.Insert(0, item);

            shouldCancelCurrentResponse = _isAssistantBusy && _modelCancellation != null;
            if (shouldCancelCurrentResponse)
            {
                cancellation = _modelCancellation;
                _lastEscapePressAt = null;
            }
        }

        if (shouldCancelCurrentResponse)
        {
            cancellation?.Cancel();
            AddSystemMessage("Queued message moved to the front. Stopping the current LLM response.");
        }

        UpdateUi();
        FocusInput();
    }

    private bool TryHandleEscapeCancellation(View.KeyEventEventArgs args)
    {
        if (args.KeyEvent.Key != Key.Esc)
        {
            lock (_lock)
            {
                _lastEscapePressAt = null;
            }

            return false;
        }

        CancellationTokenSource? cancellation = null;
        var shouldAnnounceArm = false;

        lock (_lock)
        {
            if (!_isAssistantBusy || _modelCancellation == null)
            {
                _lastEscapePressAt = null;
                return false;
            }

            var now = DateTimeOffset.UtcNow;
            if (_lastEscapePressAt.HasValue && now - _lastEscapePressAt.Value <= EscapeCancellationWindow)
            {
                cancellation = _modelCancellation;
                _lastEscapePressAt = null;
            }
            else
            {
                _lastEscapePressAt = now;
                shouldAnnounceArm = true;
            }
        }

        if (cancellation != null)
        {
            cancellation.Cancel();
            AddSystemMessage("Stopping the current LLM response.");
        }
        else if (shouldAnnounceArm)
        {
            AddSystemMessage("Press Esc again to stop the current LLM response.");
        }

        args.Handled = true;
        return true;
    }

    private bool TryClearInputOnEscape(View.KeyEventEventArgs args)
    {
        if (args.KeyEvent.Key != Key.Esc)
        {
            return false;
        }

        var cleared = false;
        lock (_lock)
        {
            if (_inputField == null)
            {
                return false;
            }

            var currentText = _inputField.Text?.ToString() ?? string.Empty;
            if (string.IsNullOrEmpty(currentText) && _inputHistoryIndex < 0)
            {
                return false;
            }

            _inputField.Text = string.Empty;
            SetInputCursorPosition(0);
            UpdateInputFieldHeight();
            ResetInputHistoryNavigationUnsafe();
            _lastEscapePressAt = null;
            cleared = true;
        }

        if (cleared)
        {
            FocusInput();
            args.Handled = true;
        }

        return cleared;
    }

    private void NavigateInputHistory(int direction)
    {
        RunOnUiThread(() =>
        {
            if (_inputField == null)
            {
                return;
            }

            lock (_lock)
            {
                if (_inputHistory.Count == 0)
                {
                    return;
                }

                if (_inputHistoryIndex < 0)
                {
                    if (direction < 0)
                    {
                        _inputHistoryDraft = _inputField.Text?.ToString() ?? string.Empty;
                        _inputHistoryIndex = _inputHistory.Count - 1;
                    }
                    else
                    {
                        return;
                    }
                }
                else
                {
                    _inputHistoryIndex = Math.Clamp(_inputHistoryIndex + direction, -1, _inputHistory.Count - 1);
                }

                var nextText = _inputHistoryIndex >= 0
                    ? _inputHistory[_inputHistoryIndex]
                    : _inputHistoryDraft;

                _inputField.Text = nextText;
                SetInputCursorPosition(nextText.Length);
                UpdateInputFieldHeight();
            }

            _inputField.SetFocus();
            _top?.SetNeedsDisplay();
        });
    }

    private void RecordInputHistory(string text)
    {
        var normalized = text.Trim();
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return;
        }

        lock (_lock)
        {
            if (_inputHistory.Count == 0 || !string.Equals(_inputHistory[^1], normalized, StringComparison.Ordinal))
            {
                _inputHistory.Add(normalized);
                if (_inputHistory.Count > MaxPersistedInputHistoryEntries)
                {
                    _inputHistory.RemoveRange(0, _inputHistory.Count - MaxPersistedInputHistoryEntries);
                }

                SavePersistedInputHistoryUnsafe();
            }

            ResetInputHistoryNavigationUnsafe();
        }
    }

    private bool TryHandleInputClipboardShortcut(View.KeyEventEventArgs args)
    {
        if (_inputField == null)
        {
            return false;
        }

        if (MatchesSpecialKey(args.KeyEvent, Key.InsertChar, requireShift: true))
        {
            PasteIntoInput();
            args.Handled = true;
            return true;
        }

        if (MatchesSpecialKey(args.KeyEvent, Key.InsertChar, requireCtrl: true))
        {
            CopyInputSelectionOrAll();
            args.Handled = true;
            return true;
        }

        if (!args.KeyEvent.IsCtrl)
        {
            return false;
        }

        switch (args.KeyEvent.Key)
        {
            case Key.X:
            case Key.x:
                CutInputSelection();
                args.Handled = true;
                return true;

            case Key.A:
            case Key.a:
                SelectEntireInput();
                args.Handled = true;
                return true;

            case Key.V:
            case Key.v:
                PasteIntoInput();
                args.Handled = true;
                return true;

            case Key.C:
            case Key.c:
                CopyInputSelectionOrAll();
                args.Handled = true;
                return true;

            default:
                return false;
        }
    }

    private void PasteIntoInput()
    {
        if (_inputField == null || !Clipboard.TryGetClipboardData(out var clipboardText))
        {
            return;
        }

        var textToInsert = NormalizeClipboardInput(clipboardText);
        if (textToInsert.Length == 0)
        {
            return;
        }

        ReplaceSelectedInputText(textToInsert);
        _inputField.SetFocus();
        _top?.SetNeedsDisplay();
    }

    private void CopyInputSelectionOrAll()
    {
        if (_inputField == null)
        {
            return;
        }

        var textToCopy = _inputField.SelectedLength > 0
            ? _inputField.GetSelectedText()
            : _inputField.Text?.ToString() ?? string.Empty;

        if (string.IsNullOrEmpty(textToCopy))
        {
            return;
        }

        Clipboard.TrySetClipboardData(textToCopy);
    }

    private void ClearInputSelection()
    {
        if (_inputField == null)
        {
            return;
        }

        _inputField.ClearAllSelection();
        _inputField.SetFocus();
        _top?.SetNeedsDisplay();
    }

    private void CutInputSelection()
    {
        if (_inputField == null)
        {
            return;
        }

        var currentText = _inputField.Text?.ToString() ?? string.Empty;
        var (selectionStart, selectionLength) = GetInputSelection(currentText);
        if (selectionLength <= 0)
        {
            return;
        }

        var textToCut = currentText.Substring(selectionStart, selectionLength);
        if (!Clipboard.TrySetClipboardData(textToCut))
        {
            return;
        }

        ReplaceSelectedInputText(string.Empty);
        _inputField.SetFocus();
        _top?.SetNeedsDisplay();
    }

    private void SelectEntireInput()
    {
        if (_inputField == null)
        {
            return;
        }

        _inputField.SelectAll();
        _inputField.SetFocus();
        _top?.SetNeedsDisplay();
    }

    private void ShowInputContextMenu(int x, int y)
    {
        if (_inputField == null)
        {
            return;
        }

        var position = GetScreenPoint(_inputField, x, y);
        var menu = new ContextMenu(position.X, position.Y, new MenuBarItem(new[]
        {
            new MenuItem("Cu_t", string.Empty, CutInputSelection, () => _inputField.SelectedLength > 0),
            new MenuItem("_Copy", string.Empty, CopyInputSelectionOrAll, () => !string.IsNullOrEmpty(_inputField.Text?.ToString())),
            new MenuItem("_Paste", string.Empty, PasteIntoInput),
            new MenuItem("Select _All", string.Empty, SelectEntireInput),
            new MenuItem("C_lear Selection", string.Empty, ClearInputSelection, () => _inputField.SelectedLength > 0)
        }))
        {
            MouseFlags =
                MouseFlags.Button2Pressed |
                MouseFlags.Button2Released |
                MouseFlags.Button2Clicked |
                MouseFlags.Button3Pressed |
                MouseFlags.Button3Released |
                MouseFlags.Button3Clicked
        };

        menu.Show();
    }

    private static Point GetScreenPoint(View view, int x, int y)
    {
        var screenX = x;
        var screenY = y;

        View? current = view;
        while (current != null)
        {
            screenX += current.Frame.X;
            screenY += current.Frame.Y;
            current = current.SuperView;
        }

        return new Point(screenX, screenY);
    }

    private void ReplaceSelectedInputText(string replacementText)
    {
        if (_inputField == null)
        {
            return;
        }

        _inputField.ReplaceSelection(replacementText);
    }

    private (int Start, int Length) GetInputSelection(string currentText)
    {
        if (_inputField == null)
        {
            return (0, 0);
        }

        return (_inputField.SelectedStart, _inputField.SelectedLength);
    }

    private static string NormalizeClipboardInput(string clipboardText)
    {
        return NormalizeInputText(clipboardText);
    }

    private static string NormalizeInputText(string text)
    {
        return text
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');
    }

    private int GetInputCursorIndex(string currentText)
    {
        if (_inputField == null)
        {
            return 0;
        }

        return _inputField.GetCursorIndex();
    }

    private void SetInputCursorPosition(int absoluteIndex)
    {
        if (_inputField == null)
        {
            return;
        }

        _inputField.SetCursorIndex(absoluteIndex);
    }

    private void UpdateInputFieldHeight()
    {
        if (_inputField == null)
        {
            return;
        }

        var visibleLineCount = Math.Clamp(_inputField.WrappedLineCount, InputMinVisibleLines, InputMaxVisibleLines);

        if (_inputVisibleLineCount != visibleLineCount)
        {
            _inputField.Height = visibleLineCount;
            _inputVisibleLineCount = visibleLineCount;
            _inputFrame?.SetNeedsDisplay();
            _top?.SetNeedsDisplay();
        }
    }

    private void NormalizeInputWrapping()
    {
    }

    private void ResetInputHistoryNavigationUnsafe()
    {
        _inputHistoryIndex = -1;
        _inputHistoryDraft = string.Empty;
    }

    private void LoadPersistedInputHistory()
    {
        try
        {
            var db = ConfigDatabase.Instance;
            
            var rows = db.Query(
                "SELECT Input FROM InputHistory ORDER BY CreatedAt DESC LIMIT @Limit",
                new Microsoft.Data.Sqlite.SqliteParameter("@Limit", MaxPersistedInputHistoryEntries));
            
            lock (_lock)
            {
                _inputHistory.Clear();
                _inputHistory.AddRange(rows
                    .Select(r => r["Input"] as string)
                    .OfType<string>()
                    .Where(input => !string.IsNullOrWhiteSpace(input))
                    .Reverse());
                ResetInputHistoryNavigationUnsafe();
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError("Exception in LoadPersistedInputHistory(): " + ex.Message + ex.InnerException + ex.StackTrace);
        }
    }

    private void SavePersistedInputHistoryUnsafe()
    {
        try
        {
            var db = ConfigDatabase.Instance;
            
            // Clear existing history
            db.Execute("DELETE FROM InputHistory");
            
            // Insert current history
            foreach (var input in _inputHistory.Where(h => !string.IsNullOrWhiteSpace(h)))
            {
                db.Execute(@"
                    INSERT INTO InputHistory (Id, Input, CreatedAt)
                    VALUES (@Id, @Input, @CreatedAt)",
                    new Microsoft.Data.Sqlite.SqliteParameter("@Id", Guid.NewGuid().ToString()),
                    new Microsoft.Data.Sqlite.SqliteParameter("@Input", input),
                    new Microsoft.Data.Sqlite.SqliteParameter("@CreatedAt", DateTime.UtcNow.ToString("O")));
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError("Exception in SavePersistedInputHistoryUnsafe(): " + ex.Message + ex.InnerException + ex.StackTrace);
        }
    }

    private void TryRedirectTypingToInput(View.KeyEventEventArgs args)
    {
        if (args.Handled || _inputField == null || !_inputField.Enabled)
        {
            return;
        }

        if (!ShouldRedirectToInput(args.KeyEvent))
        {
            return;
        }

        if (_inputField.HasFocus)
        {
            return;
        }

        _inputField.SetFocus();
        TryHandleDirectInputTyping(args);
    }

    private bool TryHandleDirectInputTyping(View.KeyEventEventArgs args)
    {
        if (args.Handled || _inputField == null || !_inputField.Enabled)
        {
            return false;
        }

        if (!ShouldRedirectToInput(args.KeyEvent))
        {
            return false;
        }

        var keyChar = (char)args.KeyEvent.KeyValue;
        ReplaceSelectedInputText(keyChar.ToString());
        _inputField.SetFocus();
        _top?.SetNeedsDisplay();
        args.Handled = true;
        return true;
    }

    private static bool ShouldRedirectToInput(KeyEvent keyEvent)
    {
        if (keyEvent.IsAlt || keyEvent.IsCtrl)
        {
            return false;
        }

        var keyChar = (char)keyEvent.KeyValue;
        return !char.IsControl(keyChar);
    }

    private static bool ShouldResetInputHistoryNavigation(KeyEvent keyEvent)
    {
        if (keyEvent.IsAlt || keyEvent.IsCtrl)
        {
            return false;
        }

        return keyEvent.Key != Key.Enter &&
               keyEvent.Key != Key.Esc;
    }

    private static bool MatchesSpecialKey(
        KeyEvent keyEvent,
        Key expectedKey,
        bool requireCtrl = false,
        bool requireShift = false,
        bool requireAlt = false)
    {
        var keyValue = (uint)keyEvent.Key;
        var normalizedKey = (Key)(keyValue & ~((uint)Key.CtrlMask | (uint)Key.ShiftMask | (uint)Key.AltMask));
        if (normalizedKey != expectedKey)
        {
            return false;
        }

        var hasCtrl = keyEvent.IsCtrl || (keyValue & (uint)Key.CtrlMask) != 0;
        var hasShift = keyEvent.IsShift || (keyValue & (uint)Key.ShiftMask) != 0;
        var hasAlt = keyEvent.IsAlt || (keyValue & (uint)Key.AltMask) != 0;

        return hasCtrl == requireCtrl &&
               hasShift == requireShift &&
               hasAlt == requireAlt;
    }

    private bool IsAssistantBusy()
    {
        lock (_lock)
        {
            return _isAssistantBusy;
        }
    }

    private void FocusInput()
    {
        RunOnUiThread(() =>
        {
            var isCompactionInProgress = IsCompactionInProgressUnsafe();
            if (isCompactionInProgress)
            {
                _compactionDialog?.SetFocus();
            }
            else if (_inputRequestedEnabled)
            {
                _inputField?.SetFocus();
            }

            _top?.SetNeedsDisplay();
        });
    }

    private void UpdateCompactionDialogUnsafe(bool isCompactionInProgress, string compactionStatusText, bool inputRequestedEnabled)
    {
        if (_compactionOverlay == null || _compactionDialog == null || _compactionDialogLabel == null)
        {
            return;
        }

        var wasVisible = _compactionOverlay.Visible;
        _compactionDialogLabel.Text = compactionStatusText;
        _compactionOverlay.Visible = isCompactionInProgress;
        _compactionOverlay.Enabled = isCompactionInProgress;
        _compactionDialog.Visible = isCompactionInProgress;
        ApplyInputEnabledStateUnsafe(inputRequestedEnabled, isCompactionInProgress);

        if (isCompactionInProgress)
        {
            _top?.BringSubviewToFront(_compactionOverlay);
            _top?.BringSubviewToFront(_compactionDialog);

            if (!_compactionDialog.HasFocus)
            {
                _compactionDialog.SetFocus();
            }
        }
        else if (wasVisible && inputRequestedEnabled)
        {
            _inputField?.SetFocus();
        }
    }

    private void ApplyInputEnabledStateUnsafe(bool inputRequestedEnabled, bool isCompactionInProgress)
    {
        if (_inputField == null)
        {
            return;
        }

        var isEnabled = inputRequestedEnabled && !isCompactionInProgress;
        _inputField.Enabled = isEnabled;
        _inputField.DesiredCursorVisibility = isEnabled
            ? CursorVisibility.Default
            : CursorVisibility.Invisible;
    }

    private bool IsCompactionInProgress()
    {
        lock (_lock)
        {
            return _isCompactionInProgress;
        }
    }

    private bool IsCompactionInProgressUnsafe()
    {
        lock (_lock)
        {
            return _isCompactionInProgress;
        }
    }

    private async Task<T> InvokeOnUiThreadAsync<T>(Func<T> action, CancellationToken cancellationToken = default)
    {
        if (_disposed || !_initialized)
        {
            throw new InvalidOperationException("The terminal UI is not running.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellationRegistration = cancellationToken.Register(() => completion.TrySetCanceled(cancellationToken));

        RunOnUiThread(() =>
        {
            if (completion.Task.IsCompleted)
            {
                return;
            }

            try
            {
                completion.TrySetResult(action());
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
            }
        });

        return await completion.Task;
    }

    private void StartBusyPulse()
    {
        RunOnUiThread(() =>
        {
            if (_busyIndicator == null || TuiApplication.MainLoop == null || _busyPulseToken != null)
            {
                return;
            }

            _busyPulseToken = TuiApplication.MainLoop.AddTimeout(TimeSpan.FromMilliseconds(120), _ =>
            {
                if (_disposed || !_isAssistantBusy || _busyIndicator == null)
                {
                    _busyPulseToken = null;
                    return false;
                }

                _busyIndicator.Pulse();
                _busyIndicator.SetNeedsDisplay();
                _top?.SetNeedsDisplay();
                return true;
            });
        });
    }

    private void StopBusyPulse()
    {
        RunOnUiThread(() =>
        {
            if (_busyPulseToken == null || TuiApplication.MainLoop == null)
            {
                return;
            }

            TuiApplication.MainLoop.RemoveTimeout(_busyPulseToken);
            _busyPulseToken = null;
        });
    }

    private void UpdateBusyIndicatorUnsafe()
    {
        if (_busyLabel == null || _busyIndicator == null)
        {
            return;
        }

        _busyLabel.Text = _busyIndicatorText;
        _busyLabel.Visible = _isAssistantBusy;
        _busyIndicator.Visible = _isAssistantBusy;
    }

    private void RunOnUiThread(Action action)
    {
        if (_disposed || !_initialized)
        {
            return;
        }

        TuiApplication.MainLoop?.Invoke(action);
    }
}

