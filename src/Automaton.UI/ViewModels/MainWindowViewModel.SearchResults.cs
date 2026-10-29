using System;
using System.Linq;
using Automaton.AI.Director;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.UI.Models;

namespace Automaton.UI.ViewModels;

/// <summary>
/// Opening what the Ctrl+Shift+F search found. The search dialog knows a conversation by its
/// stored row and, for a chat, by its thread and project on the device that owns it; this finds
/// that chat's node in the sidebar and selects it, which opens it exactly as a click there does
/// - here or, for a peer's chat, through the same remote conversation view.
/// </summary>
public partial class MainWindowViewModel
{
    /// <summary>The mesh, for the search dialog to ask other devices; null before it is wired.</summary>
    public RemoteSessionService? RemoteSessions => _remoteSessionService;

    /// <summary>
    /// Opens <paramref name="result"/>'s conversation in this window. Returns null when it
    /// opened, or a sentence saying why it could not, for the dialog to show.
    /// </summary>
    public string? OpenSearchResult(ConversationHitGroupViewModel result)
    {
        AutomatonDebug.Log($"[MainWindowViewModel] OpenSearchResult: Entry - session={result?.SessionId}, device={result?.DeviceName ?? "this"}, thread={result?.Chat?.ThreadId}, project={result?.Chat?.ProjectId}");

        if (result == null)
        {
            throw new ArgumentNullException(nameof(result));
        }

        var problem = result.IsRemote ? OpenPeerSearchResult(result) : OpenLocalSearchResult(result);
        AutomatonDebug.Log($"[MainWindowViewModel] OpenSearchResult: Exit - {(problem == null ? "opened" : problem)}");
        return problem;
    }

    private string? OpenLocalSearchResult(ConversationHitGroupViewModel result)
    {
        var chat = result.Chat;
        if (chat == null)
        {
            // The Director's conversation is not a chat in a project but has its own node.
            if (string.Equals(result.Summary?.StateId, DirectorConversationService.DirectorStateId, StringComparison.Ordinal)
                || string.Equals(result.SessionId, DirectorConversationService.DirectorStateId, StringComparison.Ordinal))
            {
                SelectMenuItem(_directorMenuItem, suppressNavigation: false);
                AutomatonDebug.Log("[MainWindowViewModel] OpenLocalSearchResult: opened the Director");
                return null;
            }

            return result.Summary?.IsArchived == true
                ? $"'{result.Title}' is what was left when a chat was cleared, so there is no chat to open. Its text is in the pane on the right."
                : $"'{result.Title}' is not a chat in the sidebar (a dream or a deleted chat), so there is nothing to open. Its text is in the pane on the right.";
        }

        if (chat.IsArchived)
        {
            return $"'{chat.Name}' is archived. Restore it from Archived chats to open it.";
        }

        var project = ProjectsViewModel?.Projects.FirstOrDefault(p => string.Equals(p.Id, chat.ProjectId, StringComparison.Ordinal));
        var thread = project?.Threads.FirstOrDefault(t => string.Equals(t.Id, chat.ThreadId, StringComparison.Ordinal));
        if (project == null || thread == null)
        {
            AutomatonDebug.LogWarning($"[MainWindowViewModel] OpenLocalSearchResult: thread {chat.ThreadId} in project {chat.ProjectId} is in the database but not in the tree");
            return $"'{chat.Name}' is not in the sidebar yet. Try again in a moment.";
        }

        var item = FindProjectThreadMenuItem(project, thread);
        if (item == null)
        {
            // The node can lag a change to the tree by one rebuild; bring it up to date and look again.
            RebuildProjectsMenu();
            item = FindProjectThreadMenuItem(project, thread);
        }

        if (item == null)
        {
            AutomatonDebug.LogWarning($"[MainWindowViewModel] OpenLocalSearchResult: no sidebar node for thread {thread.Id}");
            return $"Could not find '{thread.Name}' in the sidebar.";
        }

        SelectMenuItem(item, suppressNavigation: false);
        AutomatonDebug.Log($"[MainWindowViewModel] OpenLocalSearchResult: opened '{thread.Name}' in {project.Name}");
        return null;
    }

    private string? OpenPeerSearchResult(ConversationHitGroupViewModel result)
    {
        var deviceName = result.DeviceName ?? "the other device";
        var chat = result.Chat;
        if (chat == null)
        {
            return result.Summary == null
                ? $"{deviceName} runs an older Automaton that does not say which chat this is. Update it there to open its chats from search."
                : $"'{result.Title}' on {deviceName} is not a chat in its sidebar (the Director, a dream, or a cleared chat), so there is nothing to open. Its text is in the pane on the right.";
        }

        if (chat.IsArchived)
        {
            return $"'{chat.Name}' on {deviceName} is archived. Restore it from Archived chats to open it.";
        }

        var device = _remoteSessionService?.GetOtherDevices()
            .FirstOrDefault(d => string.Equals(d.DeviceId, result.DeviceId, StringComparison.Ordinal));
        if (device == null)
        {
            return $"{deviceName} is no longer connected.";
        }

        var item = FindRemoteThreadMenuItem(device, chat.ThreadId);
        if (item == null)
        {
            // The peer's tree has not reached us with this chat in it yet; ask for it now.
            AutomatonDebug.LogWarning($"[MainWindowViewModel] OpenPeerSearchResult: no sidebar node for thread {chat.ThreadId} on {device.DeviceName}; asking for its tree");
            _remoteSessionService?.SendGetTreeRequest(device.DeviceId, 0);
            return $"'{chat.Name}' is not in {device.DeviceName}'s part of the sidebar yet. Try again in a moment.";
        }

        SelectMenuItem(item, suppressNavigation: false);
        AutomatonDebug.Log($"[MainWindowViewModel] OpenPeerSearchResult: opened '{chat.Name}' on {device.DeviceName}");
        return null;
    }
}
