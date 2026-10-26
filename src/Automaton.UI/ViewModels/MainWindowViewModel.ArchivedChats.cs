using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Automaton.Core.Interfaces;
using Automaton.Core.Services;
using Automaton.Tools.Models;
using Automaton.Tools.Tools;
using Automaton.UI.Models;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Automaton.UI.ViewModels;

/// <summary>
/// Archiving a chat from the sidebar, and the Archived chats list that restores one.
/// </summary>
/// <remarks>
/// <para>
/// Both go through the manage_chats tool's logic rather than a path of their own. A local
/// chat is changed by <see cref="ChatThreadCommands"/> directly, which raises the event
/// <see cref="OnThreadArchiveChanged"/> answers, so the sidebar updates the way it does
/// when the LLM archives a chat. A chat on another device is changed by running
/// manage_chats there over tool_invoke, exactly as the LLM would; that device's next tree
/// snapshot is what takes it out of, or puts it back into, this sidebar.
/// </para>
/// <para>
/// Archiving asks for no confirmation: nothing is lost, and the list restores it.
/// </para>
/// </remarks>
public partial class MainWindowViewModel
{
    private static readonly TimeSpan ArchivedChatsListTimeout = TimeSpan.FromSeconds(20);

    private static readonly JsonSerializerOptions ArchivedChatsJsonOptions = new() { PropertyNameCaseInsensitive = true };

    /// <summary>The archived chats on this device and every reachable peer, newest archive first.</summary>
    public ObservableCollection<ArchivedChatItem> ArchivedChats { get; } = new();

    [ObservableProperty]
    private bool _showArchivedChats;

    [ObservableProperty]
    private bool _isLoadingArchivedChats;

    /// <summary>Under the list: how many there are, and any device that could not be asked.</summary>
    [ObservableProperty]
    private string _archivedChatsStatus = string.Empty;

    /// <summary>True when the menu target is a chat this sidebar can archive.</summary>
    public static bool CanArchive(MenuItemModel? item)
    {
        if (item == null)
        {
            return false;
        }

        var isLocal = item.ViewType == "ProjectThread" && item.Thread != null && item.Project != null;
        var isRemote = item.ViewType == "RemoteConversation" && !string.IsNullOrEmpty(item.RemoteThreadId) && item.Device != null;
        return isLocal || isRemote;
    }

    /// <summary>Archives the chat behind <paramref name="item"/>, here or on the device that owns it.</summary>
    public async Task ArchiveChatAsync(MenuItemModel item)
    {
        AutomatonDebug.Log($"[MainWindowViewModel] ArchiveChatAsync: Entry - label={item?.Label}, viewType={item?.ViewType}");

        if (item == null)
        {
            throw new ArgumentNullException(nameof(item));
        }

        if (!CanArchive(item))
        {
            AutomatonDebug.Log("[MainWindowViewModel] ArchiveChatAsync: Exit - not an archivable chat");
            return;
        }

        var label = item.Label;
        try
        {
            if (item.Thread != null)
            {
                var threadId = item.Thread.Id;
                var outcome = await Task.Run(() =>
                {
                    var commands = ChatThreadCommands.Default;
                    return commands.SetArchived(commands.Resolve(threadId), archived: true);
                });
                StatusText = outcome.Changed ? $"Archived '{label}'" : outcome.Message;
                AutomatonDebug.Log($"[MainWindowViewModel] ArchiveChatAsync: Exit - local, changed={outcome.Changed}");
                return;
            }

            var device = item.Device!;
            var result = await InvokeManageChatsAsync(
                device.DeviceId,
                new ManageChatsToolParameters { Action = "archive", Chat = item.RemoteThreadId });
            StatusText = $"Archived '{label}' on {device.DeviceName}";
            AutomatonDebug.Log($"[MainWindowViewModel] ArchiveChatAsync: Exit - remote on {device.DeviceName}, title={result.Title}");

            // The peer's own snapshot removes the node; asking for its tree now just saves waiting for the poll.
            _remoteSessionService?.SendGetTreeRequest(device.DeviceId, 0);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[MainWindowViewModel] ArchiveChatAsync: Exit - failed: {ex.Message}");
            StatusText = $"Could not archive '{label}': {ex.Message}";
        }
    }

    /// <summary>Opens the Archived chats list and fills it.</summary>
    public async Task OpenArchivedChatsAsync()
    {
        AutomatonDebug.Log("[MainWindowViewModel] OpenArchivedChatsAsync: Entry");

        ShowArchivedChats = true;
        await RefreshArchivedChatsAsync();

        AutomatonDebug.Log("[MainWindowViewModel] OpenArchivedChatsAsync: Exit");
    }

    public void CloseArchivedChats()
    {
        AutomatonDebug.Log("[MainWindowViewModel] CloseArchivedChats");
        ShowArchivedChats = false;
    }

    /// <summary>
    /// Reads this device's archived chats, and asks every reachable peer for theirs at the
    /// same time. A peer that does not answer costs its own line in the status, not the list.
    /// </summary>
    public async Task RefreshArchivedChatsAsync()
    {
        AutomatonDebug.Log("[MainWindowViewModel] RefreshArchivedChatsAsync: Entry");

        if (IsLoadingArchivedChats)
        {
            AutomatonDebug.Log("[MainWindowViewModel] RefreshArchivedChatsAsync: Exit - already loading");
            return;
        }

        IsLoadingArchivedChats = true;
        ArchivedChatsStatus = "Looking for archived chats...";

        try
        {
            var problems = new List<string>();
            const string localName = "This device";

            var localTask = Task.Run(() => ChatThreadCommands.Default
                .List(includeArchived: true, archivedOnly: true)
                .Select(chat => ToArchivedChatItem(chat, deviceId: null, localName))
                .ToList());

            // Headless hosts share this machine's database: asking one lists our own chats again.
            var peers = (_remoteSessionService?.GetOtherDevices() ?? [])
                .Where(device => !DeviceIdentityService.IsHeadlessHostId(device.DeviceId))
                .ToList();

            var peerTasks = peers.Select(async device =>
            {
                if (!string.Equals(device.Status, "online", StringComparison.OrdinalIgnoreCase))
                {
                    return (Items: new List<ArchivedChatItem>(), Problem: $"{device.DeviceName} is {device.Status}");
                }

                try
                {
                    var result = await InvokeManageChatsAsync(
                        device.DeviceId,
                        new ManageChatsToolParameters { Action = "list", ArchivedOnly = true },
                        ArchivedChatsListTimeout);
                    var items = ReadChatsMetadata(result)
                        .Select(chat => ToArchivedChatItem(chat, device.DeviceId, device.DeviceName))
                        .ToList();
                    return (Items: items, Problem: (string?)null);
                }
                catch (Exception ex)
                {
                    AutomatonDebug.LogWarning($"[MainWindowViewModel] RefreshArchivedChatsAsync: {device.DeviceName} failed - {ex.Message}");
                    return (Items: new List<ArchivedChatItem>(), Problem: $"{device.DeviceName} did not answer ({ex.Message})");
                }
            }).ToList();

            var local = await localTask;
            var remote = await Task.WhenAll(peerTasks);

            problems.AddRange(remote.Select(r => r.Problem).Where(p => p != null)!);

            ArchivedChats.Clear();
            foreach (var item in local.Concat(remote.SelectMany(r => r.Items))
                         .OrderByDescending(item => item.ArchivedAt, StringComparer.Ordinal))
            {
                ArchivedChats.Add(item);
            }

            var summary = ArchivedChats.Count == 0
                ? "No archived chats."
                : $"{ArchivedChats.Count} archived chat(s) on {1 + peers.Count} device(s).";
            ArchivedChatsStatus = problems.Count == 0
                ? summary
                : $"{summary} Not included: {string.Join("; ", problems)}.";

            AutomatonDebug.Log($"[MainWindowViewModel] RefreshArchivedChatsAsync: Exit - {ArchivedChats.Count} chat(s), {problems.Count} problem(s)");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[MainWindowViewModel] RefreshArchivedChatsAsync: Exit - failed: {ex.Message}");
            ArchivedChatsStatus = $"Could not list archived chats: {ex.Message}";
        }
        finally
        {
            IsLoadingArchivedChats = false;
        }
    }

    /// <summary>Restores <paramref name="item"/> and takes it off the list.</summary>
    public async Task RestoreArchivedChatAsync(ArchivedChatItem item)
    {
        AutomatonDebug.Log($"[MainWindowViewModel] RestoreArchivedChatAsync: Entry - name={item?.Name}, device={item?.DeviceName}");

        if (item == null)
        {
            throw new ArgumentNullException(nameof(item));
        }

        if (item.IsRestoring)
        {
            AutomatonDebug.Log("[MainWindowViewModel] RestoreArchivedChatAsync: Exit - already restoring");
            return;
        }

        item.IsRestoring = true;
        try
        {
            if (item.IsLocal)
            {
                var threadId = item.ThreadId;
                await Task.Run(() =>
                {
                    var commands = ChatThreadCommands.Default;
                    commands.SetArchived(commands.Resolve(threadId), archived: false);
                });
            }
            else
            {
                await InvokeManageChatsAsync(
                    item.DeviceId!,
                    new ManageChatsToolParameters { Action = "restore", Chat = item.ThreadId });
                _remoteSessionService?.SendGetTreeRequest(item.DeviceId!, 0);
            }

            ArchivedChats.Remove(item);
            ArchivedChatsStatus = $"Restored '{item.Name}' to {item.ProjectName}.";
            StatusText = $"Restored '{item.Name}'";
            AutomatonDebug.Log("[MainWindowViewModel] RestoreArchivedChatAsync: Exit - restored");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[MainWindowViewModel] RestoreArchivedChatAsync: Exit - failed: {ex.Message}");
            ArchivedChatsStatus = $"Could not restore '{item.Name}': {ex.Message}";
            item.IsRestoring = false;
        }
    }

    /// <summary>Runs manage_chats on <paramref name="deviceId"/> and returns its result, or throws its error.</summary>
    private async Task<ToolResult> InvokeManageChatsAsync(string deviceId, ManageChatsToolParameters parameters, TimeSpan? timeout = null)
    {
        AutomatonDebug.Log($"[MainWindowViewModel] InvokeManageChatsAsync: Entry - device={deviceId}, action={parameters?.Action}, chat={parameters?.Chat}");

        if (string.IsNullOrWhiteSpace(deviceId))
        {
            throw new ArgumentException("A device id is required.", nameof(deviceId));
        }

        if (parameters == null)
        {
            throw new ArgumentNullException(nameof(parameters));
        }

        var rpc = _remoteSessionService
            ?? throw new InvalidOperationException("Not connected to other devices.");

        var response = await rpc.InvokeRemoteToolAsync(
            deviceId,
            ManageChatsTool.ToolId,
            JsonSerializer.Serialize(parameters),
            timeout);

        if (!string.IsNullOrEmpty(response.Error))
        {
            throw new InvalidOperationException(response.Error);
        }

        var result = string.IsNullOrEmpty(response.ResultJson)
            ? null
            : JsonSerializer.Deserialize<ToolResult>(response.ResultJson, ArchivedChatsJsonOptions);

        AutomatonDebug.Log($"[MainWindowViewModel] InvokeManageChatsAsync: Exit - title={result?.Title}");
        return result ?? throw new InvalidOperationException("The device returned no result.");
    }

    /// <summary>
    /// The chats a remote 'list' carried in its metadata. After the trip over the wire the
    /// value is raw JSON rather than the records the tool put there.
    /// </summary>
    private static IReadOnlyList<ChatThreadSummary> ReadChatsMetadata(ToolResult result)
    {
        if (result?.Metadata == null || !result.Metadata.TryGetValue(ManageChatsTool.ChatsMetadataKey, out var value) || value == null)
        {
            // A peer from before the list carried data: say nothing rather than guess from text.
            AutomatonDebug.Log("[MainWindowViewModel] ReadChatsMetadata: no chats in the result");
            return [];
        }

        var json = value is JsonElement element ? element.GetRawText() : JsonSerializer.Serialize(value);
        return JsonSerializer.Deserialize<List<ChatThreadSummary>>(json, ArchivedChatsJsonOptions) ?? [];
    }

    private static ArchivedChatItem ToArchivedChatItem(ChatThreadSummary chat, string? deviceId, string deviceName)
    {
        return new ArchivedChatItem
        {
            DeviceId = deviceId,
            DeviceName = deviceName,
            ThreadId = chat.ThreadId,
            Name = chat.Name,
            ProjectName = chat.ProjectName,
            ArchivedAt = chat.ArchivedAt ?? string.Empty
        };
    }
}
