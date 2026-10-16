using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json;
using Automaton.Core.Interfaces;
using Automaton.Core.Services;
using Automaton.Core.Services.TaskLists;
using Automaton.UI.Models;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Automaton.UI.ViewModels;

/// <summary>One line of the pinned task list as the chat draws it.</summary>
public sealed class TaskListLine
{
    public TaskListLine(TaskListItem item)
    {
        if (item == null)
        {
            throw new ArgumentNullException(nameof(item));
        }

        Text = item.Text;
        Status = item.Status;
    }

    public string Text { get; }

    public string Status { get; }

    public bool IsDone => Status == TaskListItem.Completed;

    public bool IsInProgress => Status == TaskListItem.InProgress;

    /// <summary>A tick when done, a filled arrow while in progress, an empty circle to do.</summary>
    public string Mark => Status switch
    {
        TaskListItem.Completed => "✓",
        TaskListItem.InProgress => "▶",
        _ => "○"
    };

    public double LineOpacity => IsDone ? 0.55 : 1.0;

    public FontWeight LineWeight => IsInProgress ? FontWeight.SemiBold : FontWeight.Normal;
}

public partial class MainWindowViewModel
{
    // ============================================================================
    // PINNED TASK LIST
    //
    // The model's working list for the job in hand (the task_list tool), shown above the message
    // box while it has items. The model writes it and decides when to clear it; the view only
    // draws it. Kept current from the tool's own results, which reach this view whether the chat
    // runs in this process, a headless host, or on another device.
    // ============================================================================

    public ObservableCollection<TaskListLine> ActiveTaskList { get; } = new();

    [ObservableProperty]
    private bool _hasActiveTaskList;

    [ObservableProperty]
    private string _activeTaskListSummary = string.Empty;

    /// <summary>Whether the pinned list shows its lines or only its header. Not saved.</summary>
    [ObservableProperty]
    private bool _isTaskListExpanded = true;

    private bool _taskListStoreHooked;

    [RelayCommand]
    private void ToggleTaskListExpanded()
    {
        IsTaskListExpanded = !IsTaskListExpanded;
    }

    /// <summary>
    /// Shows the session's list. A chat run here reads it from the store; a remote chat's list came
    /// with its transcript or from its last task_list result.
    /// </summary>
    private void SyncActiveTaskList(ChatSessionState? session)
    {
        HookTaskListStore();

        if (session == null)
        {
            ShowTaskList(Array.Empty<TaskListItem>(), "(no chat)");
            return;
        }

        if (!session.IsRemoteConversation)
        {
            var sessionId = session.Context?.SessionId;
            try
            {
                session.TaskItems = ChatTaskListStore.Shared.Get(sessionId).ToList();
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"[TASKLIST] SyncActiveTaskList: could not read the list for {sessionId} - {ex.Message}");
            }
        }

        ShowTaskList(session.TaskItems ?? new List<TaskListItem>(), session.Key);
    }

    /// <summary>
    /// A task_list call finished in some chat: keep its new list on that session, and redraw if it
    /// is the one on screen.
    /// </summary>
    private void OnTaskListToolResult(ChatSessionState session, string? toolName, ToolResult? result)
    {
        if (session == null || result == null || !string.Equals(toolName, TaskListToolInfo.ToolId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var items = ReadTaskListFromResult(result);
        if (items == null)
        {
            AutomatonDebug.LogWarning($"[TASKLIST] OnTaskListToolResult: {session.Key} - the result carried no list");
            return;
        }

        session.TaskItems = items;
        AutomatonDebug.Log($"[TASKLIST] OnTaskListToolResult: {session.Key} - {ChatTaskListStore.Describe(items)}");
        if (ReferenceEquals(session, _currentChatSession))
        {
            ShowTaskList(items, session.Key);
        }
    }

    /// <summary>The list in a task_list result's metadata, or null when it has none.</summary>
    internal static List<TaskListItem>? ReadTaskListFromResult(ToolResult result)
    {
        if (result?.Metadata == null || !result.Metadata.TryGetValue(TaskListToolInfo.ItemsMetadataKey, out var raw) || raw == null)
        {
            return null;
        }

        // A string here; a JsonElement once the result has crossed the wire from another device.
        var json = raw is JsonElement element && element.ValueKind == JsonValueKind.String
            ? element.GetString()
            : raw.ToString();
        if (string.IsNullOrWhiteSpace(json))
        {
            return new List<TaskListItem>();
        }

        try
        {
            return ChatTaskListStore.Clean(JsonSerializer.Deserialize<List<TaskListItem>>(json));
        }
        catch (JsonException ex)
        {
            AutomatonDebug.LogError($"[TASKLIST] ReadTaskListFromResult: unreadable list - {ex.Message}");
            return null;
        }
    }

    private void ShowTaskList(IReadOnlyList<TaskListItem> items, string? sessionKey)
    {
        ActiveTaskList.Clear();
        foreach (var item in items)
        {
            ActiveTaskList.Add(new TaskListLine(item));
        }

        var done = items.Count(item => item.Status == TaskListItem.Completed);
        ActiveTaskListSummary = items.Count == 0 ? string.Empty : $"{done} of {items.Count} done";
        HasActiveTaskList = items.Count > 0;
        AutomatonDebug.Log($"[TASKLIST] ShowTaskList: {sessionKey ?? "(none)"} - {ChatTaskListStore.Describe(items.ToList())}");
    }

    /// <summary>A chat run in this process writes its list here; follow it as it changes.</summary>
    private void HookTaskListStore()
    {
        if (_taskListStoreHooked)
        {
            return;
        }

        _taskListStoreHooked = true;
        ChatTaskListStore.Changed += (sessionId, items) => Dispatcher.UIThread.Post(() =>
        {
            var session = _currentChatSession;
            if (session == null || session.IsRemoteConversation ||
                !string.Equals(session.Context?.SessionId, sessionId, StringComparison.Ordinal))
            {
                return;
            }

            session.TaskItems = items.ToList();
            ShowTaskList(items, session.Key);
        });
    }
}
