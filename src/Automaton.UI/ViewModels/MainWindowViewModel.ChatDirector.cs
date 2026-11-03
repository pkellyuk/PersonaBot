using System;
using System.Collections.ObjectModel;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Avalonia.Threading;
using Automaton.AI.Director;
using Automaton.AI.Services;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.UI.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;

namespace Automaton.UI.ViewModels;

/// <summary>A compact task snapshot for the chat-scoped Director panel.</summary>
public sealed class ChatDirectorTaskItemViewModel
{
    public ChatDirectorTaskItemViewModel(DirectorGoal goal)
    {
        Title = goal.Title;
        Status = goal.Status switch
        {
            DirectorGoalStatus.Running => "Working",
            DirectorGoalStatus.Blocked => "Needs input",
            _ => goal.Status.ToString()
        };
        Activity = goal.Status == DirectorGoalStatus.Blocked
            ? goal.BlockedQuestion
            : goal.LastStatus;
    }

    public string Title { get; }
    public string Status { get; }
    public string? Activity { get; }
    public bool HasActivity => !string.IsNullOrWhiteSpace(Activity);
}

/// <summary>
/// Presentation and local conversation state for the Director anchored inside a
/// chat. Director turns are shown in the transcript but deliberately remain outside
/// the chat session's model context.
/// </summary>
public partial class MainWindowViewModel
{
    private const int ChatDirectorContextPreviewLength = 180;
    private DirectorGoalService? _chatDirectorGoals;
    private string? _chatDirectorVoiceSessionKey;
    private readonly HashSet<string> _recordedChatDirectorCompletionIds = new(StringComparer.OrdinalIgnoreCase);

    private const string ChatDirectorBubbleVisibleKey = "chat.directorBubble.visible";
    private const string ChatDirectorBubbleOffsetXKey = "chat.directorBubble.offsetX";
    private const string ChatDirectorBubbleOffsetYKey = "chat.directorBubble.offsetY";
    private bool _loadingChatDirectorBubble;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChatDirectorBubbleVisible))]
    private bool _isChatDirectorPanelOpen;

    /// <summary>The user's choice to keep the "Talk to Director" bubble over every chat.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChatDirectorBubbleVisible))]
    private bool _showChatDirectorBubble = true;

    /// <summary>
    /// Whether the bubble is drawn. While the chat's Director is running it stays, hidden or
    /// not: with the panel closed it is the only way to stop the microphone.
    /// </summary>
    public bool IsChatDirectorBubbleVisible =>
        !IsChatDirectorPanelOpen && (ShowChatDirectorBubble || IsChatDirectorVoiceActive);

    [ObservableProperty]
    private string _chatDirectorContextText = "No conversation context yet.";

    [ObservableProperty]
    private string _chatDirectorTaskScopeNote = "Background work is matched by project and working folder.";

    [ObservableProperty]
    private string _chatDirectorLiveTranscription = string.Empty;

    [ObservableProperty]
    private bool _isChatDirectorComposerMode;

    [ObservableProperty]
    private bool _isChatDirectorTypedTurnRunning;

    public bool HasChatDirectorLiveTranscription => !string.IsNullOrWhiteSpace(ChatDirectorLiveTranscription);

    public string ChatComposerWatermark => _currentChatSession?.IsReadOnly == true
        ? "Worker conversation — read only"
        : IsChatDirectorComposerMode
            ? "Message this chat's Director (kept out of the main chat model)..."
            : HasReplySuggestion
                ? $"{CurrentReplySuggestion}    [Tab]"
                : "Type your message...";

    public string ChatComposerSendLabel => IsChatDirectorComposerMode
        ? IsChatDirectorTypedTurnRunning ? "Director…" : "Send to Director"
        : "Send";

    public ObservableCollection<ChatDirectorTaskItemViewModel> ChatDirectorRelatedTasks { get; } = new();

    public string ChatDirectorScopeTitle => string.IsNullOrWhiteSpace(ActiveThreadName)
        ? "Current chat"
        : ActiveThreadName;

    public string ChatDirectorProjectText => string.IsNullOrWhiteSpace(ActiveProjectName)
        ? "Workspace"
        : ActiveProjectName;

    public string ChatDirectorPathText => string.IsNullOrWhiteSpace(ActiveConversationPath)
        ? "No working folder"
        : ActiveConversationPath;

    public string ChatDirectorIdentityText
    {
        get
        {
            var identity = _currentChatSession?.ThreadId;
            if (string.IsNullOrWhiteSpace(identity))
            {
                identity = _currentChatSession?.RemoteThreadId;
            }

            if (string.IsNullOrWhiteSpace(identity))
            {
                identity = _currentChatSession?.Key;
            }

            return string.IsNullOrWhiteSpace(identity) ? "Session not loaded" : $"Thread {Shorten(identity, 20)}";
        }
    }

    public bool HasChatDirectorRelatedTasks => ChatDirectorRelatedTasks.Count > 0;

    public string ChatDirectorTaskSummary => ChatDirectorRelatedTasks.Count switch
    {
        0 => "No related background work",
        1 => "1 related background task",
        _ => $"{ChatDirectorRelatedTasks.Count} related background tasks"
    };

    private void InitializeChatDirector()
    {
        LoadChatDirectorBubbleVisibility();
        _chatDirectorGoals = _serviceProvider?.GetService<DirectorGoalService>();
        if (_chatDirectorGoals != null)
        {
            _chatDirectorGoals.GoalChanged += OnChatDirectorGoalChanged;
        }

        RefreshChatDirectorContext();
    }

    private void LoadChatDirectorBubbleVisibility()
    {
        AutomatonDebug.Log("[ChatDirectorBubble] LoadChatDirectorBubbleVisibility: Entry");
        _loadingChatDirectorBubble = true;
        try
        {
            var saved = ConfigDatabase.Instance.GetSettingValue(ChatDirectorBubbleVisibleKey);
            ShowChatDirectorBubble = !bool.TryParse(saved, out var visible) || visible;
            AutomatonDebug.Log($"[ChatDirectorBubble] LoadChatDirectorBubbleVisibility: Exit - saved='{saved}', show={ShowChatDirectorBubble}");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"[ChatDirectorBubble] LoadChatDirectorBubbleVisibility: Exit - could not read it, keeping it shown: {ex.Message}");
        }
        finally
        {
            _loadingChatDirectorBubble = false;
        }
    }

    partial void OnShowChatDirectorBubbleChanged(bool value)
    {
        if (_loadingChatDirectorBubble)
        {
            return;
        }

        AutomatonDebug.Log($"[ChatDirectorBubble] OnShowChatDirectorBubbleChanged: show={value}");
        SaveChatDirectorBubbleSetting(ChatDirectorBubbleVisibleKey, value ? "true" : "false");
    }

    /// <summary>The bubble's saved offset from its default corner; zero when it has never been moved.</summary>
    public (double X, double Y) LoadChatDirectorBubbleOffset()
    {
        AutomatonDebug.Log("[ChatDirectorBubble] LoadChatDirectorBubbleOffset: Entry");
        try
        {
            var database = ConfigDatabase.Instance;
            var x = ParseChatDirectorBubbleOffset(database.GetSettingValue(ChatDirectorBubbleOffsetXKey));
            var y = ParseChatDirectorBubbleOffset(database.GetSettingValue(ChatDirectorBubbleOffsetYKey));
            AutomatonDebug.Log($"[ChatDirectorBubble] LoadChatDirectorBubbleOffset: Exit - x={x}, y={y}");
            return (x, y);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"[ChatDirectorBubble] LoadChatDirectorBubbleOffset: Exit - could not read it, using the default corner: {ex.Message}");
            return (0, 0);
        }
    }

    public void SaveChatDirectorBubbleOffset(double x, double y)
    {
        AutomatonDebug.Log($"[ChatDirectorBubble] SaveChatDirectorBubbleOffset: x={x}, y={y}");
        SaveChatDirectorBubbleSetting(ChatDirectorBubbleOffsetXKey, x.ToString(CultureInfo.InvariantCulture));
        SaveChatDirectorBubbleSetting(ChatDirectorBubbleOffsetYKey, y.ToString(CultureInfo.InvariantCulture));
    }

    private static double ParseChatDirectorBubbleOffset(string? saved)
    {
        return double.TryParse(saved, NumberStyles.Float, CultureInfo.InvariantCulture, out var offset) && double.IsFinite(offset)
            ? offset
            : 0;
    }

    private static void SaveChatDirectorBubbleSetting(string key, string value)
    {
        try
        {
            ConfigDatabase.Instance.SetSettingValue(key, value);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"[ChatDirectorBubble] SaveChatDirectorBubbleSetting: {key}: {ex.Message}");
        }
    }

    /// <summary>The roles "Run roles now" can run in this chat: every enabled role with a prompt.</summary>
    public ObservableCollection<RoleRunOption> RunnableRoles { get; } = new();

    public bool HasRunnableRoles => RunnableRoles.Count > 0;

    /// <summary>Re-read when the menu opens, so a role added in Settings shows without a restart.</summary>
    public void RefreshRunnableRoles()
    {
        AutomatonDebug.Log("[Roles] RefreshRunnableRoles: Entry");
        RunnableRoles.Clear();
        var config = LoadCurrentAppConfig();
        if (config != null)
        {
            foreach (var role in RoleExecutionService.GetRolesToRunNow(config, Array.Empty<string>()))
            {
                var key = role.Key;
                var name = string.IsNullOrWhiteSpace(role.Value.Name) ? key : role.Value.Name!.Trim();
                var label = string.IsNullOrWhiteSpace(role.Value.Provider) ? name : $"{name} ({role.Value.Provider.Trim()})";
                RunnableRoles.Add(new RoleRunOption(key, label, new RelayCommand(() => RunRolesNow(key))));
            }
        }

        OnPropertyChanged(nameof(HasRunnableRoles));
        AutomatonDebug.Log($"[Roles] RefreshRunnableRoles: Exit - {RunnableRoles.Count} role(s): {string.Join(", ", RunnableRoles.Select(option => option.Key))}");
    }

    /// <summary>"Run roles now": the named role, or every enabled role when none is named.</summary>
    [RelayCommand]
    private void RunRolesNow(string? roleKey)
    {
        var session = _currentChatSession;
        AutomatonDebug.Log($"[Roles] RunRolesNow: Entry - role={roleKey ?? "(all)"}, session={session?.Key ?? "(none)"}");
        if (session == null || session.IsReadOnly)
        {
            AutomatonDebug.LogWarning("[Roles] RunRolesNow: Exit - no chat that takes input is open");
            return;
        }

        var roles = string.IsNullOrWhiteSpace(roleKey) ? Array.Empty<string>() : new[] { roleKey.Trim() };
        SendProtocolConversationMessageAsync(session, runRolesNow: roles).FireAndForget("RunRolesNow");
    }

    [RelayCommand]
    private void HideChatDirectorBubble()
    {
        ShowChatDirectorBubble = false;
    }

    [RelayCommand]
    private void ToggleChatDirectorPanel()
    {
        IsChatDirectorPanelOpen = !IsChatDirectorPanelOpen;
        if (IsChatDirectorPanelOpen)
        {
            RefreshChatDirectorScope();
        }
    }

    [RelayCommand]
    private void CloseChatDirectorPanel()
    {
        IsChatDirectorPanelOpen = false;
    }

    [RelayCommand]
    private void ToggleChatDirectorVoice()
    {
        IsChatDirectorPanelOpen = true;
        RefreshChatDirectorScope();
        ToggleDirector(DirectorVoiceScope.Chat);
    }

    [RelayCommand]
    private void ToggleChatDirectorMute()
    {
        if (!IsChatDirectorVoiceActive)
        {
            return;
        }

        _directorVoiceLoop?.ToggleMute();
    }

    [RelayCommand]
    private void SendChatDirectorVoiceMessageBuffer()
    {
        _directorVoiceLoop?.SendRecognitionBuffer();
    }

    [RelayCommand]
    private void ClearChatDirectorVoiceMessageBuffer()
    {
        _directorVoiceLoop?.ClearRecognitionBuffer();
    }

    private void AppendChatDirectorConversationRecord(string? sessionKey, string speaker, string text)
    {
        if (string.IsNullOrWhiteSpace(sessionKey)
            || string.IsNullOrWhiteSpace(text)
            || !_chatSessions.TryGetValue(sessionKey, out var session))
        {
            return;
        }

        session.Messages.Add(ChatMessage.LocalRecord($"Director conversation · {speaker}", text.Trim()));
        if (ReferenceEquals(session, _currentChatSession) && IsAtBottom)
        {
            OnRequestScrollToBottom();
        }
    }

    private async System.Threading.Tasks.Task SendChatDirectorTypedMessageAsync(ChatSessionState session)
    {
        var userText = InputText.Trim();
        if (string.IsNullOrWhiteSpace(userText) || IsChatDirectorTypedTurnRunning)
        {
            return;
        }

        // The Director takes text only. Say so rather than sending the message and
        // leaving the files sitting in the composer with no explanation.
        if (HasPendingAttachments)
        {
            AppendChatDirectorConversationRecord(
                session.Key,
                "Director",
                "The Director does not accept attachments. Switch the composer back to the chat model to send them.");
            return;
        }

        if (IsDirectorActive && _directorVoiceScope != DirectorVoiceScope.Chat)
        {
            AppendChatDirectorConversationRecord(
                session.Key,
                "Director",
                "The global Director voice session is active. Stop it before sending to this chat's Director.");
            return;
        }

        if (IsChatDirectorVoiceActive
            && !string.Equals(_chatDirectorVoiceSessionKey, session.Key, StringComparison.Ordinal))
        {
            AppendChatDirectorConversationRecord(
                session.Key,
                "Director",
                "Voice is still scoped to another chat. Stop that Director session before sending here.");
            return;
        }

        var conversation = EnsureDirectorConversationService();
        if (conversation == null)
        {
            AppendChatDirectorConversationRecord(session.Key, "Director", "Director is unavailable on this device.");
            return;
        }

        var scope = new DirectorConversationScope(
            session.Key,
            session.ThreadId ?? session.RemoteThreadId,
            _activeProject?.Id,
            session.IsRemoteConversation
                ? session.RemoteDirectory ?? session.WorkingDirectory
                : session.WorkingDirectory);
        var scopedText = BuildChatDirectorUtterance(userText);
        var voiceWillRenderReply = IsChatDirectorVoiceActive;

        RecordInputHistory(session, userText);
        InputText = string.Empty;
        AppendChatDirectorConversationRecord(session.Key, "You (typed)", userText);

        IsChatDirectorTypedTurnRunning = true;
        try
        {
            var reply = await conversation.SendScopedAsync(
                scopedText,
                scope,
                announceReply: voiceWillRenderReply).ConfigureAwait(true);

            if (!voiceWillRenderReply && !string.IsNullOrWhiteSpace(reply))
            {
                AppendChatDirectorConversationRecord(session.Key, "Director", reply);
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[ChatDirector] Typed turn failed: {ex.Message}");
            AppendChatDirectorConversationRecord(session.Key, "Director error", ex.Message);
        }
        finally
        {
            IsChatDirectorTypedTurnRunning = false;
        }
    }

    private void RefreshChatDirectorScope()
    {
        OnPropertyChanged(nameof(ChatDirectorScopeTitle));
        OnPropertyChanged(nameof(ChatDirectorProjectText));
        OnPropertyChanged(nameof(ChatDirectorPathText));
        OnPropertyChanged(nameof(ChatDirectorIdentityText));
        RefreshChatDirectorContext();
        RefreshChatDirectorRelatedTasksAsync().FireAndForget();
    }

    private void RefreshChatDirectorContext()
    {
        var session = _currentChatSession;
        if (session == null)
        {
            ChatDirectorContextText = "No conversation context yet.";
            return;
        }

        var latestUserMessage = session.Messages
            .LastOrDefault(message => string.Equals(message.Role, "user", StringComparison.OrdinalIgnoreCase)
                                      && !string.IsNullOrWhiteSpace(message.Content))
            ?.Content
            ?.Trim();

        ChatDirectorContextText = string.IsNullOrWhiteSpace(latestUserMessage)
            ? $"{session.Messages.Count} messages. No user request has been recorded yet."
            : $"{session.Messages.Count} messages. Latest request: {Shorten(latestUserMessage, ChatDirectorContextPreviewLength)}";
    }

    private async System.Threading.Tasks.Task RefreshChatDirectorRelatedTasksAsync()
    {
        var goals = _chatDirectorGoals;
        var session = _currentChatSession;
        if (goals == null || session == null)
        {
            ReplaceChatDirectorTasks([]);
            return;
        }

        var sessionKey = session.Key;
        var projectId = _activeProject?.Id;
        var workingDirectory = session.IsRemoteConversation
            ? session.RemoteDirectory
            : session.WorkingDirectory;

        if (session.IsRemoteConversation)
        {
            ChatDirectorTaskScopeNote = "Remote task linking is not available in this first slice.";
        }
        else if (!string.IsNullOrWhiteSpace(projectId))
        {
            ChatDirectorTaskScopeNote = "Matched by project or working folder; task records are not thread-specific yet.";
        }
        else
        {
            ChatDirectorTaskScopeNote = "Matched by this chat's working folder.";
        }

        var active = await goals.ListActiveAsync().ConfigureAwait(true);
        if (_currentChatSession?.Key != sessionKey)
        {
            return;
        }

        var related = active
            .Where(goal => IsGoalRelated(goal, projectId, workingDirectory, session.IsRemoteConversation))
            .Take(4)
            .Select(goal => new ChatDirectorTaskItemViewModel(goal))
            .ToList();

        ReplaceChatDirectorTasks(related);
    }

    private void ReplaceChatDirectorTasks(System.Collections.Generic.IEnumerable<ChatDirectorTaskItemViewModel> tasks)
    {
        ChatDirectorRelatedTasks.Clear();
        foreach (var task in tasks)
        {
            ChatDirectorRelatedTasks.Add(task);
        }

        OnPropertyChanged(nameof(HasChatDirectorRelatedTasks));
        OnPropertyChanged(nameof(ChatDirectorTaskSummary));
    }

    private void OnChatDirectorGoalChanged(DirectorGoal goal)
    {
        Dispatcher.UIThread.Post(() =>
        {
            AppendChatDirectorCompletionRecord(goal);
            if (IsChatDirectorPanelOpen)
            {
                RefreshChatDirectorRelatedTasksAsync().FireAndForget();
            }
        });
    }

    private void AppendChatDirectorCompletionRecord(DirectorGoal goal)
    {
        if (!goal.IsTerminal
            || string.IsNullOrWhiteSpace(goal.OriginatingSessionKey)
            || !_recordedChatDirectorCompletionIds.Add(goal.Id)
            || !_chatSessions.TryGetValue(goal.OriginatingSessionKey, out var session))
        {
            return;
        }

        var sessionThreadId = session.ThreadId ?? session.RemoteThreadId;
        if (!string.IsNullOrWhiteSpace(goal.OriginatingThreadId)
            && !string.Equals(goal.OriginatingThreadId, sessionThreadId, StringComparison.OrdinalIgnoreCase))
        {
            AutomatonDebug.LogWarning($"[ChatDirector] Refusing completion record for mismatched thread, goal={goal.Id}");
            return;
        }

        var status = goal.Status switch
        {
            DirectorGoalStatus.Done => "Completed",
            DirectorGoalStatus.Cancelled => "Stopped",
            _ => "Failed"
        };
        var process = string.IsNullOrWhiteSpace(goal.WorkerStateId)
            ? "Director worker"
            : $"Worker {Shorten(goal.WorkerStateId, 18)}";
        var outcome = string.IsNullOrWhiteSpace(goal.Outcome) ? "No result summary was provided." : goal.Outcome.Trim();

        session.Messages.Add(ChatMessage.LocalRecord(
            $"Background work · {status}",
            $"{goal.Title}\n{process}\n{outcome}"));

        if (ReferenceEquals(session, _currentChatSession) && IsAtBottom)
        {
            OnRequestScrollToBottom();
        }
    }

    partial void OnChatDirectorLiveTranscriptionChanged(string value)
    {
        OnPropertyChanged(nameof(HasChatDirectorLiveTranscription));
        if (_directorVoiceLoop != null
            && !string.Equals(_directorVoiceLoop.RecognitionBuffer, value, StringComparison.Ordinal))
        {
            _directorVoiceLoop.SetRecognitionBuffer(value);
        }
    }

    partial void OnIsChatDirectorComposerModeChanged(bool value)
    {
        OnPropertyChanged(nameof(ChatComposerWatermark));
        OnPropertyChanged(nameof(ChatComposerSendLabel));
    }

    partial void OnIsChatDirectorTypedTurnRunningChanged(bool value)
    {
        OnPropertyChanged(nameof(ChatComposerSendLabel));
        OnPropertyChanged(nameof(CanSend));
        _sendMessageCommand?.NotifyCanExecuteChanged();
    }

    private static bool IsGoalRelated(
        DirectorGoal goal,
        string? projectId,
        string? workingDirectory,
        bool isRemote)
    {
        if (isRemote)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(projectId)
            && string.Equals(goal.ProjectId, projectId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return PathsEqual(goal.WorkingDirectory, workingDirectory);
    }

    private static bool PathsEqual(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
        {
            return false;
        }

        try
        {
            return string.Equals(
                Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);
        }
    }

    private static string Shorten(string value, int maxLength)
    {
        var singleLine = string.Join(" ", value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return singleLine.Length <= maxLength ? singleLine : singleLine[..maxLength] + "…";
    }

    partial void OnActiveProjectNameChanged(string value)
    {
        OnPropertyChanged(nameof(ChatDirectorProjectText));
    }

    partial void OnActiveThreadNameChanged(string value)
    {
        OnPropertyChanged(nameof(ChatDirectorScopeTitle));
        RefreshChatDirectorScope();
    }

    partial void OnActiveConversationPathChanged(string value)
    {
        OnPropertyChanged(nameof(ChatDirectorPathText));
    }
}
