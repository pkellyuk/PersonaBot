using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using Automaton.Core.Services;
using Automaton.UI.Models;
using Automaton.UI.Surfaces;
using Microsoft.Extensions.DependencyInjection;

namespace Automaton.UI.ViewModels;

/// <summary>
/// Creating, renaming and deleting chats from the WebUI's tree.
/// </summary>
/// <remarks>
/// <para>
/// Each action resolves the browser's selection key to the same
/// <see cref="MenuItemModel"/> the desktop sidebar holds, then calls the method
/// the desktop's own context menu calls. Those methods already handle local and
/// remote threads - a remote one routes through <c>SendThreadAdd</c>,
/// <c>SendThreadRename</c> or <c>SendThreadRemove</c> to the owning device - so
/// the browser gets that for free rather than reimplementing it.
/// </para>
/// <para>
/// Deleting raises no prompt here. The browser confirms in its own window, for
/// the reason Clear does: someone acting from a phone must not need a dialog
/// answered on a desktop they are not sitting at.
/// </para>
/// </remarks>
public partial class MainWindowViewModel
{
    /// <inheritdoc />
    public WebUiNodeActions DescribeNodeActions(string key)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            return Dispatcher.UIThread.Invoke(() => DescribeNodeActions(key));
        }

        var item = FindNode(key);
        if (item is null)
        {
            return new WebUiNodeActions(string.Empty, false, false, false, 0);
        }

        bool isChat = item.Thread is not null || item.RemoteThreadId is not null;

        // A chat can have a new sibling created beside it, which is what makes
        // "New chat" useful from the chat you are already looking at.
        bool inProject = item.Project is not null || item.Device is not null;

        return new WebUiNodeActions(
            item.Label ?? string.Empty,
            CanCreateChat: inProject,
            CanRename: isChat,
            CanDelete: isChat,
            MessageCount: CountMessagesFor(item),
            CanInviteGuest: CanInviteGuest(item));
    }

    /// <summary>
    /// Messages a delete would destroy, for the browser's confirmation. Only
    /// known for the chat that happens to be loaded; a figure guessed for the
    /// others would be worse than none.
    /// </summary>
    private int CountMessagesFor(MenuItemModel item)
    {
        var session = _currentChatSession;
        if (session is null || !ReferenceEquals(SelectedMenuItem, item))
        {
            return 0;
        }

        return session.Context?.Messages?.Count ?? session.Messages.Count;
    }

    private MenuItemModel? FindNode(string key) =>
        string.IsNullOrWhiteSpace(key)
            ? null
            : FindMenuItemForSelection(key, viewType: null, projectId: null, threadId: null);

    /// <inheritdoc />
    public async Task<WebUiActionResult> CreateChatAsync(string key)
    {
        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var item = FindNode(key);
            if (item is null)
            {
                return WebUiActionResult.Failed("That item is no longer in the list.");
            }

            // A chat on another device is created by asking that device.
            if (item.Device is not null)
            {
                var remoteProjectId = ResolveRemoteProjectId(item);
                if (string.IsNullOrEmpty(remoteProjectId) || _serviceProvider is null)
                {
                    return WebUiActionResult.Failed("Could not work out which remote project to add to.");
                }

                _serviceProvider.GetRequiredService<RemoteSessionService>()
                    .SendThreadAdd(remoteProjectId, "New chat", targetDeviceId: item.Device.DeviceId);

                AutomatonDebug.Log($"[WebUi] asked {item.Device.DeviceName} for a new chat in {remoteProjectId}");
                return WebUiActionResult.Success();
            }

            if (item.Project is null || ProjectsViewModel is null)
            {
                return WebUiActionResult.Failed("That item is not inside a project.");
            }

            await ProjectsViewModel.SelectProjectAndAddThreadCommand.ExecuteAsync(item.Project);
            AutomatonDebug.Log($"[WebUi] created a chat in '{item.Project.Name}'");
            return WebUiActionResult.Success();
        });
    }

    /// <inheritdoc />
    public async Task<WebUiActionResult> RenameChatAsync(string key, string newName)
    {
        var trimmed = (newName ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return WebUiActionResult.Failed("A chat needs a name.");
        }

        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var item = FindNode(key);
            if (item is null)
            {
                return WebUiActionResult.Failed("That chat is no longer in the list.");
            }

            // The desktop's own rename, which knows how to reach a remote thread.
            await RenameThreadAsync(new RenameThreadDialogViewModel
            {
                MenuItem = item,
                ThreadName = trimmed,
            });

            AutomatonDebug.Log($"[WebUi] renamed a chat to '{trimmed}'");
            return WebUiActionResult.Success();
        });
    }

    /// <inheritdoc />
    public async Task<WebUiActionResult> DeleteChatAsync(string key)
    {
        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var item = FindNode(key);
            if (item is null)
            {
                return WebUiActionResult.Failed("That chat is no longer in the list.");
            }

            if (item.Thread is null && item.RemoteThreadId is null)
            {
                return WebUiActionResult.Failed("Only a chat can be deleted here.");
            }

            var label = item.Label;
            await DeleteThreadAsync(item);
            AutomatonDebug.Log($"[WebUi] deleted chat '{label}'");
            return WebUiActionResult.Success();
        });
    }

    /// <summary>
    /// The remote project a node belongs to - taken from the node itself when it
    /// carries one, otherwise from the chat beneath it, which is how a device or
    /// project row resolves.
    /// </summary>
    private string? ResolveRemoteProjectId(MenuItemModel item)
    {
        if (!string.IsNullOrEmpty(item.RemoteProjectId))
        {
            return item.RemoteProjectId;
        }

        if (item.Device is not null && !string.IsNullOrEmpty(item.RemoteThreadId))
        {
            return FindRemoteProjectId(item.Device.DeviceId, item.RemoteThreadId);
        }

        var child = item.Children.FirstOrDefault(c => !string.IsNullOrEmpty(c.RemoteProjectId));
        return child?.RemoteProjectId;
    }
}
