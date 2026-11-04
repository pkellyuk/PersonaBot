using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Automaton.Cli.Services;
using Automaton.Cli.Shell;
using Automaton.Cli.Widgets;
using Automaton.Core.Interfaces;
using Automaton.Core.Services;
using Terminal.Gui;
using TAttribute = Terminal.Gui.Attribute;
using TuiApplication = Terminal.Gui.Application;

namespace Automaton.Cli.Pages;

internal sealed partial class ChatPage : IDisposable, IShellPage
{
    private const int RightPanePercent = 35;
    private const int TranscriptPercent = 100 - RightPanePercent;
    private const int InputFrameChromeHeight = 4; // borders, model row, action row
    private const int InputMinVisibleLines = 4;
    private const int InputMaxVisibleLines = 8;
    private const int MinimumTranscriptHeight = 6;
    private const int ComposerActionsWidth = 22;
    private const int QueueFrameHeight = 6;
    private const int QueueVisibleRows = 3;
    private const int QueueCancelButtonWidth = 10;
    private const int QueueImmediateButtonWidth = 13;
    private const int QueueActionButtonSpacing = 1;
    private const int MaxPersistedInputHistoryEntries = 200;
    private const int CompactionDialogWidth = 48;
    private const int CompactionDialogHeight = 6;
    private const int CodePaneSplitPercent = 50;
    private const string DefaultCompactionStatusText = "Compaction in process.";
    private static readonly TimeSpan EscapeCancellationWindow = TimeSpan.FromSeconds(1.5);
    private static readonly TimeSpan StreamUpdateInterval = TimeSpan.FromMilliseconds(33); // ~30fps
    // Re-themed in place by Shell.CliTheme.Apply (light/dark/default palettes).
    internal static ColorScheme TextAreaScheme = CreateColorScheme(Color.White, Color.Black, Color.White, Color.Black);
    internal static ColorScheme TranscriptScheme = CreateColorScheme(Color.White, Color.Black, Color.White, Color.Black, Color.White, Color.Black);

    private readonly object _lock = new();
    private readonly Channel<CliComposerInput?> _inputChannel = Channel.CreateUnbounded<CliComposerInput?>();
    private readonly List<string> _attachmentPaths = [];
    private Guid _inputScope = Guid.NewGuid();
    private string _attachmentFolder = Environment.CurrentDirectory;
    private readonly List<ChatEntry> _history = [];
    private string? _remoteContextUsage;
    private readonly List<string> _inputHistory = [];
    private readonly List<QueuedInputItem> _queuedInputs = [];
    private readonly HashSet<string> _expandedTranscriptGroups = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, RuntimeWidgetState> _runtimeWidgets = new(StringComparer.OrdinalIgnoreCase);

    private bool _disposed;
    private bool _initialized;
    private bool _automationEnabled;
    private bool _fullPermissionMode;
    private bool _isAssistantBusy;
    private bool _isCompactionInProgress;
    private bool _inputRequestedEnabled = true;
    private bool _peerSelectionRequired;

    internal void SetPeerSelectionRequired(bool required)
    {
        lock (_lock) _peerSelectionRequired = required;
        UpdateUi();
    }
    private bool _isConversationSwitching;
    private long _composerTextVersion;
    private string _streamingAssistantText = string.Empty;
    private string? _transientStatus;
    private string _lastStatusText = string.Empty;
    private string _busyIndicatorText = "LLM busy";
    private string _compactionStatusText = DefaultCompactionStatusText;
    private int _contextEstimatedTokens;
    private int _contextTriggerTokens;
    private int _contextLimitTokens;
    private ConversationCompressionMode _compressionMode = ConversationCompressionMode.Summary;
    private string? _latestAssistantCodeLanguage;
    private string? _latestAssistantCodeText;
    private CancellationTokenSource? _modelCancellation;
    private TaskCompletionSource<bool>? _permissionResult;
    private readonly CliInteractionQueue _interactions = new();
    private Dialog? _interactionDialog;
    private Action? _cancelInteraction;
    private object? _busyPulseToken;
    private object? _streamUpdateTimerToken;
    private DateTimeOffset? _lastEscapePressAt;
    private int _inputHistoryIndex = -1;
    private int _inputVisibleLineCount = InputMinVisibleLines;
    private int _inputFrameHeight = InputMinVisibleLines + InputFrameChromeHeight;
    private bool _composerLayoutQueued;
    private string _inputHistoryDraft = string.Empty;

    private Toplevel? _top;
    private FrameView? _transcriptFrame;
    private TranscriptView? _transcriptView;
    private ScrollBarView? _transcriptScrollBar;
    private ComposerView? _inputField;
    private FrameView? _inputFrame;
    private Button? _sendButton;
    private Button? _cancelButton;
    private ComboBox? _modelSelector;
    private QueueStrip? _queueStrip;
    private Label? _busyLabel;
    private ProgressBar? _busyIndicator;
    private View? _compactionOverlay;
    private Dialog? _compactionDialog;
    private Label? _compactionDialogLabel;
    private CodePreviewPane? _codePane;
    private View? _widgetHost;
    private Func<Task>? _automationToggleHandler;
    private Func<Task>? _compressionModeToggleHandler;
    private Func<Task>? _settingsHandler;
    private View? _contentArea;
    private View? _root;
    private sealed record ModelChoice(string ProviderId, string Label);
    private readonly List<ModelChoice> _modelChoices = [];
    private string _emptyModelLabel = "No models configured";
    private Func<string, Task>? _modelPickerHandler;
    private bool _suppressModelSelectorChange;
    private int _activeSelectorIndex = -1;
    private CancellationTokenSource? _compactionTurnCancellation;
    internal Func<bool>? CanUseBackgroundControls { get; set; }
    private bool BackgroundControlsAllowed => !HasModalUi && (CanUseBackgroundControls?.Invoke() ?? true);
    private Func<Task>? _reasoningEffortCycleHandler;
    private string _headerThreadName = string.Empty;
    private string _headerProjectName = string.Empty;
    private string _headerModel = string.Empty;
    private string _headerEffort = string.Empty;
    private Dialog? _modelPickerDialog;
    private ListView? _modelPickerList;

    private readonly record struct ChatEntry(string Id, string Timestamp, string Role, string Text, string BlockId);
    private readonly record struct QueuedInputItem(string Id, CliComposerInput Input, DateTimeOffset CreatedAt)
    {
        internal string Text => Input.Text + (Input.AttachmentPaths.Count == 0 ? string.Empty : $" [{Input.AttachmentPaths.Count} file(s)]");
    }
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

    public string Id => "chat";

    public string Title => "Chat";

    public View Root => _root ?? throw new InvalidOperationException("The chat page has not been initialized.");

    /// <summary>Raised when the computed status text changes; the shell mirrors it into the status bar.</summary>
    public event Action<string>? StatusChanged;

    public bool FullPermissionMode
    {
        get { lock (_lock) { return _fullPermissionMode; } }
    }

    public bool AutomationEnabled
    {
        get { lock (_lock) { return _automationEnabled; } }
    }

    /// <summary>Raised when the user activates the Projects action (button or /projects); the shell focuses the tree.</summary>
    public event Action? FocusTreeRequested;

    public void OnNavigatedTo()
    {
    }

    public void OnNavigatedFrom()
    {
        InvalidateReplySuggestion();
    }

    public bool HandleDialogKeys(View.KeyEventEventArgs args)
    {
        if (IsCompactionInProgress()) return TryHandleCompactionDialogKeyPress(args);
        if (_attachmentDialog is { } attachments)
        {
            args.Handled = true;
            if (args.KeyEvent.Key == Key.Esc) CloseAttachmentManager();
            else attachments.ProcessKey(args.KeyEvent);
            return true;
        }
        if (_modelPickerDialog?.Visible == true)
        {
            args.Handled = true;
            if (args.KeyEvent.Key == Key.Esc) { _modelPickerDialog.Visible = false; FocusInput(); _top?.SetNeedsDisplay(); }
            else _modelPickerDialog.ProcessKey(args.KeyEvent);
            return true;
        }
        return false;
    }

    public void HandleGlobalKeyFallback(View.KeyEventEventArgs args)
    {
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

    public void HandleShellCommand(ShellCommand command)
    {
        switch (command)
        {
            case ShellCommand.ShowModelPicker:
                ToggleModelPicker();
                break;
            case ShellCommand.CycleReasoningEffort:
                CycleReasoningEffort();
                break;
            case ShellCommand.TogglePermissionMode:
                TogglePermissionMode();
                break;
            case ShellCommand.ToggleAutomationMode:
                ToggleAutomationMode();
                break;
            case ShellCommand.DismissCodePreview:
                DismissCodePreview();
                break;
            case ShellCommand.ToggleCodePreview:
                ToggleCodePreview();
                break;
        }
    }

    public void SignalInputLoopEnd()
    {
        InvalidateReplySuggestion();
        _interactions.Complete();
        _inputChannel.Writer.TryWrite(null);
        lock (_lock)
        {
            _permissionResult?.TrySetCanceled();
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

    /// <summary>The cancellation source for the whole turn, retained through tools and compaction.</summary>
    public void SetModelCancellation(CancellationTokenSource? modelCancellation)
    {
        lock (_lock)
        {
            _modelCancellation = modelCancellation;
        }

        UpdateUi();
    }

    /// <summary>True while a local or remote assistant turn owns the composer.</summary>
    public bool AssistantBusy
    {
        get
        {
            lock (_lock)
            {
                return _isAssistantBusy;
            }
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
            _streamingAssistantText += delta;
            AutomatonDebug.Log($"[STREAM] AppendAssistantStream: delta={delta.Length} chars, total={_streamingAssistantText.Length} chars");
        }
        // NO UpdateUi() call here - batching via timer.
        // Re-arm the stream timer if it has stopped (e.g. it fired before the
        // first delta arrived) so long streams keep rendering (~30fps).
        StartStreamUpdateTimer();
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

                // Each batch gets one redraw. A paused stream may retain text for
                // minutes; keeping this timeout alive would repaint it at 30 fps.
                // Clear the token before rendering so later deltas can re-arm it.
                // All timer registration/callbacks are serialized on the UI thread.
                _streamUpdateTimerToken = null;
                bool hasStreamingText;
                lock (_lock)
                {
                    hasStreamingText = !string.IsNullOrEmpty(_streamingAssistantText);
                }

                if (hasStreamingText)
                {
                    UpdateUi();
                }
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
        => (await ReadInputAsync(cancellationToken))?.Text;

    internal async Task<CliComposerInput?> ReadInputAsync(CancellationToken cancellationToken = default)
    {
        EnableInput(true);
        return await _inputChannel.Reader.ReadAsync(cancellationToken);
    }

    public bool TryDequeueQueuedInput(out string? text)
    {
        var found = TryDequeueInput(out var input);
        text = input?.Text;
        return found;
    }

    internal bool TryDequeueInput(out CliComposerInput? input)
    {
        input = null;
        var removed = false;

        lock (_lock)
        {
            if (_queuedInputs.Count == 0)
            {
                return false;
            }

            input = _queuedInputs[0].Input;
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
        lock (_lock) _inputChannel.Writer.TryWrite(new(string.Empty, [], _inputScope));
    }

    internal void SetAttachmentFolder(string folder)
    {
        lock (_lock) _attachmentFolder = Path.GetFullPath(folder);
    }

    internal bool IsCurrentInput(CliComposerInput input)
    {
        lock (_lock) return input.Scope == _inputScope;
    }

    /// <summary>Only preflight failures restore a draft. Dispatched work must never be replayed.</summary>
    internal void RestoreAttachmentDraft(CliComposerInput input)
    {
        RunOnUiThread(() =>
        {
            lock (_lock)
            {
                if (input.Scope != _inputScope)
                    AddLinesUnsafe("System", "The unsent attachment draft belongs to a previous chat and was discarded.");
                else
                {
                    foreach (var path in input.AttachmentPaths)
                        if (!_attachmentPaths.Contains(path, StringComparer.Ordinal)) _attachmentPaths.Add(path);
                    // Preserve anything the user has already started typing.
                    if (_inputField != null && string.IsNullOrEmpty(_inputField.Text?.ToString())) _inputField.Text = input.Text;
                    AddLinesUnsafe("System", "Attachment preparation failed before dispatch. Files remain in the draft; open Files to review them before sending again.");
                }
            }
            UpdateInputFieldHeight();
            UpdateUi();
        });
    }

    public void SetAutomationEnabled(bool isEnabled)
    {
        if (isEnabled) InvalidateReplySuggestion();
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
            _remoteContextUsage = null;
            _contextEstimatedTokens = Math.Max(0, estimatedTokens);
            _contextTriggerTokens = Math.Max(0, triggerTokens);
            _contextLimitTokens = Math.Max(0, limitTokens);
        }

        UpdateUi();
    }

    internal void SetRemoteContextUsage(string? usage)
    {
        lock (_lock) _remoteContextUsage = string.IsNullOrWhiteSpace(usage) ? "Peer context unavailable" : usage.Replace('\n', ' ').Replace('\r', ' ');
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
            if (isInProgress && !_isCompactionInProgress) _compactionTurnCancellation = _modelCancellation;
            else if (!isInProgress) _compactionTurnCancellation = null;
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

    /// <summary>
    /// Updates the chat header row (thread · project · model · effort) shown as the
    /// transcript frame title. Called by Application on startup and thread switches.
    /// </summary>
    private bool _readOnlyTools;
    internal void SetReadOnlyTools(bool enabled)
    {
        lock (_lock) _readOnlyTools = enabled;
        RunOnUiThread(() =>
        {
            lock (_lock) if (_transcriptFrame != null) { _transcriptFrame.Title = BuildHeaderTitleUnsafe(); _transcriptFrame.SetNeedsDisplay(); }
        });
    }
    public void SetChatHeader(string threadName, string projectName, string model, string? effort)
    {
        lock (_lock)
        {
            _headerThreadName = threadName ?? string.Empty;
            _headerProjectName = projectName ?? string.Empty;
            _headerModel = model ?? string.Empty;
            _headerEffort = effort ?? string.Empty;
        }

        RunOnUiThread(() =>
        {
            if (_transcriptFrame != null)
            {
                _transcriptFrame.Title = BuildHeaderTitleUnsafe();
                _transcriptFrame.SetNeedsDisplay();
            }
        });

        UpdateUi();
    }

    /// <summary>
    /// Builds the transcript frame title: thread · project · model · effort.
    /// Reads the header fields set by <see cref="SetChatHeader"/>.
    /// </summary>
    private string BuildHeaderTitleUnsafe()
    {
        var parts = new List<string>();
        if (_readOnlyTools) parts.Add("READ ONLY");
        if (!string.IsNullOrWhiteSpace(_headerThreadName))
        {
            parts.Add(_headerThreadName);
        }
        if (!string.IsNullOrWhiteSpace(_headerProjectName))
        {
            parts.Add(_headerProjectName);
        }
        parts.Add(string.IsNullOrWhiteSpace(_headerModel) ? "model:?" : _headerModel);
        parts.Add($"effort:{(string.IsNullOrWhiteSpace(_headerEffort) ? "default" : _headerEffort)}");
        return string.Join(" · ", parts);
    }

    /// <summary>Supplies the list of selectable provider/model pairs for the model picker.</summary>
    public void SetModelChoices(IReadOnlyList<(string ProviderId, string Model)> choices, string? activeProviderId = null)
        => SetNamedModelChoices(choices.Select(choice => (choice.ProviderId, $"{choice.ProviderId} — {choice.Model}")).ToList(), activeProviderId);

    internal void SetNamedModelChoices(IReadOnlyList<(string Id, string Label)> choices, string? activeProviderId = null,
        string emptyLabel = "No models configured")
    {
        List<string> labels;
        var selectedIndex = -1;
        lock (_lock)
        {
            _emptyModelLabel = emptyLabel;
            _modelChoices.Clear();
            _modelChoices.AddRange(choices.Select(choice => new ModelChoice(choice.Id, choice.Label)));
            labels = _modelChoices.Select(choice => choice.Label).ToList();
            selectedIndex = _modelChoices.FindIndex(choice =>
                string.Equals(choice.ProviderId, activeProviderId, StringComparison.OrdinalIgnoreCase));
        }

        RunOnUiThread(() => PopulateModelSelectorUnsafe(labels, selectedIndex));
    }

    public void SetActiveModelProvider(string providerId)
    {
        List<string> labels;
        int selectedIndex;
        lock (_lock)
        {
            labels = _modelChoices.Select(choice => choice.Label).ToList();
            selectedIndex = _modelChoices.FindIndex(choice =>
                string.Equals(choice.ProviderId, providerId, StringComparison.OrdinalIgnoreCase));
        }

        RunOnUiThread(() => PopulateModelSelectorUnsafe(labels, selectedIndex));
    }

    /// <summary>Registers the handler invoked when a model is picked (receives the provider id).</summary>
    public void SetModelPickerHandler(Func<string, Task> handler)
    {
        _modelPickerHandler = handler;
    }

    /// <summary>Registers the handler invoked when the user cycles reasoning effort from the shell menu.</summary>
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
                AddSystemMessage(_peerOwnsPermissions
                    ? "The peer has not advertised model choices. Configure models on the owning device."
                    : "No configured providers/models to pick from. Add one in Settings > Providers.");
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
            .Select(c => c.Label)
            .ToList();
        _modelPickerList.SetSource(items);
    }

    /// <summary>Cycles reasoning effort via the registered menu action.</summary>
    private void CycleReasoningEffort()
    {
        InvalidateReplySuggestion();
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
            if (_codePane == null)
            {
                return;
            }

            if (_codePane.Visible)
            {
                _codePane.Visible = false;
            }
            else
            {
                _codePane.Visible = ShouldShowCodeUnsafe();
            }

            UpdateSidePaneLayoutUnsafe(ShouldShowCodeUnsafe());
            _top?.SetNeedsDisplay();
        });
    }

    private sealed record PermissionPromptOwner(Action Stop, bool? FullPermission = null, string? Label = null,
        string Title = "Worker Permission", string StopText = "Stop worker", bool ScrollDetails = false);

    public Task<bool> RequestPermissionAsync(string permission, CancellationToken cancellationToken = default, bool allowAutoApproval = true)
    {
        CancellationTokenSource? owningTurn;
        lock (_lock) owningTurn = _modelCancellation;
        return RequestOwnedPermissionAsync(permission, cancellationToken, allowAutoApproval,
            new PermissionPromptOwner(() => CancelSafely(owningTurn)));
    }

    internal Task<bool> RequestWorkerPermissionAsync(string permission, string workerTitle, string parentChat,
        bool fullPermission, Action stopWorker, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stopWorker);
        static string Label(string value) => new(value.Where(character => !char.IsControl(character) &&
            char.GetUnicodeCategory(character) != System.Globalization.UnicodeCategory.Format).Take(128).ToArray());
        return RequestOwnedPermissionAsync(permission, cancellationToken, true,
            new PermissionPromptOwner(stopWorker, fullPermission, $"Worker: {Label(workerTitle)}\nParent chat: {Label(parentChat)}"));
    }

    internal Task<bool> RequestReportPermissionAsync(string permission, string parentChat, bool fullPermission,
        Action stopReport, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stopReport);
        var label = string.Concat(parentChat.Where(character => !char.IsControl(character) &&
            char.GetUnicodeCategory(character) != System.Globalization.UnicodeCategory.Format).Take(256));
        return RequestOwnedPermissionAsync(permission, cancellationToken, true,
            new PermissionPromptOwner(stopReport, fullPermission, "Background report for parent: " + label, "Report Permission", "Stop report turn", ScrollDetails: true));
    }

    private async Task<bool> RequestOwnedPermissionAsync(string permission, CancellationToken cancellationToken, bool allowAutoApproval, PermissionPromptOwner owner)
    {
        using var timeout = new CancellationTokenSource(QuestionRequest.AnswerTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            return await _interactions.RunAsync(token => RequestPermissionCoreAsync(permission, token, allowAutoApproval, owner), linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested && !_interactions.IsClosed)
        {
            if (owner.Label == null) AddSystemMessage("Permission request timed out and was denied.");
            return false;
        }
    }

    private async Task<bool> RequestPermissionCoreAsync(string permission, CancellationToken cancellationToken, bool allowAutoApproval, PermissionPromptOwner owner)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RefreshPermissionPolicy();
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (allowAutoApproval && (owner.FullPermission.HasValue || !_peerOwnsPermissions) && !_permissionReadFailed &&
                Automaton.Core.Models.PermissionOverride.AllowsWithoutAsking(_settingsPermission, owner.FullPermission ?? _fullPermissionMode))
            {
                if (owner.Label == null) AddLinesUnsafe("System", $"Permission auto-approved ({(_settingsPermission == Automaton.Core.Models.PermissionOverride.All ? "Settings: all" : "FULL")}): {permission}");
                UpdateUi();
                return true;
            }
        }

        if (owner.Label == null) AddSystemMessage($"Permission requested: {permission}");

        var permissionResult = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_permissionResult != null)
            {
                throw new InvalidOperationException("Another permission request is already awaiting an answer.");
            }
            _permissionResult = permissionResult;
        }
        using var registration = cancellationToken.Register(() => permissionResult.TrySetCanceled(cancellationToken));
        Dialog? dialog = null;
        RunOnUiThread(() =>
        {
            if (permissionResult.Task.IsCompleted)
            {
                return;
            }
            // A normal overlay keeps the shell's Stop/quit keys live. A nested
            // MessageBox.Run loop cannot be cancelled reliably by the worker.
            var allow = new Button("Allow");
            var deny = new Button("Deny");
            var full = new Button("Full Permission");
            var stop = new Button(owner.Label == null ? "Stop turn" : owner.StopText);
            dialog = owner.Label == null && allowAutoApproval && CanTogglePermission
                ? new Dialog("Permission Request", 70, 10, allow, deny, full, stop)
                : new Dialog("Permission Request", 70, owner.Label == null ? 10 : 12, allow, deny, stop);
            dialog.Width = Dim.Percent(90);
            allow.X = 1; allow.Y = Pos.AnchorEnd(2);
            deny.X = Pos.Right(allow) + 1; deny.Y = Pos.AnchorEnd(2);
            full.X = Pos.Right(deny) + 1; full.Y = Pos.AnchorEnd(2);
            stop.X = 1; stop.Y = Pos.AnchorEnd(1);
            _interactionDialog = dialog;
            _cancelInteraction = () => permissionResult.TrySetResult(false);
            if (owner.Label != null) dialog.Title = owner.Title;
            var details = owner.Label == null ? permission : $"{owner.Label}\n{permission}";
            if (owner.ScrollDetails)
                dialog.Add(new TextView { Text = details, ReadOnly = true, WordWrap = true, X = 1, Y = 1, Width = Dim.Fill(1), Height = Dim.Fill(4) });
            else
                dialog.Add(new Label(details) { X = 1, Y = 1, Width = Dim.Fill(1), Height = Dim.Fill(4) });
            stop.Clicked += () =>
            {
                if (permissionResult.Task.IsCompleted) return;
                try { owner.Stop(); }
                catch (Exception ex) { System.Diagnostics.Trace.TraceError("Permission owner cancellation failed: {0}", ex.GetType().Name); }
                finally { permissionResult.TrySetCanceled(); }
            };
            allow.Clicked += () => permissionResult.TrySetResult(true);
            deny.Clicked += () => permissionResult.TrySetResult(false);
            full.Clicked += () =>
            {
                RefreshPermissionPolicy();
                if (!CanTogglePermission) { AddSystemMessage("Permission mode is controlled by Settings or the owning peer."); return; }
                if (!cancellationToken.IsCancellationRequested && permissionResult.TrySetResult(true))
                {
                    SetPermissionMode(isFullPermission: true, announce: true, message: "Permission mode: FULL (auto-approve).");
                }
            };
            _top?.Add(dialog);
            dialog.SetFocus();
            _top?.SetNeedsDisplay();
        });

        try
        {
            var granted = await permissionResult.Task.ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (owner.Label == null) AddSystemMessage(granted ? "Permission granted." : "Permission denied.");
            return granted;
        }
        finally
        {
            lock (_lock)
            {
                if (ReferenceEquals(_permissionResult, permissionResult))
                {
                    _permissionResult = null;
                }
            }
            RunOnUiThread(() =>
            {
                if (dialog != null)
                {
                    if (ReferenceEquals(_interactionDialog, dialog))
                    {
                        _interactionDialog = null;
                        _cancelInteraction = null;
                    }
                    _top?.Remove(dialog);
                    dialog.Dispose();
                }
                FocusInput();
                _top?.SetNeedsDisplay();
            });
        }
    }

    public async Task<QuestionResponse> RequestQuestionAsync(QuestionRequest request, CancellationToken cancellationToken = default, TimeSpan? answerTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var timeout = new CancellationTokenSource(answerTimeout ?? QuestionRequest.AnswerTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            return await _interactions.RunAsync(token => RequestQuestionCoreAsync(request, token), linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested && !_interactions.IsClosed)
        {
            AddSystemMessage("Question timed out without an answer.");
            return QuestionResponse.Unanswered();
        }
    }

    private async Task<QuestionResponse> RequestQuestionCoreAsync(QuestionRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var completion = new TaskCompletionSource<QuestionResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = token.Register(() => completion.TrySetCanceled(token));
        Dialog? dialog = null;
        RunOnUiThread(() =>
        {
            if (completion.Task.IsCompleted)
            {
                return;
            }
            var submit = new Button("Submit") { IsDefault = true };
            var cancel = new Button("Cancel question");
            dialog = new Dialog("Question", 72, 18, submit, cancel);
            dialog.Width = Dim.Percent(90);
            submit.X = 1; submit.Y = Pos.AnchorEnd(1);
            cancel.X = Pos.Right(submit) + 1; cancel.Y = Pos.AnchorEnd(1);
            var question = new TextView
            {
                X = 1, Y = 0, Width = Dim.Fill(1), Height = 4,
                ReadOnly = true, CanFocus = false, Text = request.Question, WordWrap = true
            };
            var choices = request.Options ?? [];
            var checkboxes = new List<(string Label, CheckBox View)>();
            RadioGroup? singleChoice = null;
            if (choices.Count > 0 && request.MultiSelect)
            {
                var list = new ScrollView { X = 1, Y = 4, Width = Dim.Fill(1), Height = 5, ContentSize = new Size(60, choices.Count) };
                for (var i = 0; i < choices.Count; i++)
                {
                    var choice = choices[i];
                    var checkbox = new CheckBox(FormatQuestionChoice(choice)) { X = 0, Y = i };
                    checkbox.AddKeyBinding(Key.Enter, Command.ToggleChecked);
                    checkboxes.Add((choice.Label, checkbox));
                    list.Add(checkbox);
                }
                dialog.Add(list);
            }
            else if (choices.Count > 0)
            {
                singleChoice = new RadioGroup(choices.Select(choice => (NStack.ustring)FormatQuestionChoice(choice)).ToArray())
                { X = 0, Y = 0, Width = Dim.Fill(), Height = choices.Count, SelectedItem = -1 };
                singleChoice.AddKeyBinding(Key.Enter, Command.Accept);
                var list = new ScrollView { X = 1, Y = 4, Width = Dim.Fill(1), Height = 5, ContentSize = new Size(60, choices.Count) };
                list.Add(singleChoice);
                dialog.Add(list);
            }
            var answer = new CliTextField(string.Empty) { X = 1, Y = 11, Width = Dim.Fill(1) };
            var validation = new Label(string.Empty) { X = 1, Y = 12, Width = Dim.Fill(1) };
            dialog.Add(question, new Label("Answer or additional detail:") { X = 1, Y = 10 }, answer, validation);
            void SubmitQuestion()
            {
                if (completion.Task.IsCompleted || token.IsCancellationRequested)
                {
                    return;
                }
                var selected = request.MultiSelect
                    ? checkboxes.Where(item => item.View.Checked).Select(item => item.Label).ToList()
                    : singleChoice?.SelectedItem is int index && index >= 0 && index < choices.Count
                        ? new List<string> { choices[index].Label } : [];
                var text = answer.Text?.ToString() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(text) && selected.Count == 0)
                {
                    validation.Text = "Enter an answer or select an option.";
                    return;
                }
                completion.TrySetResult(new QuestionResponse
                {
                    Answer = string.IsNullOrWhiteSpace(text) ? string.Join(", ", selected) : text,
                    SelectedOptions = selected
                });
            }
            submit.Clicked += SubmitQuestion;
            answer.KeyPress += args =>
            {
                if (!KeyUtils.MatchesSpecialKey(args.KeyEvent, Key.Enter)) return;
                args.Handled = true;
                SubmitQuestion();
            };
            void CancelQuestion()
            {
                if (completion.TrySetCanceled())
                {
                    CancelSafely(_modelCancellation);
                }
            }
            cancel.Clicked += CancelQuestion;
            _interactionDialog = dialog;
            _cancelInteraction = CancelQuestion;
            _top?.Add(dialog);
            dialog.SetFocus();
            if (choices.Count == 0) answer.SetFocus();
            _top?.SetNeedsDisplay();
        });
        try
        {
            var response = await completion.Task.ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return response;
        }
        finally
        {
            RunOnUiThread(() =>
            {
                if (dialog != null)
                {
                    if (ReferenceEquals(_interactionDialog, dialog))
                    {
                        _interactionDialog = null;
                        _cancelInteraction = null;
                    }
                    _top?.Remove(dialog);
                    dialog.Dispose();
                }
                FocusInput();
                _top?.SetNeedsDisplay();
            });
        }
    }

    private static string FormatQuestionChoice(QuestionChoice choice)
        => string.IsNullOrWhiteSpace(choice.Description) ? choice.Label : $"{choice.Label} — {choice.Description}";

    internal bool HandleInteractionKeys(View.KeyEventEventArgs args)
    {
        var dialog = _interactionDialog;
        if (dialog == null)
        {
            return false;
        }
        args.Handled = true;
        if (args.KeyEvent.Key == Key.Esc)
        {
            _cancelInteraction?.Invoke();
        }
        else
        {
            dialog.SetFocus();
            dialog.ProcessKey(args.KeyEvent);
        }
        return true;
    }

    internal bool HasModalUi => _interactionDialog != null || _attachmentDialog != null || _compactionOverlay?.Visible == true || _modelPickerDialog?.Visible == true;
    internal View? ForegroundModalView => _interactionDialog ??
        (_compactionOverlay?.Visible == true ? _compactionDialog :
         _attachmentDialog ?? (_modelPickerDialog?.Visible == true ? _modelPickerDialog : null));

    public void ClearCodePreview()
    {
        DismissCodePreview();
    }

    public void ClearConversation() => ClearConversationCore(preserveInput: false);

    internal void ReloadConversationTranscript() => ClearConversationCore(preserveInput: true);

    private void ClearConversationCore(bool preserveInput)
    {
        if (!preserveInput) RunOnUiThread(CloseAttachmentManager);
        InvalidateReplySuggestion();
        Guid scope;
        long draftVersion;
        bool clearPendingEdits;
        lock (_lock)
        {
            var discardedFiles = preserveInput ? 0 : _attachmentPaths.Count + _queuedInputs.Sum(item => item.Input.AttachmentPaths.Count);
            if (!preserveInput) _inputScope = Guid.NewGuid();
            scope = _inputScope;
            draftVersion = Interlocked.Read(ref _composerTextVersion);
            clearPendingEdits = !preserveInput && _isConversationSwitching;
            if (!preserveInput) _attachmentPaths.Clear();
            _history.Clear();
            if (!preserveInput) _queuedInputs.Clear();
            if (discardedFiles > 0) AddLinesUnsafe("System", "Chat changed: pending and queued attachment drafts were cleared.");
            if (!preserveInput) _expandedTranscriptGroups.Clear();
            _streamingAssistantText = string.Empty;
            _latestAssistantCodeLanguage = null;
            _latestAssistantCodeText = null;
            _lastEscapePressAt = null;
            ResetInputHistoryNavigationUnsafe();

            if (!preserveInput && _widgetHost != null)
            {
                foreach (var widget in _runtimeWidgets.Values)
                {
                    _widgetHost.Remove(widget.View);
                }
            }

            if (!preserveInput) _runtimeWidgets.Clear();
        }

        RunOnUiThread(() =>
        {
            if (_disposed) return;
            lock (_lock)
            {
                if (_inputScope != scope) return;
                var clearDraft = !preserveInput && (clearPendingEdits || Interlocked.Read(ref _composerTextVersion) == draftVersion);
                var hadDraft = clearDraft && !string.IsNullOrEmpty(_inputField?.Text);
                if (clearDraft && _inputField != null)
                {
                    // A deferred no-op reset must not invalidate a suggestion
                    // generated for this new input scope after the logical clear.
                    if (!string.IsNullOrEmpty(_inputField.Text)) _inputField.Text = "";
                    _inputField.SetCursorIndex(0);
                }
                if (hadDraft) AddLinesUnsafe("System", "Chat changed: the unsent message draft was cleared.");
            }
            UpdateInputFieldHeight();
            UpdateUi();
        });
        UpdateUi();
    }

    internal Guid BeginConversationSwitch()
    {
        InvalidateReplySuggestion();
        Guid scope;
        lock (_lock) { _isConversationSwitching = true; scope = _inputScope; }
        UpdateUi();
        return scope;
    }

    internal async Task EndConversationSwitchAsync(Guid previousScope, CancellationToken token)
    {
        try
        {
            if (_disposed || token.IsCancellationRequested) return;
            lock (_lock)
            {
                if (_inputScope == previousScope)
                {
                    _isConversationSwitching = false;
                    UpdateUi();
                    return;
                }
            }
            await InvokeOnUiThreadAsync(() =>
            {
                lock (_lock) _isConversationSwitching = false;
                ApplyInputEnabledStateUnsafe(_inputRequestedEnabled, IsCompactionInProgress());
                return true;
            }, token).ConfigureAwait(false);
        }
        finally { lock (_lock) _isConversationSwitching = false; }
    }

    /// <summary>Reconciles the rendered history while retaining queued input and the draft composer.</summary>
    internal void ReplaceTranscript(IReadOnlyList<Message> messages)
    {
        StopStreamUpdateTimer();
        lock (_lock)
        {
            _history.Clear();
            _expandedTranscriptGroups.Clear();
            _streamingAssistantText = string.Empty;
            _latestAssistantCodeLanguage = null;
            _latestAssistantCodeText = null;
            foreach (var message in messages)
            {
                if (message.Role == "system") continue;
                if (message.Role == "assistant")
                {
                    if (!string.IsNullOrWhiteSpace(message.Content)) AddAssistantContentUnsafe(message.Content);
                    foreach (var part in message.Parts)
                    {
                        if (part.Type == "reasoning" && !string.IsNullOrWhiteSpace(part.Text)) AddLinesUnsafe("Thinking", part.Text);
                        else if (part.Type == "tool") AddLinesUnsafe("Tool", $"{part.Tool}: {JsonSerializer.Serialize(part.State?.Input)}");
                    }
                }
                else if (message.Role == "user") AddLinesUnsafe("You", message.Content);
                else if (message.Role == "tool") AddLinesUnsafe("Tool", message.Content);
                foreach (var attachment in message.Attachments ?? [])
                    AddLinesUnsafe("System", $"Attachment: {attachment.FileName} ({attachment.MediaType}, {attachment.ByteSize} bytes)");
            }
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

                // A sparse update must retain edits made in the live control.
                // Applying cached creation text would otherwise erase user input.
                if (state.View is TextField or TextView) state.Text = GetWidgetTextUnsafe(state);
                if (state.View is CheckBox currentCheck) state.IsChecked = currentCheck.Checked;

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

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        InvalidateReplySuggestion();
        SignalInputLoopEnd();
        CloseAttachmentManager();
        StopBusyPulse();
        StopStreamUpdateTimer();
        _disposed = true;
        _inputChannel.Writer.TryComplete();
        GC.SuppressFinalize(this);
    }

    internal void InitializeUi()
    {
        LoadPersistedInputHistory();

        _top = TuiApplication.Top;

        _root = new View
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(),
            CanFocus = false
        };
        _root.LayoutComplete += _ => ScheduleComposerLayout();

        _contentArea = new View
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(_inputFrameHeight),
            CanFocus = false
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
            Y = 0,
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
            Y = 0,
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
        _transcriptView.LayoutComplete += _ =>
        {
            // Reflow first: resizing can change both the wrapped line count
            // and the bottom-following position without a message update.
            var count = _transcriptView.TotalLineCount;
            var top = _transcriptView.TopRow;
            var size = Math.Max(count, 1);
            if (_transcriptScrollBar.Size != size) _transcriptScrollBar.Size = size;
            if (_transcriptScrollBar.Position != top) _transcriptScrollBar.Position = top;
        };
        _transcriptFrame.Add(_transcriptScrollBar);

        _codePane = new CodePreviewPane
        {
            X = Pos.Percent(65),
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(),
            ColorScheme = Colors.Base,
            Visible = false
        };

        _codePane.Content.KeyPress += OnNonInputKeyPress;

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

        _queueStrip = new QueueStrip
        {
            X = 0,
            Y = Pos.AnchorEnd(_inputFrameHeight + QueueFrameHeight),
            Width = Dim.Fill(),
            Height = QueueFrameHeight,
            ColorScheme = Colors.Base,
            Visible = false
        };

        _inputFrame = new FrameView("Message")
        {
            X = 0,
            Y = Pos.AnchorEnd(_inputFrameHeight),
            Width = Dim.Fill(),
            Height = _inputFrameHeight,
            ColorScheme = Colors.Base
        };

        _busyLabel = new Label(_busyIndicatorText)
        {
            X = Pos.AnchorEnd(38),
            Y = 0,
            Width = 15,
            ColorScheme = Colors.Base,
            Visible = false
        };

        _busyIndicator = new ProgressBar
        {
            X = Pos.AnchorEnd(22),
            Y = 0,
            Width = 21,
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
        _inputField.TextChanged += () => { Interlocked.Increment(ref _composerTextVersion); InvalidateReplySuggestion(refreshUi: false); UpdateInputFieldHeight(); };
        _inputField.LayoutComplete += _ => ScheduleComposerLayout();

        _compactionOverlay = new View
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(),
            ColorScheme = Colors.TopLevel,
            CanFocus = false,
            Visible = false
        };

        _modelSelector = new ComboBox
        {
            X = 8,
            Y = 0,
            Width = Dim.Fill(39),
            Height = 4,
            ReadOnly = true,
            ColorScheme = Colors.Base
        };
        _modelSelector.SelectedItemChanged += OnModelSelectorChanged;
        var modelLabel = new ModelFocusLabel(_modelSelector)
        {
            X = 1,
            Y = 0,
            Width = 7,
            Height = 1,
            ColorScheme = Colors.Base
        };
        _modelSelector.Enter += _ => modelLabel.SetNeedsDisplay();
        _modelSelector.Leave += _ => modelLabel.SetNeedsDisplay();

        _filesButton = new Button("Files") { X = 1, Y = Pos.AnchorEnd(1), Width = 15, ColorScheme = Colors.Base };
        _filesButton.Clicked += ShowAttachmentManager;
        _filesButton.KeyPress += OnNonInputKeyPress;
        _inputFrame.LayoutComplete += _ =>
        {
            // Keep the editor intact on narrow terminals; the menu entry
            // remains available when the action row cannot fit another button.
            _filesButton.Visible = _inputFrame.Bounds.Width >= 40;
        };
        _sendButton = new Button("Send")
        {
            X = Pos.AnchorEnd(ComposerActionsWidth),
            Y = Pos.AnchorEnd(1),
            Width = 10,
            ColorScheme = Colors.Base
        };
        _sendButton.Clicked += SubmitInput;
        _sendButton.KeyPress += OnNonInputKeyPress;

        _cancelButton = new Button("Cancel")
        {
            X = Pos.AnchorEnd(11),
            Y = Pos.AnchorEnd(1),
            Width = 10,
            ColorScheme = Colors.Base
        };
        _cancelButton.Clicked += CancelCurrentResponse;
        _cancelButton.KeyPress += OnNonInputKeyPress;
        _compactionOverlay.KeyPress += args => args.Handled = true;

        _compactionDialog = new Dialog("Compaction", CompactionDialogWidth, CompactionDialogHeight)
        {
            ColorScheme = Colors.Dialog,
            CanFocus = true,
            Modal = true,
            Visible = false
        };

        _compactionDialogLabel = new Label(DefaultCompactionStatusText)
        {
            X = 1,
            Y = 0,
            Width = Dim.Fill(2),
            Height = 2,
            ColorScheme = Colors.Dialog,
            CanFocus = false
        };
        _compactionDialog.Add(_compactionDialogLabel);
        var stopCompaction = new Button("Stop turn") { X = 1, Y = Pos.AnchorEnd(1) };
        stopCompaction.Clicked += () =>
        {
            CancellationTokenSource? owner;
            lock (_lock)
            {
                if (!_isCompactionInProgress || _compactionDialog?.Visible != true) return;
                owner = _compactionTurnCancellation;
                _compactionStatusText = "Stopping compaction…";
            }
            CancelSafely(owner); UpdateUi();
        };
        _compactionDialog.AddButton(stopCompaction);
        stopCompaction.X = 1; stopCompaction.Y = Pos.AnchorEnd(1);

        _inputFrame.Add(modelLabel, _modelSelector, _busyLabel, _busyIndicator, _inputField, _filesButton, _sendButton, _cancelButton);
        _contentArea.Add(_transcriptFrame, _codePane, _widgetHost);
        _root.Add(_contentArea, _queueStrip, _inputFrame, _compactionOverlay);

        _modelPickerDialog = CreateModelPickerDialog();
        _top.Add(_modelPickerDialog);
        _top.Add(_compactionDialog);

        List<string> initialModelLabels;
        lock (_lock)
        {
            initialModelLabels = _modelChoices.Select(choice => choice.Label).ToList();
        }
        PopulateModelSelectorUnsafe(initialModelLabels, -1);

        UpdateInputFieldHeight();
        UpdateSidePaneLayoutUnsafe(false);
        UpdateUi();
        _initialized = true;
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
        RefreshPermissionPolicy();
        if (!CanTogglePermission) { AddSystemMessage("Permission mode is controlled by Settings or the owning peer."); return; }
        if (_savePermissionMode != null)
        {
            lock (_lock) _permissionModeSavePending = true;
            UpdateUi();
            PermissionModeSaveCompletion = SavePermissionModeAsync(!FullPermissionMode);
            return;
        }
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

    private void OpenProjects()
    {
        // The persistent left tree replaces the modal Projects dialog: the shell focuses it.
        FocusTreeRequested?.Invoke();
    }

    /// <summary>Focuses the content pane (chat area).</summary>
    public void FocusContent()
    {
        RunOnUiThread(() =>
        {
            // Navigation may have queued this before an action opens a dialog.
            // Keep that dialog's current child focus when the callback arrives.
            if (ForegroundModalView is { } modal)
            {
                if (!modal.HasFocus) modal.SetFocus();
            }
            else if (CanUseBackgroundControls?.Invoke() == false)
            {
                // Shell menus own focus too; they are outside ChatPage's
                // dialogs and may have opened after this callback was queued.
                return;
            }
            else if (_inputRequestedEnabled)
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

        string? providerId;
        lock (_lock)
        {
            if (index < 0 || index >= _modelChoices.Count)
            {
                return;
            }

            providerId = _modelChoices[index].ProviderId;
        }

        _modelPickerDialog.Visible = false;
        _modelPickerDialog.SuperView?.SetNeedsDisplay();
        FocusContent();
        InvalidateReplySuggestion();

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

    private void OnModelSelectorChanged(ListViewItemEventArgs args)
    {
        if (_suppressModelSelectorChange)
        {
            return;
        }
        if (!BackgroundControlsAllowed)
        {
            List<string> labels;
            lock (_lock) labels = _modelChoices.Select(choice => choice.Label).ToList();
            PopulateModelSelectorUnsafe(labels, _activeSelectorIndex);
            return;
        }

        SelectModelFromSelector(args.Item);
    }

    private void SelectModelFromSelector(int index)
    {
        Func<string, Task>? handler;
        string providerId;
        lock (_lock)
        {
            if (index < 0 || index >= _modelChoices.Count || _modelPickerHandler == null)
            {
                return;
            }

            providerId = _modelChoices[index].ProviderId;
            handler = _modelPickerHandler;
        }

        InvalidateReplySuggestion();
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

    private void PopulateModelSelectorUnsafe(List<string> labels, int selectedIndex)
    {
        if (_modelSelector == null)
        {
            return;
        }

        _suppressModelSelectorChange = true;
        try
        {
            _activeSelectorIndex = selectedIndex;
            _modelSelector.SetSource(labels);
            _modelSelector.Text = selectedIndex >= 0 && selectedIndex < labels.Count
                ? labels[selectedIndex]
                : labels.FirstOrDefault() ?? _emptyModelLabel;
            UpdateModelSelectorEnabledUnsafe(_isCompactionInProgress);
        }
        finally
        {
            _suppressModelSelectorChange = false;
        }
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

        if (MatchesSpecialKey(args.KeyEvent, Key.Enter, requireShift: true) ||
            MatchesSpecialKey(args.KeyEvent, Key.J, requireCtrl: true) ||
            // Unix Console.ReadKey reports the LF byte from Ctrl+J as Ctrl+Enter.
            MatchesSpecialKey(args.KeyEvent, Key.Enter, requireCtrl: true))
        {
            _inputField?.ReplaceSelection("\n");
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
        if (!BackgroundControlsAllowed) return;
        lock (_lock) if (_isConversationSwitching || _peerSelectionRequired) return;
        if (IsCompactionInProgress())
        {
            return;
        }

        var text = _inputField?.Text?.ToString() ?? string.Empty;
        if (TryAttachmentCommand(text))
        {
            if (_inputField != null) { _inputField.Text = string.Empty; UpdateInputFieldHeight(); }
            UpdateUi();
            FocusInput();
            return;
        }

        CliComposerInput input;
        lock (_lock)
        {
            if (string.IsNullOrWhiteSpace(text) && _attachmentPaths.Count == 0) return;
            // Navigation/settings commands do not consume the draft or turn into file sends.
            var command = text.TrimStart().StartsWith("/", StringComparison.Ordinal) || text.Trim().Equals("exit", StringComparison.OrdinalIgnoreCase);
            input = new(text, command ? [] : Array.AsReadOnly(_attachmentPaths.ToArray()), _inputScope);
            if (!command) _attachmentPaths.Clear();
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
                _queuedInputs.Add(new QueuedInputItem(Guid.NewGuid().ToString(), input, DateTimeOffset.Now));
            }

            UpdateUi();
            FocusInput();
            return;
        }

        _inputChannel.Writer.TryWrite(input);
        UpdateUi();
        FocusInput();
    }

    private bool TryAttachmentCommand(string text)
    {
        var trimmed = text.Trim();
        var split = trimmed.IndexOfAny([' ', '\t']);
        var command = split < 0 ? trimmed : trimmed[..split];
        if (!command.Equals("/attach", StringComparison.OrdinalIgnoreCase) &&
            !command.Equals("/attachments", StringComparison.OrdinalIgnoreCase) &&
            !command.Equals("/detach", StringComparison.OrdinalIgnoreCase)) return false;
        var argument = split < 0 ? string.Empty : trimmed[(split + 1)..].Trim();
        try
        {
            lock (_lock)
            {
                if (command.Equals("/attach", StringComparison.OrdinalIgnoreCase))
                {
                    AddAttachmentPathUnsafe(argument);
                }
                else if (command.Equals("/detach", StringComparison.OrdinalIgnoreCase))
                {
                    if (argument.Equals("all", StringComparison.OrdinalIgnoreCase)) _attachmentPaths.Clear();
                    else if (int.TryParse(argument, out var index) && index >= 1 && index <= _attachmentPaths.Count) _attachmentPaths.RemoveAt(index - 1);
                    else throw new ArgumentException("Use /detach NUMBER from /attachments, or /detach all.");
                }
                else if (argument.Length != 0) throw new ArgumentException("Use /attachments without arguments.");
                var listing = _attachmentPaths.Count == 0 ? "No pending attachments." : "Pending attachments (read when sent):\n" +
                    string.Join("\n", _attachmentPaths.Select((path, i) => $"{i + 1}. {SearchPage.Clean(path, 512)}"));
                AddLinesUnsafe("System", listing);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        { AddErrorMessage(SearchPage.Clean(ex.Message, 512)); }
        return true;
    }

    private void CancelCurrentResponse()
    {
        if (!BackgroundControlsAllowed) return;
        InvalidateReplySuggestion();
        CancellationTokenSource? cancellation;
        lock (_lock)
        {
            cancellation = _isAssistantBusy ? _modelCancellation : null;
        }

        if (cancellation == null)
        {
            SetTransientStatus("No model response is running.");
            return;
        }

        CancelSafely(cancellation);
        SetTransientStatus("Stopping turn…");
    }

    private static void CancelSafely(CancellationTokenSource? cancellation)
    {
        try
        {
            cancellation?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The owner completed/disposed the turn after the key was read.
        }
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
        if (string.IsNullOrWhiteSpace(message)) return;
        var blockId = Guid.NewGuid().ToString();
        foreach (var line in message.Replace("\r\n", "\n").Split('\n'))
        {
            _history.Add(new ChatEntry(Guid.NewGuid().ToString(), DateTime.Now.ToString("HH:mm:ss"), role, line, blockId));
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
        }

        _latestAssistantCodeLanguage = codeBlock?.Language;
        _latestAssistantCodeText = codeBlock?.Code;
        AddLinesUnsafe("Assistant", transcriptMessage);
    }

    private void DismissCodePreview()
    {
        lock (_lock)
        {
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
            "textfield" => new CliTextField(text)
            {
                ColorScheme = TextAreaScheme,
                WantMousePositionReports = true,
                WantContinuousButtonPressed = true
            },
            "textarea" => new CliTextView
            {
                Text = text,
                WordWrap = true,
                AllowsTab = false,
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
        // Editors own typing and navigation. The shell still handles its global
        // commands; the chat fallback must not move these edits into the composer.
        if (state.View is not TextField and not TextView) state.View.KeyPress += OnNonInputKeyPress;

        if (state.View is Button button)
        {
            button.Clicked += () => OnRuntimeWidgetEvent(state.Id, "clicked");
        }

        if (state.View is CheckBox checkBox)
        {
            checkBox.AddKeyBinding(Key.Enter, Command.ToggleChecked);
            checkBox.Toggled += _ =>
            {
                // gui.cs supplies the previous value to Toggled.
                var isChecked = checkBox.Checked;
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
                if (!string.Equals(textField.Text?.ToString(), state.Text ?? string.Empty, StringComparison.Ordinal))
                    textField.Text = state.Text ?? string.Empty;
                textField.ReadOnly = state.IsReadOnly ?? false;
                break;

            case TextView textView:
                if (!string.Equals(textView.Text?.ToString(), state.Text ?? string.Empty, StringComparison.Ordinal))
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
        if (_transcriptFrame == null || _transcriptView == null || _widgetHost == null || _codePane == null || _inputFrame == null || _queueStrip == null)
        {
            return;
        }

        var hasWidgets = _runtimeWidgets.Count > 0;
        UpdateInputFieldHeight();
        var bottomReservedHeight = GetBottomReservedHeightUnsafe();
        var hasSidePane = hasCode || hasWidgets;
        var sidePaneTop = 0;

        _transcriptFrame.Width = hasSidePane ? Dim.Percent(TranscriptPercent) : Dim.Fill();
        _transcriptView.Width = Dim.Fill(1);
        _transcriptView.Height = Dim.Fill();
        if (_contentArea != null)
        {
            _contentArea.Height = Dim.Fill(bottomReservedHeight);
        }
        _codePane.Visible = hasCode;
        _widgetHost.Visible = hasWidgets;
        _queueStrip.Visible = _queuedInputs.Count > 0;
        _queueStrip.Y = Pos.AnchorEnd(bottomReservedHeight);
        _inputFrame.Y = Pos.AnchorEnd(_inputFrameHeight);

        if (!hasSidePane)
        {
            _top?.SetNeedsDisplay();
            return;
        }

        if (hasCode && hasWidgets)
        {
            // Stack code above the widget host with a fixed vertical split.
            // Two Dim.Fill() siblings would each claim the full remaining
            // height and overlap, so the code frame takes a percentage and
            // the widget host fills what is left below it.
            _codePane.X = Pos.Percent(TranscriptPercent);
            _codePane.Y = sidePaneTop;
            _codePane.Width = Dim.Fill();
            _codePane.Height = Dim.Percent(CodePaneSplitPercent);

            _widgetHost.X = Pos.Percent(TranscriptPercent);
            _widgetHost.Y = Pos.Bottom(_codePane);
            _widgetHost.Width = Dim.Fill();
            _widgetHost.Height = Dim.Fill();
        }
        else if (hasCode)
        {
            _codePane.X = Pos.Percent(TranscriptPercent);
            _codePane.Y = sidePaneTop;
            _codePane.Width = Dim.Fill();
            _codePane.Height = Dim.Fill();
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
        if (_queueStrip == null)
        {
            return;
        }

        _queueStrip.SetCount(queuedInputs.Count);
        _queueStrip.Visible = queuedInputs.Count > 0;
        _queueStrip.Items.RemoveAll();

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

            _queueStrip.Items.Add(label, cancelButton, immediateButton);
        }

        if (queuedInputs.Count > QueueVisibleRows)
        {
            _queueStrip.Items.Add(new Label($"... {queuedInputs.Count - QueueVisibleRows} more queued")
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
        return _inputFrameHeight + (_queuedInputs.Count > 0 ? QueueFrameHeight : 0);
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
        if (!BackgroundControlsAllowed) return;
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

    private bool ShouldShowCodeUnsafe() => false; // Code belongs inline in the conversation.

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

            transcript.Append(message.AsSpan(fenceStart, closingFence + 3 - fenceStart));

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
            if (_transcriptView == null || _codePane == null)
            {
                return;
            }

            var previousTopRow = _transcriptView.TopRow;
            _refreshAttachmentDialog?.Invoke();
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
            lock (_lock) _inputField!.Placeholder = _replySuggestion == null ? null : $"Suggested: {_replySuggestion}\nMenu > Use suggested reply";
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
            
            if (!string.Equals(_lastStatusText, status, StringComparison.Ordinal))
            {
                _lastStatusText = status;
                StatusChanged?.Invoke(status);
            }
            UpdateBusyIndicatorUnsafe();
            UpdateQueueUiUnsafe(queuedInputs);
            _codePane.SetContent(codeBlock?.Language, codeBlock?.Code ?? string.Empty);
            UpdateSidePaneLayoutUnsafe(ShouldShowCodeUnsafe());
            UpdateCompactionDialogUnsafe(isCompactionInProgress, compactionStatusText, inputRequestedEnabled);
            _top?.SetNeedsDisplay();
        });
    }

    private IReadOnlyList<TranscriptRenderEntry> BuildTranscriptEntriesUnsafe()
    {
        var lines = new List<TranscriptRenderEntry>();
        var history = _history.GroupBy(entry => entry.BlockId)
            .Select(group => group.First() with { Text = string.Join('\n', group.Select(entry => entry.Text)) }).ToList();

        for (var index = 0; index < history.Count; index++)
        {
            var entry = history[index];
            if (!ShouldRollUpRole(entry.Role))
            {
                lines.Add(CreateTranscriptRenderEntry(entry.Role, entry.Text));
                continue;
            }

            var groupedEntries = new List<ChatEntry> { entry };
            while (index + 1 < history.Count && string.Equals(history[index + 1].Role, entry.Role, StringComparison.Ordinal))
            {
                groupedEntries.Add(history[index + 1]);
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
            lines.Add(CreateTranscriptRenderEntry("Assistant", streamingTranscript));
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
        var permission = PermissionStatusText;
        var activity = (string.IsNullOrWhiteSpace(_transientStatus) ? "Ready" : _transientStatus!) +
            (_attachmentPaths.Count == 0 ? string.Empty : $" | Files: {_attachmentPaths.Count}");
        var contextUsage = BuildContextUsageTextUnsafe();
        return string.IsNullOrWhiteSpace(contextUsage)
            ? $"{permission} | {activity}"
            : $"{permission} | {activity} | {contextUsage}";
    }

    private string BuildContextUsageTextUnsafe()
    {
        if (_remoteContextUsage != null) return _remoteContextUsage;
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
        if (isBusy) InvalidateReplySuggestion();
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
        return new TranscriptRenderEntry(role, style.Prefix, text, style.PrefixAttribute, style.TextAttribute, null,
            Markdown: role is "Assistant" or "Thinking");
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
        summary += isExpanded ? " Enter to collapse." : " Enter to expand.";

        return new TranscriptRenderEntry(role, style.Prefix, summary, style.PrefixAttribute, style.TextAttribute, groupId);
    }

    private static TranscriptRoleStyle GetTranscriptRoleStyle(string role)
    {
        if (CliTheme.UsesExtendedPalette)
        {
            var (accent, background) = role switch
            {
                "You" => (Color.BrightMagenta, Color.Magenta),
                "Assistant" => (Color.BrightBlue, Color.Blue),
                "Tool" => (Color.BrightGreen, Color.Green),
                "System" => (Color.BrightYellow, Color.Brown),
                "Error" => (Color.BrightRed, Color.Red),
                _ => (Color.Gray, Color.Black)
            };
            return new TranscriptRoleStyle("│ ", TAttribute.Make(accent, background), TAttribute.Make(Color.White, background));
        }
        // Role accents follow the active palette (CliTheme): bright-on-black for
        // the default/dark themes, dark-on-light when a light theme is applied.
        if (CliTheme.IsLight)
        {
            return role switch
            {
                "You" => new TranscriptRoleStyle("> ", TAttribute.Make(Color.Brown, Color.White), TAttribute.Make(Color.Black, Color.White)),
                "Assistant" => new TranscriptRoleStyle("AI ", TAttribute.Make(Color.Blue, Color.White), TAttribute.Make(Color.Black, Color.White)),
                "Thinking" => new TranscriptRoleStyle("[thinking] ", TAttribute.Make(Color.DarkGray, Color.White), TAttribute.Make(Color.DarkGray, Color.White)),
                "Tool" => new TranscriptRoleStyle("[tool] ", TAttribute.Make(Color.Green, Color.White), TAttribute.Make(Color.Black, Color.White)),
                "System" => new TranscriptRoleStyle("[system] ", TAttribute.Make(Color.Magenta, Color.White), TAttribute.Make(Color.Black, Color.White)),
                "Error" => new TranscriptRoleStyle("[error] ", TAttribute.Make(Color.Red, Color.White), TAttribute.Make(Color.Red, Color.White)),
                _ => new TranscriptRoleStyle(string.Empty, TAttribute.Make(Color.Black, Color.White), TAttribute.Make(Color.Black, Color.White))
            };
        }

        return role switch
        {
            "You" => new TranscriptRoleStyle("> ", TAttribute.Make(Color.BrightMagenta, Color.Black), TAttribute.Make(Color.White, Color.Black)),
            "Assistant" => new TranscriptRoleStyle("AI ", TAttribute.Make(Color.BrightBlue, Color.Black), TAttribute.Make(Color.White, Color.Black)),
            "Thinking" => new TranscriptRoleStyle("[thinking] ", TAttribute.Make(Color.Gray, Color.Black), TAttribute.Make(Color.Gray, Color.Black)),
            "Tool" => new TranscriptRoleStyle("[tool] ", TAttribute.Make(Color.BrightGreen, Color.Black), TAttribute.Make(Color.White, Color.Black)),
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
            var isCompactionInProgress = IsCompactionInProgress();
            ApplyInputEnabledStateUnsafe(enabled, isCompactionInProgress);

            if (isCompactionInProgress)
            {
                _compactionDialog?.SetFocus();
            }
            // Reading the next turn is background bookkeeping. A queued enable
            // must not steal focus after the user moves to search or another
            // control. Explicit Send/navigation/dialog actions own focus return.
            else if (enabled && _top?.MostFocused == null)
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

        if (TryHandleEscapeCancellation(args))
        {
            return true;
        }

        _compactionDialog?.SetFocus();
        // This overlay has one focusable control. Native Tab traversal can
        // leave a single-control Dialog when it shares the shell Toplevel.
        if (!KeyUtils.TryGetTabDirection(args.KeyEvent, out _))
            _compactionDialog?.ProcessKey(args.KeyEvent);
        _top?.SetNeedsDisplay();
        args.Handled = true;
        return true;
    }

    private static bool TryHandleTranscriptClipboardShortcut(View.KeyEventEventArgs args, TranscriptView transcriptView)
    {
        var letter = args.KeyEvent.Key & ~(Key.CtrlMask | Key.AltMask | Key.ShiftMask);
        if (!KeyUtils.MatchesSpecialKey(args.KeyEvent, letter, requireCtrl: true))
        {
            if (KeyUtils.MatchesSpecialKey(args.KeyEvent, Key.Esc) && transcriptView.HasSelection)
            {
                transcriptView.ClearSelection();
                args.Handled = true;
                return true;
            }

            return false;
        }

        switch (letter)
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
            CancelSafely(cancellation);
            AddSystemMessage("Queued message moved to the front. Stopping the current turn.");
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
            CancelSafely(cancellation);
            AddSystemMessage("Stopping the current turn.");
        }
        else if (shouldAnnounceArm)
        {
            AddSystemMessage("Press Esc again to stop the current turn.");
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

        // NetDriver encodes Ctrl in Key as well as (or instead of) KeyModifiers.
        // Compare the letter after validating the exact modifier combination.
        var letter = args.KeyEvent.Key & ~(Key.CtrlMask | Key.AltMask | Key.ShiftMask);
        if (!KeyUtils.MatchesSpecialKey(args.KeyEvent, letter, requireCtrl: true))
        {
            return false;
        }

        switch (letter)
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

        InsertClipboardText(clipboardText);
    }

    private void InsertClipboardText(string clipboardText)
    {
        if (_inputField == null) return;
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

    private void ScheduleComposerLayout()
    {
        var loop = TuiApplication.MainLoop;
        if (_disposed || _composerLayoutQueued || loop == null) return;
        if (_composerViewport is { } previous && previous == ComposerViewport()) return;
        _composerLayoutQueued = true;
        // FrameView's inner bounds are finalized after LayoutComplete. Resize
        // outside that pass so its action row uses the new client height.
        loop.Invoke(() =>
        {
            _composerLayoutQueued = false;
            if (!_disposed && ReferenceEquals(loop, TuiApplication.MainLoop))
            {
                _composerViewport = ComposerViewport();
                UpdateInputFieldHeight();
            }
        });
    }

    private (int Width, int Height, bool HasQueuedInput)? _composerViewport;

    private (int Width, int Height, bool HasQueuedInput) ComposerViewport()
    {
        lock (_lock) return (_inputField?.Bounds.Width ?? 0, _root?.Bounds.Height ?? 0, _queuedInputs.Count > 0);
    }

    private void UpdateInputFieldHeight()
    {
        if (_inputField == null)
        {
            return;
        }

        var maximumLines = InputMaxVisibleLines;
        if (_root?.Bounds.Height > 0)
        {
            var available = _root.Bounds.Height - MinimumTranscriptHeight - InputFrameChromeHeight -
                (_queuedInputs.Count > 0 ? QueueFrameHeight : 0);
            maximumLines = Math.Clamp(available, 1, InputMaxVisibleLines);
        }
        var visibleLineCount = Math.Clamp(_inputField.WrappedLineCount, Math.Min(InputMinVisibleLines, maximumLines), maximumLines);

        if (_inputVisibleLineCount != visibleLineCount)
        {
            _inputField.Height = visibleLineCount;
            _inputVisibleLineCount = visibleLineCount;
            _inputFrameHeight = visibleLineCount + InputFrameChromeHeight;
            if (_inputFrame != null)
            {
                _inputFrame.Height = _inputFrameHeight;
                _inputFrame.Y = Pos.AnchorEnd(_inputFrameHeight);
            }
            var bottomReservedHeight = GetBottomReservedHeightUnsafe();
            if (_contentArea != null) _contentArea.Height = Dim.Fill(bottomReservedHeight);
            if (_queueStrip != null) _queueStrip.Y = Pos.AnchorEnd(bottomReservedHeight);
            _inputFrame?.SetNeedsDisplay();
            _top?.SetNeedsDisplay();
        }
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

        if (_top?.MostFocused is TextField or TextView or CheckBox or RadioGroup)
        {
            return;
        }
        if (_top?.MostFocused is Button && args.KeyEvent.Key == Key.Space)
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

        var value = (int)((uint)args.KeyEvent.KeyValue & (uint)Key.CharMask);
        ReplaceSelectedInputText(System.Text.Rune.TryCreate(value, out var rune) ? rune.ToString() : ((char)value).ToString());
        if (!_inputField.HasFocus) _inputField.SetFocus();
        args.Handled = true;
        return true;
    }

    private static bool ShouldRedirectToInput(KeyEvent keyEvent)
    {
        if (keyEvent.IsAlt || keyEvent.IsCtrl)
        {
            return false;
        }

        if ((keyEvent.Key & (Key.SpecialMask & ~Key.ShiftMask)) != 0) return false;
        var value = (int)((uint)keyEvent.KeyValue & (uint)Key.CharMask);
        return value <= char.MaxValue ? !char.IsControl((char)value)
            : System.Text.Rune.TryCreate(value, out var rune) && !System.Text.Rune.IsControl(rune);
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
        => KeyUtils.MatchesSpecialKey(keyEvent, expectedKey, requireCtrl, requireShift, requireAlt);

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
            var isCompactionInProgress = IsCompactionInProgress();
            if (isCompactionInProgress)
            {
                _compactionDialog?.SetFocus();
            }
            else if (_interactionDialog is { Visible: true } interaction)
            {
                // Closing an earlier question/permission queues this callback.
                // A newer dialog may already own a checkbox or answer field.
                // Preserve that child focus instead of stealing it for chat.
                if (!interaction.HasFocus) interaction.SetFocus();
            }
            else if (_attachmentDialog is { } attachments)
            {
                if (!attachments.HasFocus) attachments.SetFocus();
            }
            else if (_modelPickerDialog is { Visible: true } picker)
            {
                if (!picker.HasFocus) picker.SetFocus();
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
            _root?.BringSubviewToFront(_compactionOverlay);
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

        var isEnabled = inputRequestedEnabled && !isCompactionInProgress && !_isConversationSwitching && !_peerSelectionRequired;
        _inputField.Enabled = isEnabled;
        if (_filesButton is not null)
        {
            _filesButton.Enabled = isEnabled;
            _filesButton.Text = _attachmentPaths.Count == 0 ? "Files" : $"Files ({_attachmentPaths.Count})";
        }
        _inputField.DesiredCursorVisibility = isEnabled
            ? CursorVisibility.Default
            : CursorVisibility.Invisible;

        if (_sendButton is not null)
        {
            _sendButton.Enabled = isEnabled;
        }

        UpdateModelSelectorEnabledUnsafe(isCompactionInProgress);
    }

    private void UpdateModelSelectorEnabledUnsafe(bool isCompactionInProgress)
    {
        if (_modelSelector is not null)
            _modelSelector.Enabled = _modelChoices.Count > 0 && !isCompactionInProgress && !_isConversationSwitching && !_peerSelectionRequired;
        UpdateInputFrameTabStopUnsafe();
    }

    // ComboBox's internal text field retains its focus fill while inactive,
    // and its read-only cursor can remain hidden in the native terminal.
    private sealed class ModelFocusLabel(ComboBox selector) : Label("Model:")
    {
        public override Terminal.Gui.Attribute GetNormalColor()
            => selector.HasFocus ? GetFocusColor() : base.GetNormalColor();
    }

    private void UpdateInputFrameTabStopUnsafe()
    {
        if (_inputFrame == null) return;
        var available = _inputField?.Enabled == true || _modelSelector?.Enabled == true ||
            _sendButton?.Enabled == true || _cancelButton?.Enabled == true || _filesButton?.Enabled == true;
        _inputFrame.TabStop = available;
        if (available) return;
        // A FrameView's internal ContentView remains focusable after its last
        // child is disabled. Skip that empty stop and leave an already focused
        // empty frame, without changing focus in other panes or dialogs.
        for (var focused = _top?.MostFocused; focused != null; focused = focused.SuperView)
        {
            if (!ReferenceEquals(focused, _inputFrame)) continue;
            _transcriptView?.SetFocus();
            break;
        }
    }

    private bool IsCompactionInProgress()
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

            // The terminal framework can repaint parent surfaces for a child
            // animation. Bound idle output for SSH and slower VT renderers.
            _busyPulseToken = TuiApplication.MainLoop.AddTimeout(TimeSpan.FromSeconds(1), _ =>
            {
                if (_disposed || !_isAssistantBusy || _busyIndicator == null)
                {
                    _busyPulseToken = null;
                    return false;
                }

                _busyIndicator.Pulse();
                _busyIndicator.SetNeedsDisplay();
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
        if (_cancelButton != null)
        {
            _cancelButton.Enabled = _isAssistantBusy && _modelCancellation != null;
        }
        UpdateInputFrameTabStopUnsafe();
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

