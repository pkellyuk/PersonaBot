using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.UI.Models;
using Automaton.UI.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Automaton.UI.ViewModels;

public partial class MainWindowViewModel
{
    // ============================================================================
    // REMOTE-INITIATED MUTATIONS (DB already updated; sync the in-memory model)
    // ============================================================================

    /// <summary>
    /// Handles a rename that arrived for a thread we own. The DB has already
    /// been updated by HandleThreadRename; we update Project.Threads in memory
    /// (and rebuild the menu so the tree label refreshes) so the next
    /// PersistAsync doesn't write the stale old name back over the DB.
    /// </summary>
    private void OnRemoteThreadRenamed(RemoteThreadRenamedEventInfo info)
    {
        AutomatonDebug.Log($"[MainWindowViewModel] OnRemoteThreadRenamed: Entry - projectId={info?.ProjectId}, threadId={info?.ThreadId}, newName={info?.NewName}");
        if (info == null || string.IsNullOrEmpty(info.ProjectId) || string.IsNullOrEmpty(info.ThreadId))
        {
            AutomatonDebug.Log("[MainWindowViewModel] OnRemoteThreadRenamed: Exit - invalid payload");
            return;
        }

        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (ProjectsViewModel == null)
            {
                AutomatonDebug.Log("[MainWindowViewModel] OnRemoteThreadRenamed: Exit - ProjectsViewModel null");
                return;
            }

            var project = ProjectsViewModel.Projects.FirstOrDefault(p => string.Equals(p.Id, info.ProjectId, StringComparison.Ordinal));
            if (project == null)
            {
                AutomatonDebug.Log($"[MainWindowViewModel] OnRemoteThreadRenamed: project not in memory, projectId={info.ProjectId} (likely a chat owned by a peer — nothing to sync locally)");
                return;
            }

            var thread = project.Threads.FirstOrDefault(t => string.Equals(t.Id, info.ThreadId, StringComparison.Ordinal));
            if (thread == null)
            {
                AutomatonDebug.Log($"[MainWindowViewModel] OnRemoteThreadRenamed: thread not in memory, threadId={info.ThreadId}");
                return;
            }

            AutomatonDebug.Log($"[MainWindowViewModel] OnRemoteThreadRenamed: applying rename '{thread.Name}' -> '{info.NewName}'");
            RebuildProjectsMenuOnce("remote rename", () =>
            {
                thread.Name = info.NewName;
                thread.LastModifiedAt = DateTime.UtcNow;
            });

            if (ReferenceEquals(_activeChatThread, thread))
            {
                ActiveThreadName = info.NewName;
            }
            AutomatonDebug.Log("[MainWindowViewModel] OnRemoteThreadRenamed: Exit");
        });
    }

    /// <summary>
    /// Handles a delete that arrived for a thread we own. The DB row is gone;
    /// remove it from Project.Threads so the tree reflects the deletion and a
    /// later PersistAsync does not resurrect the row.
    /// </summary>
    private void OnRemoteThreadRemoved(RemoteThreadRemovedEventInfo info)
    {
        AutomatonDebug.Log($"[MainWindowViewModel] OnRemoteThreadRemoved: Entry - projectId={info?.ProjectId}, threadId={info?.ThreadId}");
        if (info == null || string.IsNullOrEmpty(info.ProjectId) || string.IsNullOrEmpty(info.ThreadId))
        {
            AutomatonDebug.Log("[MainWindowViewModel] OnRemoteThreadRemoved: Exit - invalid payload");
            return;
        }

        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (ProjectsViewModel == null)
            {
                AutomatonDebug.Log("[MainWindowViewModel] OnRemoteThreadRemoved: Exit - ProjectsViewModel null");
                return;
            }

            var project = ProjectsViewModel.Projects.FirstOrDefault(p => string.Equals(p.Id, info.ProjectId, StringComparison.Ordinal));
            if (project == null)
            {
                AutomatonDebug.Log($"[MainWindowViewModel] OnRemoteThreadRemoved: project not in memory, projectId={info.ProjectId}");
                return;
            }

            var thread = project.Threads.FirstOrDefault(t => string.Equals(t.Id, info.ThreadId, StringComparison.Ordinal));
            if (thread == null)
            {
                AutomatonDebug.Log($"[MainWindowViewModel] OnRemoteThreadRemoved: thread not in memory, threadId={info.ThreadId}");
                return;
            }

            var wasActive = ReferenceEquals(_activeChatThread, thread);
            AutomatonDebug.Log($"[MainWindowViewModel] OnRemoteThreadRemoved: removing '{thread.Name}', wasActive={wasActive}");
            RebuildProjectsMenuOnce("remote remove", () =>
            {
                project.RemoveThread(thread);
                project.LastModifiedAt = DateTime.UtcNow;
            });

            if (wasActive)
            {
                SelectMenuItem(_welcomeMenuItem, suppressNavigation: true);
            }
            AutomatonDebug.Log("[MainWindowViewModel] OnRemoteThreadRemoved: Exit");
        });
    }

    /// <summary>
    /// Handles a chat we own being archived or restored by ChatThreadCommands - the
    /// manage_chats tool, run here or by a peer. The DB is already updated. An
    /// archived chat leaves Project.Threads the way a deleted one does, though its row
    /// stays (SaveProjectsAsync skips archived rows); a restored one is read back from
    /// the DB and put in again.
    /// </summary>
    private void OnThreadArchiveChanged(ThreadArchiveChangedEventInfo info)
    {
        AutomatonDebug.Log($"[MainWindowViewModel] OnThreadArchiveChanged: Entry - projectId={info?.ProjectId}, threadId={info?.ThreadId}, isArchived={info?.IsArchived}");
        if (info == null || string.IsNullOrEmpty(info.ProjectId) || string.IsNullOrEmpty(info.ThreadId))
        {
            AutomatonDebug.Log("[MainWindowViewModel] OnThreadArchiveChanged: Exit - invalid payload");
            return;
        }

        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (ProjectsViewModel == null)
            {
                AutomatonDebug.Log("[MainWindowViewModel] OnThreadArchiveChanged: Exit - ProjectsViewModel null");
                return;
            }

            var project = ProjectsViewModel.Projects.FirstOrDefault(p => string.Equals(p.Id, info.ProjectId, StringComparison.Ordinal));
            if (project == null)
            {
                AutomatonDebug.Log($"[MainWindowViewModel] OnThreadArchiveChanged: Exit - project not in memory, projectId={info.ProjectId}");
                return;
            }

            var existing = project.Threads.FirstOrDefault(t => string.Equals(t.Id, info.ThreadId, StringComparison.Ordinal));

            if (info.IsArchived)
            {
                if (existing == null)
                {
                    AutomatonDebug.Log($"[MainWindowViewModel] OnThreadArchiveChanged: Exit - archived thread was not in memory, threadId={info.ThreadId}");
                    return;
                }

                var wasActive = ReferenceEquals(_activeChatThread, existing);
                AutomatonDebug.Log($"[MainWindowViewModel] OnThreadArchiveChanged: hiding '{existing.Name}', wasActive={wasActive}");
                RebuildProjectsMenuOnce("archive", () => project.RemoveThread(existing));

                if (wasActive)
                {
                    SelectMenuItem(_welcomeMenuItem, suppressNavigation: true);
                }

                AutomatonDebug.Log("[MainWindowViewModel] OnThreadArchiveChanged: Exit - hidden");
                return;
            }

            if (existing != null)
            {
                AutomatonDebug.Log($"[MainWindowViewModel] OnThreadArchiveChanged: Exit - restored thread already in memory, threadId={info.ThreadId}");
                return;
            }

            var restored = ProjectsViewModel.ReadThreadFromDatabase(info.ThreadId);
            if (restored == null)
            {
                AutomatonDebug.LogWarning($"[MainWindowViewModel] OnThreadArchiveChanged: Exit - restored thread {info.ThreadId} could not be read back");
                return;
            }

            // Back in its old place: the tree is newest first and a restore leaves
            // LastModifiedAt as it was when the chat was archived.
            var index = 0;
            while (index < project.Threads.Count && project.Threads[index].LastModifiedAt >= restored.LastModifiedAt)
            {
                index++;
            }

            RebuildProjectsMenuOnce("restore", () => project.Threads.Insert(index, restored));
            AutomatonDebug.Log($"[MainWindowViewModel] OnThreadArchiveChanged: Exit - restored '{restored.Name}' at position {index}");
        });
    }

    // ============================================================================
    // THREAD CONTEXT MENU COMMANDS
    // ============================================================================

        /// <summary>
        /// Shows the rename dialog for a thread and renames it if confirmed
        /// </summary>
        private async Task RenameThreadAsync(RenameThreadDialogViewModel? dialogViewModel)
        {
            if (dialogViewModel == null || string.IsNullOrWhiteSpace(dialogViewModel.ThreadName))
            {
                return;
            }

            var menuItem = dialogViewModel.MenuItem;
            if (menuItem == null)
            {
                return;
            }

            var newName = dialogViewModel.ThreadName.Trim();
            AutomatonDebug.Log($"[MainWindowViewModel] RenameThreadAsync: viewType={menuItem.ViewType}, hasThread={menuItem.Thread != null}, hasRemoteThreadId={menuItem.RemoteThreadId != null}, remoteThreadId={menuItem.RemoteThreadId}");

            // Handle remote threads
            if (menuItem.ViewType == "RemoteConversation" && !string.IsNullOrEmpty(menuItem.RemoteThreadId))
            {
                if (_serviceProvider == null || menuItem.Device == null)
                {
                    AutomatonDebug.LogWarning($"[MainWindowViewModel] RenameThreadAsync: remote thread rename failed - serviceProvider={_serviceProvider != null}, device={menuItem.Device != null}");
                    return;
                }

                var remoteSessionService = _serviceProvider.GetRequiredService<RemoteSessionService>();
                // For remote threads, we need to find the project ID from the cached remote data
                var projectId = FindRemoteProjectId(menuItem.Device.DeviceId, menuItem.RemoteThreadId);
                if (!string.IsNullOrEmpty(projectId))
                {
                    AutomatonDebug.Log($"[MainWindowViewModel] RenameThreadAsync: sending rename to remote device {menuItem.Device.DeviceId}, projectId={projectId}, threadId={menuItem.RemoteThreadId}, newName={newName}");
                    remoteSessionService.SendThreadRename(projectId, menuItem.RemoteThreadId, newName, targetDeviceId: menuItem.Device.DeviceId);
                    // Update the menu item label locally (optimistic - remote may fail if thread was deleted)
                    menuItem.Label = newName;
                    AutomatonDebug.Log($"[MainWindowViewModel] Renamed remote thread to: {newName}");
                }
                else
                {
                    AutomatonDebug.LogWarning($"[MainWindowViewModel] RenameThreadAsync: could not find project ID for remote thread {menuItem.RemoteThreadId} - thread may have been deleted on remote device");
                }
                return;
            }

            // Handle local threads
            if (menuItem.Thread == null || menuItem.Project == null)
            {
                return;
            }

            var thread = menuItem.Thread;
            var project = menuItem.Project;

            // Update the thread name
            thread.Name = newName;
            thread.LastModifiedAt = DateTime.UtcNow;
            project.LastModifiedAt = DateTime.UtcNow;

            // Update the menu item label to reflect the new name
            menuItem.Label = thread.Name;

            // Persist changes
            if (ProjectsViewModel != null)
            {
                await ProjectsViewModel.PersistAsync();
            }

            // Broadcast rename to remote devices
            if (_serviceProvider != null)
            {
                var remoteSessionService = _serviceProvider.GetRequiredService<RemoteSessionService>();
                remoteSessionService.SendThreadRename(project.Id, thread.Id, thread.Name);
            }

            AutomatonDebug.Log($"[MainWindowViewModel] Renamed thread to: {thread.Name}");
        }

        /// <summary>
        /// Finds the project ID for a remote thread by looking at cached remote data
        /// </summary>
        private string? FindRemoteProjectId(string deviceId, string threadId)
        {
            AutomatonDebug.Log($"[MainWindowViewModel] FindRemoteProjectId: deviceId={deviceId}, threadId={threadId}, cacheKeys=[{string.Join(", ", _remoteDeviceThreads.Keys)}]");
            if (_remoteDeviceThreads.TryGetValue(deviceId, out var threads))
            {
                AutomatonDebug.Log($"[MainWindowViewModel] FindRemoteProjectId: found {threads.Count} threads for device {deviceId}");
                var thread = threads.FirstOrDefault(t => string.Equals(t.Id, threadId, StringComparison.Ordinal));
                if (thread != null)
                {
                    AutomatonDebug.Log($"[MainWindowViewModel] FindRemoteProjectId: found thread, projectId={thread.ProjectId}");
                    return thread.ProjectId;
                }
                AutomatonDebug.Log($"[MainWindowViewModel] FindRemoteProjectId: thread {threadId} not found in cache, available=[{string.Join(", ", threads.Select(t => t.Id))}]");
            }
            else
            {
                AutomatonDebug.Log($"[MainWindowViewModel] FindRemoteProjectId: device {deviceId} not found in cache");
            }
            return null;
        }

        /// <summary>
        /// Clones a chat thread (local-only). The source ConversationState row and all
        /// ConversationMessages rows are duplicated under the new thread's stateId
        /// (StateFilePath). Identity-bearing fields (SessionId, MessageId, Revision,
        /// DisplayName, timestamps, processing flags) are rewritten on the clone.
        /// Remote propagation is intentionally not performed: the existing ThreadClone
        /// protocol message generates a divergent GUID on each receiver and carries no
        /// state payload, which would silently produce empty, ID-inconsistent clones.
        /// </summary>
        private async Task CloneThreadAsync(MenuItemModel? menuItem)
        {
            AutomatonDebug.Log($"[MainWindowViewModel] CloneThreadAsync: entry, menuItem='{menuItem?.Label ?? "null"}'");

            if (menuItem == null)
            {
                AutomatonDebug.Log("[MainWindowViewModel] CloneThreadAsync: exit, menuItem is null");
                return;
            }

            if (menuItem.Thread == null || menuItem.Project == null)
            {
                AutomatonDebug.Log("[MainWindowViewModel] CloneThreadAsync: exit, Thread or Project is null (not a local thread node)");
                return;
            }

            var sourceThread = menuItem.Thread;
            var project = menuItem.Project;
            var newThreadId = Guid.NewGuid().ToString();
            var newStateFilePath = System.IO.Path.Combine("projects", project.Id, $"{newThreadId}.json");
            var newName = $"{sourceThread.Name} - copy";

            AutomatonDebug.Log($"[MainWindowViewModel] CloneThreadAsync: sourceId={sourceThread.Id}, newId={newThreadId}, newName='{newName}', stateId={newStateFilePath}, automation={sourceThread.IsAutomationEnabled}");

            var newThread = new ChatThread
            {
                Id = newThreadId,
                Name = newName,
                CreatedAt = DateTime.UtcNow,
                LastModifiedAt = DateTime.UtcNow,
                StateFilePath = newStateFilePath,
                IsAutomationEnabled = sourceThread.IsAutomationEnabled,
                IsDreamEnabled = sourceThread.IsDreamEnabled
            };

            // Clone the ConversationState row + ConversationMessages rows in SQLite.
            // The stateId used as the row primary key is the StateFilePath string
            // (e.g. "projects/{projectId}/{threadId}.json"). The on-disk JSON file
            // is not the source of truth — runtime reads come from the DB.
            var sourceStateId = sourceThread.StateFilePath ?? string.Empty;
            var newStateId = newStateFilePath;

            if (string.IsNullOrEmpty(sourceStateId))
            {
                AutomatonDebug.Log("[MainWindowViewModel] CloneThreadAsync: source StateFilePath is empty, cloning metadata only");
            }
            else
            {
                try
                {
                    await Task.Run(() =>
                    {
                        var db = ConfigDatabase.Instance;
                        var sourceRow = db.Query(
                            "SELECT State FROM ConversationState WHERE Id = @Id LIMIT 1",
                            new Microsoft.Data.Sqlite.SqliteParameter("@Id", sourceStateId))
                            .FirstOrDefault();

                        if (sourceRow == null)
                        {
                            AutomatonDebug.Log($"[MainWindowViewModel] CloneThreadAsync: no ConversationState row for sourceStateId={sourceStateId}, cloning metadata only");
                            return;
                        }

                        // Rewrite identity-bearing fields inside the State JSON column.
                        var stateJson = sourceRow["State"] as string ?? "{}";
                        var jsonOptions = new JsonSerializerOptions
                        {
                            WriteIndented = false,
                            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
                        };
                        var state = JsonSerializer.Deserialize<ConversationState>(stateJson, jsonOptions)
                            ?? throw new InvalidOperationException($"Failed to deserialize ConversationState for sourceStateId={sourceStateId}");

                        var newSessionId = Guid.NewGuid().ToString();
                        state.SessionId = newSessionId;
                        state.MessageId = Guid.NewGuid().ToString();
                        state.DisplayName = newName;
                        state.Revision = 0;
                        state.LastSavedAt = DateTimeOffset.UtcNow;
                        state.IsProcessing = false;
                        state.StatusText = null;
                        var newStateJson = JsonSerializer.Serialize(state, jsonOptions);
                        var nowIso = DateTime.UtcNow.ToString("O");

                        // INSERT ... SELECT preserves project/agent/dir/worktree/settings columns
                        // from the source row while overriding identity, state JSON, revision, and timestamps.
                        var inserted = db.Execute(@"
                            INSERT INTO ConversationState (
                                Id, ProjectId, ThreadId, State, SessionId, Agent, Directory, Worktree,
                                UseRolesEnabled, ShowThinkingEnabled, ShowToolCallsEnabled,
                                CollapseThinkingEnabled, CollapseToolCallsEnabled,
                                SelectedProviderKey, SelectedModelId, ReasoningEffort, Verbosity, CompressionSettings,
                                Revision, CreatedAt, UpdatedAt)
                            SELECT @NewId, ProjectId, @NewSessionId, @NewState, @NewSessionId, Agent, Directory, Worktree,
                                UseRolesEnabled, ShowThinkingEnabled, ShowToolCallsEnabled,
                                CollapseThinkingEnabled, CollapseToolCallsEnabled,
                                SelectedProviderKey, SelectedModelId, ReasoningEffort, Verbosity, CompressionSettings,
                                0, @CreatedAt, @UpdatedAt
                            FROM ConversationState WHERE Id = @SourceId",
                            new Microsoft.Data.Sqlite.SqliteParameter("@NewId", newStateId),
                            new Microsoft.Data.Sqlite.SqliteParameter("@NewSessionId", newSessionId),
                            new Microsoft.Data.Sqlite.SqliteParameter("@NewState", newStateJson),
                            new Microsoft.Data.Sqlite.SqliteParameter("@CreatedAt", nowIso),
                            new Microsoft.Data.Sqlite.SqliteParameter("@UpdatedAt", nowIso),
                            new Microsoft.Data.Sqlite.SqliteParameter("@SourceId", sourceStateId));

                        AutomatonDebug.Log($"[MainWindowViewModel] CloneThreadAsync: inserted {inserted} ConversationState row(s) for newStateId={newStateId}");

                        // Copy messages: new PK Id per row, retarget StateId. MessageId is preserved
                        // (unique index is on (StateId, MessageId) so cross-state duplicates are fine).
                        var messagesCopied = db.Execute(@"
                            INSERT INTO ConversationMessages (Id, StateId, MessageIndex, MessageId, Role, Content, Parts, CreatedAt)
                            SELECT lower(hex(randomblob(16))), @NewStateId, MessageIndex, MessageId, Role, Content, Parts, CreatedAt
                            FROM ConversationMessages WHERE StateId = @SourceStateId",
                            new Microsoft.Data.Sqlite.SqliteParameter("@NewStateId", newStateId),
                            new Microsoft.Data.Sqlite.SqliteParameter("@SourceStateId", sourceStateId));

                        AutomatonDebug.Log($"[MainWindowViewModel] CloneThreadAsync: copied {messagesCopied} ConversationMessages row(s) for newStateId={newStateId}");
                    });
                }
                catch (Exception ex)
                {
                    AutomatonDebug.LogError($"[MainWindowViewModel] CloneThreadAsync: DB clone failed from sourceStateId={sourceStateId} to newStateId={newStateId}: {ex.Message}");
                    try
                    {
                        var db = ConfigDatabase.Instance;
                        db.Execute(
                            "DELETE FROM ConversationMessages WHERE StateId = @Id",
                            new Microsoft.Data.Sqlite.SqliteParameter("@Id", newStateId));
                        db.Execute(
                            "DELETE FROM ConversationState WHERE Id = @Id",
                            new Microsoft.Data.Sqlite.SqliteParameter("@Id", newStateId));
                        AutomatonDebug.Log($"[MainWindowViewModel] CloneThreadAsync: cleaned up partial DB rows for newStateId={newStateId}");
                    }
                    catch (Exception cleanupEx)
                    {
                        AutomatonDebug.LogWarning($"[MainWindowViewModel] CloneThreadAsync: cleanup of partial DB rows failed: {cleanupEx.Message}");
                    }
                    AutomatonDebug.Log("[MainWindowViewModel] CloneThreadAsync: exit, clone aborted due to DB clone failure");
                    return;
                }
            }

            // Commit in-memory changes. Roll back if persistence fails so the tree doesn't show a phantom thread.
            project.Threads.Add(newThread);
            var previousActiveThread = project.ActiveThread;
            project.ActiveThread = newThread;
            project.LastModifiedAt = DateTime.UtcNow;

            if (ProjectsViewModel != null)
            {
                try
                {
                    await ProjectsViewModel.PersistAsync();
                    AutomatonDebug.Log("[MainWindowViewModel] CloneThreadAsync: persisted project after clone");
                }
                catch (Exception ex)
                {
                    AutomatonDebug.LogError($"[MainWindowViewModel] CloneThreadAsync: persist failed, rolling back in-memory clone: {ex.Message}");
                    project.Threads.Remove(newThread);
                    if (ReferenceEquals(project.ActiveThread, newThread))
                    {
                        project.ActiveThread = previousActiveThread;
                    }
                    AutomatonDebug.Log("[MainWindowViewModel] CloneThreadAsync: exit, persist failed");
                    return;
                }
            }

            await SwitchToProjectThreadAsync(project, newThread);
            AutomatonDebug.Log($"[MainWindowViewModel] CloneThreadAsync: exit, switched to cloned thread id={newThread.Id}");
        }

        /// <summary>
        /// Deletes a chat thread
        /// </summary>
        private async Task DeleteThreadAsync(MenuItemModel? menuItem)
        {
            if (menuItem == null)
            {
                return;
            }

            // Handle remote threads
            if (menuItem.ViewType == "RemoteConversation" && !string.IsNullOrEmpty(menuItem.RemoteThreadId))
            {
                if (_serviceProvider == null || menuItem.Device == null)
                {
                    return;
                }

                var remoteSessionService = _serviceProvider.GetRequiredService<RemoteSessionService>();
                var projectId = FindRemoteProjectId(menuItem.Device.DeviceId, menuItem.RemoteThreadId);
                if (!string.IsNullOrEmpty(projectId))
                {
                    remoteSessionService.SendThreadRemove(projectId, menuItem.RemoteThreadId, targetDeviceId: menuItem.Device.DeviceId);
                    AutomatonDebug.Log($"[MainWindowViewModel] Deleted remote thread: {menuItem.Label}");
                }
                return;
            }

            // Handle local threads
            if (menuItem.Thread == null || menuItem.Project == null)
            {
                return;
            }

            var thread = menuItem.Thread;
            var project = menuItem.Project;
            var threadName = thread.Name;
            var wasSelected = ReferenceEquals(SelectedMenuItem?.Thread, thread);

            AutomatonDebug.Log($"[DeleteThreadAsync] Entry: thread={threadName}, threadId={thread.Id}, project={project.Name}, projectId={project.Id}, wasSelected={wasSelected}, project.Threads.Count={project.Threads.Count}");

            // If this is the currently active thread, switch away first
            if (_activeChatThread == thread)
            {
                await SwitchToWelcomeAsync();
            }

            // Archive the conversation state before removing the thread metadata so
            // chat content is preserved in the DB (under a fresh archive GUID) and
            // remains searchable via remember/FTS. The Thread row itself still gets
            // deleted further down via ProjectsViewModel.PersistAsync.
            if (!string.IsNullOrWhiteSpace(thread.StateFilePath))
            {
                try
                {
                    var archivePersistence = new Core.Services.ConversationPersistenceService(thread.StateFilePath, project.FolderPath);
                    var archivedId = archivePersistence.ArchiveAndClearState("thread_deleted");
                    AutomatonDebug.Log($"[DeleteThreadAsync] Archived state for thread {thread.Id} as {archivedId}");
                }
                catch (Exception ex)
                {
                    AutomatonDebug.LogError($"[DeleteThreadAsync] Archive failed for thread {thread.Id}: {ex.Message}");
                }
            }

            // Remove the thread from the project
            project.RemoveThread(thread);
            AutomatonDebug.Log($"[DeleteThreadAsync] After RemoveThread: project.Threads.Count={project.Threads.Count}, remaining threads: [{string.Join(", ", project.Threads.Select(t => t.Id))}]");

            // Drop this thread's up-arrow input history (memory + DB). The conversation
            // state itself is archived above; the input history is composer state and
            // has no business outliving the thread.
            DiscardInputHistory(GetProjectSessionKey(project, thread));

            project.LastModifiedAt = DateTime.UtcNow;

            // Delete the thread state file
            if (!string.IsNullOrEmpty(thread.StateFilePath))
            {
                var statePath = System.IO.Path.Combine(_workingDirectory, ".automaton", thread.StateFilePath);
                if (System.IO.File.Exists(statePath))
                {
                    await Task.Run(() => System.IO.File.Delete(statePath));
                    AutomatonDebug.Log($"[MainWindowViewModel] Deleted thread state file: {statePath}");
                }
            }

            // Persist changes
            if (ProjectsViewModel != null)
            {
                await ProjectsViewModel.PersistAsync();
            }

            // Rebuild the projects menu to reflect the deleted thread
            AutomatonDebug.Log($"[DeleteThreadAsync] About to call RebuildProjectsMenu, ProjectsViewModel.Projects.Count={ProjectsViewModel?.Projects.Count ?? -1}");
            RebuildProjectsMenu();
            AutomatonDebug.Log($"[DeleteThreadAsync] After RebuildProjectsMenu: MenuItems.Count={MenuItems.Count}, _projectsMenuItem.Children.Count={_projectsMenuItem.Children.Count}");

            // If the deleted thread was selected, switch to Welcome
            if (wasSelected || ReferenceEquals(SelectedMenuItem?.Thread, thread))
            {
                SelectMenuItem(_welcomeMenuItem, suppressNavigation: true);
            }

            // Broadcast delete to remote devices
            if (_serviceProvider != null)
            {
                var remoteSessionService = _serviceProvider.GetRequiredService<RemoteSessionService>();
                remoteSessionService.SendThreadRemove(project.Id, thread.Id);
            }

            AutomatonDebug.Log($"[MainWindowViewModel] Deleted thread: {threadName}");
        }

        private async Task SwitchToRemoteConversationAsync(ConnectedDeviceInfo device, string threadId, string threadLabel)
        {
            if (_currentChatSession != null && !_currentChatSession.IsRemoteConversation)
            {
                await SaveConversationStateAsync(_currentChatSession, updateMetadata: false);
            }

            _activeProject = null;
            _activeChatThread = null;
            IsProjectThreadActive = false;
            SetActiveThreadAutomationToggle(false);
            SetActiveThreadDreamToggle(false);

            var sessionKey = GetRemoteConversationSessionKey(device, threadId);
            var session = GetOrCreateSession(sessionKey, _workingDirectory, $"remote-{device.DeviceId}-{threadId}.json");
            session.IsRemoteConversation = true;
            session.RemoteDevice = device;
            session.RemoteThreadId = threadId;
            session.RemoteThreadLabel = threadLabel;

            SetCurrentSession(session);

            ActiveProjectName = device.DeviceName;
            ActiveThreadName = threadLabel;
            ActiveConversationPath = session.RemoteDirectory ?? $"Remote via {device.DeviceName}";
            UpdateSessionStatus(session, $"Remote conversation: {device.DeviceName} / {threadLabel}", session.IsProcessing);
            ContextUsage = "Remote conversation";
            session.ContextUsage = ContextUsage;

            var forceReload = session.Messages.Count == 0 || !session.IsLoaded;
            if (forceReload)
            {
                await LoadConversationTranscriptAsync(session, threadLabel, forceRefresh: forceReload);
            }
            else
            {
                await LoadConversationTranscriptAsync(
                    session,
                    threadLabel,
                    forceRefresh: true,
                    suppressLoadingDialog: true,
                    preserveVisibleMessages: true);
            }
        }

        private void SetRemotePagingState(ChatSessionState session, int loadedCount, int totalCount, bool hasMore)
        {
            totalCount = Math.Max(0, totalCount);
            loadedCount = Math.Clamp(loadedCount, 0, totalCount);

            session.RemoteTotalMessageCount = totalCount;
            session.RemoteLoadedCount = loadedCount;
            session.HasOlderMessages = hasMore && loadedCount < totalCount;
            session.OlderMessageDisplayText = session.HasOlderMessages
                ? $"⬆ Showing latest {loadedCount} of {totalCount} — tap to load {OlderMessagesBatchSize} more"
                : null;

            NotifyRemotePagingStateChangedIfCurrent(session);
        }

        private void ResetRemotePagingState(ChatSessionState session)
        {
            session.RemoteTotalMessageCount = 0;
            session.RemoteLoadedCount = 0;
            session.HasOlderMessages = false;
            session.OlderMessageDisplayText = null;

            NotifyRemotePagingStateChangedIfCurrent(session);
        }

        private void ResetConversationScrollState(ChatSessionState session)
        {
            session.ScrollOffsetY = 0;
            session.IsAtBottom = true;
            session.ShowScrollArrow = false;
            session.ShowScrollUpArrow = false;

            if (!ReferenceEquals(session, _currentChatSession))
            {
                return;
            }

            IsAtBottom = true;
            ShowScrollArrow = false;
            ShowScrollUpArrow = false;
            OnPropertyChanged(nameof(CurrentSessionScrollOffsetY));
        }

        private void NotifyRemotePagingStateChangedIfCurrent(ChatSessionState session)
        {
            if (!ReferenceEquals(session, _currentChatSession))
            {
                return;
            }

            OnPropertyChanged(nameof(HasOlderMessages));
            OnPropertyChanged(nameof(OlderMessageDisplayText));
        }

        private async Task<bool> LoadConversationTranscriptAsync(
            ChatSessionState session,
            string threadLabel,
            bool silent = false,
            bool forceRefresh = false,
            bool suppressLoadingDialog = false,
            bool preserveVisibleMessages = false,
            long minimumRevision = 0)
        {
            if (_serviceProvider == null)
            {
                return false;
            }

            if (!forceRefresh && session.IsLoaded)
            {
                return true;
            }

            var remoteSessionService = _serviceProvider.GetRequiredService<RemoteSessionService>();
            var target = GetConversationRoute(session);
            var loadGeneration = session.BeginTranscriptLoad();
            AutomatonDebug.Log($"[REMOTECHAT] LoadConversationTranscriptAsync: Entry - load #{loadGeneration}, sessionKey={session.Key}, device={target.DeviceName}, silent={silent}, forceRefresh={forceRefresh}, preserveVisible={preserveVisibleMessages}, minimumRevision={minimumRevision}");
            if (!silent)
            {
                UpdateSessionStatus(session, $"Loading conversation from {target.DeviceName}...", true);
            }

            try
            {
                using var cancellationTokenSource = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                var maxMessages = preserveVisibleMessages && session.RemoteLoadedCount > 0
                    ? Math.Max(DefaultMaxMessagesOnLoad, session.RemoteLoadedCount + OlderMessagesBatchSize)
                    : DefaultMaxMessagesOnLoad;

                var result = await remoteSessionService.QueryAsync(
                    target.DeviceId,
                    target.DeviceName,
                    new SessionInputBody
                    {
                        Kind = SessionInputBody.KindConversationGet,
                        StateId = GetConversationStateId(session),
                        DisplayName = threadLabel,
                        MaxMessages = maxMessages
                    },
                    recordInSession: false,
                    cancellationToken: cancellationTokenSource.Token);

                if (!result.Success)
                {
                    await ReportTranscriptLoadFailureAsync(session, loadGeneration, silent, result.Output);
                    return false;
                }

                var transcript = await Task.Run(() => JsonSerializer.Deserialize<RemoteConversationTranscript>(result.Output));
                if (transcript == null)
                {
                    await ReportTranscriptLoadFailureAsync(session, loadGeneration, silent, "Remote conversation payload was empty.");
                    return false;
                }

                if (!IsRemoteConversationTranscriptCurrent(session, transcript, minimumRevision))
                {
                    AutomatonDebug.Log($"[REMOTECHAT] LoadConversationTranscriptAsync: Ignoring stale transcript revision={transcript.Revision}, minimumRevision={minimumRevision}");
                    return false;
                }

                var totalCount = transcript.TotalMessageCount ?? transcript.Messages.Count;
                var showLoadingDialog = !suppressLoadingDialog && transcript.Messages.Count >= LargeConversationLoadMessageThreshold;
                if (showLoadingDialog)
                {
                    int? firstIndex = transcript.HasMore ? (totalCount - transcript.Messages.Count + 1) : 1;
                    await BeginConversationLoadingNotificationAsync(
                        threadLabel,
                        messageCount: transcript.Messages.Count,
                        totalMessageCount: totalCount,
                        firstMessageIndex: firstIndex);
                    await Task.Delay(75);
                }

                try
                {
                    await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        ApplyRemoteTranscriptToSession(session, transcript, threadLabel, preserveVisibleMessages);
                    });
                }
                finally
                {
                    if (showLoadingDialog)
                    {
                        CloseCompactionNotification();
                    }
                }

                session.IsLoaded = true;
                session.MarkTranscriptLoadSucceeded(loadGeneration);
                AutomatonDebug.Log($"[REMOTECHAT] LoadConversationTranscriptAsync: Exit - load #{loadGeneration} applied {transcript.Messages.Count} message(s), revision={transcript.Revision}, sessionKey={session.Key}");
                if (!silent)
                {
                    // Prefer the live busy cache over the transcript's persisted status
                    // (which is a stale snapshot). Falls back to idle status if no cache entry.
                    UpdateRemoteSessionStatusFromCache(session, $"Chatting with {target.DeviceName}");
                }
                return true;
            }
            catch (OperationCanceledException)
            {
                await ReportTranscriptLoadFailureAsync(session, loadGeneration, silent, "Timed out loading conversation.");
                return false;
            }
            catch (Exception ex)
            {
                await ReportTranscriptLoadFailureAsync(session, loadGeneration, silent, $"Failed to load conversation: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Shows a failed transcript load as the chat's only message - unless the failure is stale:
        /// a newer load has shown the chat, a turn is streaming into it, or it was a background
        /// refresh. Replacing the messages then deleted a live conversation from view, and setting
        /// the status cleared the busy flag in the middle of the turn.
        /// </summary>
        private async Task ReportTranscriptLoadFailureAsync(ChatSessionState session, long loadGeneration, bool silent, string message)
        {
            if (session == null)
            {
                throw new ArgumentNullException(nameof(session));
            }

            var staleReason = session.WhyTranscriptLoadFailureIsStale(loadGeneration, silent);
            if (staleReason != null)
            {
                AutomatonDebug.LogWarning($"[REMOTECHAT] LoadConversationTranscriptAsync: Exit - load #{loadGeneration} failed ('{message}'); not shown because {staleReason} (sessionKey={session.Key}, visible={session.Messages.Count})");
                return;
            }

            AutomatonDebug.LogWarning($"[REMOTECHAT] LoadConversationTranscriptAsync: Exit - load #{loadGeneration} failed ('{message}'); replacing {session.Messages.Count} visible message(s) with the error (sessionKey={session.Key})");
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                session.Messages.ReplaceAll([ChatMessage.ErrorMessage(message, isLocalOnly: false)]);
            });
            UpdateSessionStatus(session, message, false);
        }

        private async Task LoadOlderMessagesAsync()
        {
            var session = _currentChatSession;
            if (session == null || !session.HasOlderMessages || _serviceProvider == null)
            {
                return;
            }

            var threadLabel = ActiveThreadName;
            UpdateSessionStatus(session, "Loading older messages...", true);

            try
            {
                using var cancellationTokenSource = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                var target = GetConversationRoute(session);
                var totalCount = session.RemoteTotalMessageCount;
                var currentLoaded = session.RemoteLoadedCount;

                // Compute next batch: load another batch of messages, or all remaining if this is the last batch
                var nextBatchSize = currentLoaded + OlderMessagesBatchSize;
                int? maxMessages = nextBatchSize >= totalCount ? null : nextBatchSize;

                // Show loading notification with range info
                var firstIndex = totalCount - currentLoaded - OlderMessagesBatchSize + 1;
                if (firstIndex < 1) firstIndex = 1;
                var loadingCount = maxMessages.HasValue ? OlderMessagesBatchSize : (totalCount - currentLoaded);
                await BeginConversationLoadingNotificationAsync(
                    threadLabel,
                    messageCount: loadingCount,
                    totalMessageCount: totalCount,
                    firstMessageIndex: firstIndex);
                await Task.Delay(75);

                try
                {
                    var remoteSessionService = _serviceProvider.GetRequiredService<RemoteSessionService>();
                    var result = await remoteSessionService.QueryAsync(
                        target.DeviceId,
                        target.DeviceName,
                        new SessionInputBody
                        {
                            Kind = SessionInputBody.KindConversationGet,
                            StateId = GetConversationStateId(session),
                            DisplayName = threadLabel,
                            MaxMessages = maxMessages
                        },
                        recordInSession: false,
                        cancellationToken: cancellationTokenSource.Token);

                    if (!result.Success)
                    {
                        UpdateSessionStatus(session, $"Failed to load older messages: {result.Output}", false);
                        return;
                    }

                    var transcript = await Task.Run(() => JsonSerializer.Deserialize<RemoteConversationTranscript>(result.Output));
                    if (transcript == null)
                    {
                        UpdateSessionStatus(session, "Failed to load older messages: empty response", false);
                        return;
                    }

                    await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        ApplyRemoteTranscriptToSession(session, transcript, threadLabel);
                    });

                    session.IsLoaded = true;
                    UpdateRemoteSessionStatusFromCache(session, $"Chatting with {target.DeviceName}");
                }
                finally
                {
                    CloseCompactionNotification();
                }
            }
            catch (Exception ex)
            {
                UpdateSessionStatus(session, $"Failed to load older messages: {ex.Message}", false);
            }
        }

        private sealed class RemoteSendStreamingState
        {
            public ChatMessage? StreamingMessage;
            public readonly StringBuilder BufferedAssistantText = new();

            /// <summary>Set once the first provider retry of this turn has been shown in the chat.</summary>
            public bool ProviderRetryShown;
        }

        /// <param name="runRolesNow">
        /// Set for "Run roles now": no message is sent; the host runs these roles (all, when
        /// empty) against the chat as it stands and the assistant answers them.
        /// </param>
        private async Task SendProtocolConversationMessageAsync(ChatSessionState session, string? queuedUserMessage = null, IReadOnlyList<string>? runRolesNow = null)
        {
            AutomatonDebug.Log($"[SendProtocolConversationMessageAsync] Entry, session={session?.Key ?? "<null>"}, queued={queuedUserMessage != null}, runRolesNow={(runRolesNow == null ? "no" : runRolesNow.Count == 0 ? "all" : string.Join(",", runRolesNow))}");

            if (session == null || _serviceProvider == null)
            {
                AutomatonDebug.Log("[SendProtocolConversationMessageAsync] Exit early: session or serviceProvider null");
                return;
            }

            // A suggestion still generating would hold the model's slot ahead of this turn.
            CancelReplySuggestion(session, "a message is being sent");

            string userMessage;
            List<ChatAttachmentViewModel> attachments;
            if (runRolesNow != null)
            {
                if (session.IsProcessing)
                {
                    AutomatonDebug.LogWarning($"[SendProtocolConversationMessageAsync] Exit early: roles not run, the chat is busy (session={session.Key})");
                    session.Messages.Add(ChatMessage.SystemMessage("The roles were not run: this chat is still working. Run them when it has finished."));
                    ScrollIfActive(session);
                    return;
                }

                userMessage = string.Empty;
                attachments = [];
                session.Messages.Add(ChatMessage.SystemMessage(runRolesNow.Count == 0
                    ? "Running every enabled role on this chat..."
                    : $"Running {string.Join(", ", runRolesNow)} on this chat..."));
                ScrollIfActive(session);
            }
            else if (!TryAcceptOutgoingUserMessage(session, queuedUserMessage, out userMessage, out attachments))
            {
                AutomatonDebug.Log("[SendProtocolConversationMessageAsync] Exit early: input not accepted (queued/empty/processing)");
                return;
            }

            var target = GetConversationRoute(session);
            BeginRemoteSendUiState(session, target);

            var turnSucceeded = false;
            CancellationTokenSource? cancellationTokenSource = null;

            // Hoisted out of the retry loop so the cancellation handler can still reach the
            // last attempt's buffered text; each attempt replaces it with a fresh one.
            RemoteSendStreamingState? state = null;
            try
            {
                var remoteSessionService = _serviceProvider.GetRequiredService<RemoteSessionService>();
                var inputBody = BuildSendStreamingInputBody(session, userMessage, attachments);
                inputBody.RunRoles = runRolesNow?.ToList();
                var retryDelay = TimeSpan.FromSeconds(2);
                var attempt = 0;

                while (true)
                {
                    attempt++;
                    cancellationTokenSource?.Dispose();
                    cancellationTokenSource = StartRemoteSendAttempt(session, attempt);

                    state = new RemoteSendStreamingState();
                    var attemptOutcome = await RunRemoteSendAttemptAsync(
                        remoteSessionService, session, target, inputBody, state, cancellationTokenSource);

                    if (attemptOutcome == RemoteSendOutcome.Success)
                    {
                        AutomatonDebug.Log($"[SendProtocolConversationMessageAsync] Attempt {attempt} succeeded, session={session.Key}");
                        turnSucceeded = true;
                        break;
                    }

                    // Both of these end the turn without success, but they must still
                    // fall through to the queue drain below — returning here left any
                    // queued message stuck behind a turn that is already over.
                    if (attemptOutcome == RemoteSendOutcome.RemoteFailure)
                    {
                        AutomatonDebug.Log($"[SendProtocolConversationMessageAsync] Remote failure reported on attempt {attempt}, session={session.Key}");
                        break;
                    }

                    if (!await WaitForRetryAsync(session, state, attempt, retryDelay))
                    {
                        break;
                    }
                }
            }
            catch (OperationCanceledException) when (session.UserCancellationRequested)
            {
                AutomatonDebug.LogWarning("[SendProtocolConversationMessageAsync] User cancellation observed");

                // The host owns the conversation and has kept the partial reply in it. This
                // side's copy was last reconciled before the turn began, so it is now behind:
                // mark it so, and the next save writes metadata only instead of overwriting
                // the host's messages with a stale list.
                session.ContextResyncPending = true;
                if (state?.StreamingMessage != null)
                {
                    state.StreamingMessage.IsStreaming = false;
                }
                AutomatonDebug.LogWarning($"[SendProtocolConversationMessageAsync] Stop: marked context resync pending for session={session.Key}");

                session.Messages.Add(ChatMessage.SystemMessage("Generation cancelled."));
                UpdateSessionStatus(session, "Generation cancelled.", false);
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"[SendProtocolConversationMessageAsync] Exception: {ex.GetType().Name}: {ex.Message}");
                session.Messages.Add(ChatMessage.ErrorMessage($"Failed to send message: {ex.Message}"));
                UpdateSessionStatus(session, $"Failed to send message: {ex.Message}", false);
            }
            finally
            {
                EndRemoteSendUiState(session, cancellationTokenSource);
                AutomatonDebug.Log($"[SendProtocolConversationMessageAsync] Exit, session={session.Key}");
            }

            // Speak the response. This is the live chat path; FinalizeTurnAsync,
            // which also calls this, sits in the legacy branch of SendMessageAsync
            // that TrySendViaProtocolService short-circuits, so without this hook
            // TTS never ran at all.
            if (turnSucceeded && ReferenceEquals(session, _currentChatSession))
            {
                await SpeakAssistantResponseAsync(session);
            }

            // Process queued messages after current message completes
            await ProcessQueueAfterCompletionAsync(session);

            // Only now, once any queued message has been handed on: a suggestion is for a chat
            // that is waiting on the user, and RequestReplySuggestionAsync checks it still is.
            if (turnSucceeded)
            {
                RequestReplySuggestionAsync(session).FireAndForget("RequestReplySuggestionAsync");
            }
        }

        private enum RemoteSendOutcome
        {
            Success,
            RetryableCancel,
            RemoteFailure
        }

        private bool TryAcceptOutgoingUserMessage(
            ChatSessionState session,
            string? queuedUserMessage,
            out string userMessage,
            out List<ChatAttachmentViewModel> attachments)
        {
            userMessage = string.Empty;
            attachments = [];

            if (session == null)
            {
                return false;
            }

            var isQueuedMessage = queuedUserMessage != null;
            var candidate = (queuedUserMessage ?? InputText).Trim();

            // Attachments alone make a valid turn, so an empty composer only aborts when
            // nothing is staged either.
            if (string.IsNullOrWhiteSpace(candidate) && !HasPendingAttachments)
            {
                return false;
            }

            if (!isQueuedMessage)
            {
                RecordInputHistory(session, candidate);
                InputText = string.Empty;
            }

            if (session.IsProcessing)
            {
                if (!isQueuedMessage)
                {
                    QueueUserInput(session, candidate);
                }

                // Staged files stay in the composer so they travel with the queued text
                // when it drains. Clearing them here would drop them silently.
                return false;
            }

            attachments = TakePendingAttachments();
            session.Messages.Add(ChatMessage.UserMessage(candidate, attachments));
            ScrollIfActive(session);
            userMessage = candidate;
            return true;
        }

        private void BeginRemoteSendUiState(ChatSessionState session, (string DeviceId, string DeviceName) target)
        {
            if (session == null)
            {
                return;
            }

            UpdateSessionStatus(session, $"Sending message to {target.DeviceName}...", true);
            OnPropertyChanged(nameof(CanSend));
            OnPropertyChanged(nameof(CanStopGeneration));
            _sendMessageCommand?.NotifyCanExecuteChanged();
            _stopGenerationCommand?.NotifyCanExecuteChanged();

            session.UserCancellationRequested = false;
            session.IsRemoteTurnInFlight = true;
            AutomatonDebug.Log($"[BeginRemoteSendUiState] target={target.DeviceName}, session={session.Key}");
        }

        private void EndRemoteSendUiState(ChatSessionState session, CancellationTokenSource? cancellationTokenSource)
        {
            cancellationTokenSource?.Dispose();

            if (session == null)
            {
                return;
            }

            session.UserCancellationRequested = false;
            session.IsRemoteTurnInFlight = false;
            session.GenerationCancellation = null;
            _generationCancellation = null;
            OnPropertyChanged(nameof(CanSend));
            OnPropertyChanged(nameof(CanStopGeneration));
            _sendMessageCommand?.NotifyCanExecuteChanged();
            _stopGenerationCommand?.NotifyCanExecuteChanged();
        }

        /// <summary>
        /// How long a send may go without any sign of life before it is given up on.
        ///
        /// Once a fixed 20 minutes from the start. That was one turn's worth when a send was one
        /// turn; with role rounds a single send carries turn after turn, and on 29 Sep 2026 one was
        /// cut off at exactly 20:00 while round 12 was in the middle of a tool call - silently, so
        /// the chat just looked as if it had stopped. Every streamed word and stream event now
        /// restarts the clock (<see cref="KeepRemoteSendAlive"/>), so a send that is working is
        /// never cut off and one that has gone quiet still is.
        /// </summary>
        private static readonly TimeSpan RemoteSendInactivityTimeout = TimeSpan.FromMinutes(20);

        /// <summary>Restarts the inactivity clock: the send just showed it is still working.</summary>
        private static void KeepRemoteSendAlive(CancellationTokenSource cancellationTokenSource)
        {
            try
            {
                if (!cancellationTokenSource.IsCancellationRequested)
                {
                    cancellationTokenSource.CancelAfter(RemoteSendInactivityTimeout);
                }
            }
            catch (ObjectDisposedException)
            {
                // The send has already finished; a late event has nothing to keep alive.
            }
        }

        private CancellationTokenSource StartRemoteSendAttempt(ChatSessionState session, int attempt)
        {
            var cts = new CancellationTokenSource();
            cts.CancelAfter(RemoteSendInactivityTimeout);
            AutomatonDebug.Log($"[StartRemoteSendAttempt] attempt={attempt}, session={session.Key}, gives up after {RemoteSendInactivityTimeout.TotalMinutes:0} min with no activity");

            session.GenerationCancellation = cts;
            if (ReferenceEquals(session, _currentChatSession))
            {
                _generationCancellation = cts;
            }

            OnPropertyChanged(nameof(CanStopGeneration));
            _stopGenerationCommand?.NotifyCanExecuteChanged();
            return cts;
        }

        private SessionInputBody BuildSendStreamingInputBody(
            ChatSessionState session,
            string userMessage,
            IReadOnlyList<ChatAttachmentViewModel> attachments)
        {
            return new SessionInputBody
            {
                Attachments = attachments.Count > 0
                    ? attachments.Select(a => a.Attachment).ToList()
                    : null,
                Kind = SessionInputBody.KindConversationSendStreaming,
                StateId = GetConversationStateId(session),
                DisplayName = GetConversationDisplayName(session),
                FallbackWorkingDirectory = GetConversationFallbackWorkingDirectory(session),
                UserMessage = userMessage,
                SystemPrompt = GetSystemPrompt(_activeProject),
                UseRolesEnabled = session.UseRolesEnabled,
                ShowThinkingEnabled = session.ShowThinkingEnabled,
                ShowToolCallsEnabled = session.ShowToolCallsEnabled,
                SelectedProviderKey = session.SelectedProviderKey ?? string.Empty,
                SelectedModelId = session.SelectedModelId ?? string.Empty,
                ReasoningEffort = session.ReasoningEffort ?? string.Empty,
                Verbosity = session.Verbosity ?? string.Empty
            };
        }

        private async Task<RemoteSendOutcome> RunRemoteSendAttemptAsync(
            RemoteSessionService remoteSessionService,
            ChatSessionState session,
            (string DeviceId, string DeviceName) target,
            SessionInputBody inputBody,
            RemoteSendStreamingState state,
            CancellationTokenSource cancellationTokenSource)
        {
            try
            {
                var result = await remoteSessionService.QueryStreamingAsync(
                    target.DeviceId,
                    target.DeviceName,
                    inputBody,
                    onTextDelta: CreateStreamingDeltaHandler(state.BufferedAssistantText, delta =>
                    {
                        KeepRemoteSendAlive(cancellationTokenSource);
                        var assistantMessage = GetOrCreateStreamingAssistantUiMessage(session, ref state.StreamingMessage);
                        assistantMessage.AppendStreamingContent(delta);
                        OnLiveVoiceReplyText(session, delta);
                        UpdateStreamingContextUsage(session);
                        ScrollIfActive(session);
                    }),
                    onStreamEvent: streamEvent =>
                    {
                        KeepRemoteSendAlive(cancellationTokenSource);
                        HandleRemoteStreamEvent(session, state, streamEvent);
                    },
                    recordInSession: false,
                    cancellationToken: cancellationTokenSource.Token);

                if (!result.Success)
                {
                    session.Messages.Add(ChatMessage.ErrorMessage(result.Output));
                    UpdateSessionStatus(session, result.Output, false);
                    return RemoteSendOutcome.RemoteFailure;
                }

                await ApplyRemoteSendResultAsync(session, target, result, state);
                return RemoteSendOutcome.Success;
            }
            catch (OperationCanceledException) when (cancellationTokenSource.IsCancellationRequested && !session.UserCancellationRequested)
            {
                return RemoteSendOutcome.RetryableCancel;
            }
        }

        private void HandleRemoteStreamEvent(
            ChatSessionState session,
            RemoteSendStreamingState state,
            RemoteConversationStreamEvent streamEvent)
        {
            if (session == null || state == null || streamEvent == null)
            {
                return;
            }

            AutomatonDebug.Log("[STREAM_EVENT]: Processing: " + streamEvent.Kind);

            switch (streamEvent.Kind)
            {
                case "compaction_started":
                    Avalonia.Threading.Dispatcher.UIThread.Post(() => SetSessionCompacting(session, true));
                    return;

                case "compaction_completed":
                    Avalonia.Threading.Dispatcher.UIThread.Post(() => ReportCompaction(session, streamEvent));
                    return;

                case "tool_call_started":
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        var assistantMessage = GetOrCreateStreamingAssistantUiMessage(session, ref state.StreamingMessage);
                        assistantMessage.AddToolEntry(CreateToolCallActivityEntry(
                            streamEvent.ToolName ?? "unknown",
                            streamEvent.ToolArguments));
                        UpdateStreamingContextUsage(session);
                        ScrollIfActive(session);
                    });
                    return;

                case "tool_call_completed" when streamEvent.ToolResult != null:
                    ApplyMusicPlaybackRequest(streamEvent.ToolName, streamEvent.ToolResult);
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        OnTaskListToolResult(session, streamEvent.ToolName, streamEvent.ToolResult);
                        var assistantMessage = GetOrCreateStreamingAssistantUiMessage(session, ref state.StreamingMessage);
                        assistantMessage.AddToolEntry(CreateToolResultActivityEntry(
                            streamEvent.ToolName ?? streamEvent.ToolResult.Title ?? "unknown",
                            streamEvent.ToolResult));
                        UpdateStreamingContextUsage(session);
                        ScrollIfActive(session);
                    });
                    return;

                case "tool_call_failed":
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        var toolName = string.IsNullOrWhiteSpace(streamEvent.ToolName) ? "unknown" : streamEvent.ToolName;
                        var errorMessage = string.IsNullOrWhiteSpace(streamEvent.ErrorMessage)
                            ? $"Tool error: {toolName}"
                            : $"Tool error: {toolName}: {streamEvent.ErrorMessage}";
                        session.Messages.Add(ChatMessage.ErrorMessage(errorMessage));
                        ScrollIfActive(session);
                    });
                    return;

                case "assistant_response_rejected":
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        RemoveRejectedStreamingAssistantUiMessage(session, state.BufferedAssistantText, ref state.StreamingMessage);
                        ScrollIfActive(session);
                    });
                    return;

                case "turn_incomplete":
                    // The loop ended without the model finishing. Say so, rather
                    // than letting the chat go quiet and look like a dropped turn.
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        session.Messages.Add(ChatMessage.SystemMessage(
                            string.IsNullOrWhiteSpace(streamEvent.ErrorMessage)
                                ? "The turn ended before the task was finished."
                                : streamEvent.ErrorMessage));
                        ScrollIfActive(session);
                    });
                    return;

                case "role_failed":
                    // A role (or the turn that continues from its feedback) failed.
                    // The rest of the turn is intact, so this is reported and nothing
                    // else is disturbed.
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        session.Messages.Add(ChatMessage.SystemMessage(
                            string.IsNullOrWhiteSpace(streamEvent.ErrorMessage)
                                ? "A configured role failed to run."
                                : streamEvent.ErrorMessage));
                        ScrollIfActive(session);
                    });
                    return;

                case "role_response":
                    // Close the main assistant bubble before displaying the reviewer.
                    // Any continuation deltas that follow will then start a fresh bubble.
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        if (state.StreamingMessage != null)
                        {
                            state.StreamingMessage.IsStreaming = false;
                            state.StreamingMessage = null;
                        }

                        lock (state.BufferedAssistantText)
                        {
                            state.BufferedAssistantText.Clear();
                        }

                        session.Messages.Add(ChatMessage.RoleAssistantMessage(
                            string.IsNullOrWhiteSpace(streamEvent.RoleName) ? "Role" : streamEvent.RoleName,
                            streamEvent.RoleText ?? string.Empty));
                        ScrollIfActive(session);
                    });
                    return;

                case "tool_progress":
                    // A long tool (a song) saying how far it has got: status line only, so a
                    // song that takes minutes does not fill the chat with progress lines.
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        var progressText = StreamEventDescriber.Describe(streamEvent);
                        AutomatonDebug.Log($"[STREAM_EVENT] tool_progress: session={session.Key}, tool={streamEvent.ToolName}, {progressText}");
                        UpdateSessionStatus(session, progressText, true);
                    });
                    return;

                case "provider_retrying":
                    // The first retry of a turn is said once in the chat; after that only the
                    // status line changes, so a long outage does not fill the conversation.
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        var notice = string.IsNullOrWhiteSpace(streamEvent.ErrorMessage)
                            ? "Lost the connection to the model. Retrying - press Stop to give up."
                            : streamEvent.ErrorMessage;
                        AutomatonDebug.LogWarning($"[STREAM_EVENT] provider_retrying: session={session.Key}, firstShown={state.ProviderRetryShown}, {notice}");
                        if (!state.ProviderRetryShown)
                        {
                            state.ProviderRetryShown = true;
                            session.Messages.Add(ChatMessage.SystemMessage(notice));
                            ScrollIfActive(session);
                        }

                        UpdateSessionStatus(session, notice, true);
                    });
                    return;

                case "streaming_loop_aborted":
                    // Unlike a rejection the partial message is kept, so nothing
                    // is removed here — only the explanation is appended.
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        session.Messages.Add(ChatMessage.ErrorMessage(
                            string.IsNullOrWhiteSpace(streamEvent.ErrorMessage)
                                ? "The model was repeating itself and was stopped mid-response."
                                : streamEvent.ErrorMessage));
                        ScrollIfActive(session);
                    });
                    return;
            }
        }

        private async Task ApplyRemoteSendResultAsync(
            ChatSessionState session,
            (string DeviceId, string DeviceName) target,
            RemoteCommandResult result,
            RemoteSendStreamingState state)
        {
            var transcript = JsonSerializer.Deserialize<RemoteConversationTranscript>(result.Output);
            if (transcript != null)
            {
                // Finalize any streaming message before reconciling the server transcript.
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (state.StreamingMessage != null)
                    {
                        state.StreamingMessage.IsStreaming = false;
                    }
                    ApplyRemoteTranscriptToSession(session, transcript, GetConversationDisplayName(session), preserveVisibleMessages: true);
                });
            }
            else if (state.StreamingMessage != null)
            {
                state.StreamingMessage.IsStreaming = false;
            }

            UpdateRemoteSessionStatusFromCache(session, $"Chatting with {target.DeviceName}");
            ScrollIfActive(session);
        }

        private async Task<bool> WaitForRetryAsync(
            ChatSessionState session,
            RemoteSendStreamingState state,
            int attempt,
            TimeSpan retryDelay)
        {
            AutomatonDebug.LogWarning($"[WaitForRetryAsync] attempt {attempt} cancelled (timeout/disconnect), retrying after {retryDelay.TotalSeconds}s, session={session.Key}");

            if (state.StreamingMessage != null)
            {
                state.StreamingMessage.IsStreaming = false;
            }

            session.Messages.Add(ChatMessage.SystemMessage($"Remote generation cancelled (timeout or remote disconnect). Retrying (attempt {attempt + 1})..."));
            UpdateSessionStatus(session, $"Retrying (attempt {attempt + 1})...", true);

            await Task.Delay(retryDelay);

            if (session.UserCancellationRequested)
            {
                AutomatonDebug.LogWarning("[WaitForRetryAsync] User cancelled during retry backoff");
                UpdateSessionStatus(session, "Generation cancelled.", false);
                return false;
            }

            return true;
        }

        private void ScrollIfActive(ChatSessionState session)
        {
            if (ReferenceEquals(session, _currentChatSession) && IsAtBottom)
            {
                OnRequestScrollToBottom();
            }
        }

        private (string DeviceId, string DeviceName) GetConversationRoute(ChatSessionState session)
        {
            if (session.IsRemoteConversation && session.RemoteDevice != null)
            {
                return (session.RemoteDevice.DeviceId, session.RemoteDevice.DeviceName);
            }

            var identity = _serviceProvider!.GetRequiredService<DeviceIdentityService>().LoadOrCreate();
            return (identity.DeviceId, identity.DeviceName);
        }

        private async Task ConfigureProtocolSystemPromptAsync(ChatSessionState session)
        {
            if (_serviceProvider == null)
            {
                return;
            }

            try
            {
                var remoteSessionService = _serviceProvider.GetRequiredService<RemoteSessionService>();
                var target = GetConversationRoute(session);

                using var cancellationTokenSource = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                var result = await remoteSessionService.QueryAsync(
                    target.DeviceId,
                    target.DeviceName,
                    new SessionInputBody
                    {
                        Kind = SessionInputBody.KindConversationConfigure,
                        StateId = GetConversationStateId(session),
                        DisplayName = GetConversationDisplayName(session),
                        FallbackWorkingDirectory = GetConversationFallbackWorkingDirectory(session),
                        SystemPrompt = GetSystemPrompt(_activeProject)
                    },
                    recordInSession: false,
                    cancellationToken: cancellationTokenSource.Token).ConfigureAwait(false);

                if (!result.Success)
                {
                    AutomatonDebug.Log($"[ConfigureProtocolSystemPromptAsync] Failed to update system prompt for {session.Key}: {result.Output}");
                }
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"[ConfigureProtocolSystemPromptAsync] Failed to update system prompt for {session.Key}: {ex.Message}");
            }
        }

        private static string GetConversationStateId(ChatSessionState session)
        {
            string result;
            string branch;
            if (session.PersistencePath == "desktop-conversation-state.json")
            {
                result = "desktop_default";
                branch = "desktop-default-persistence-path";
            }
            else
            {
                // Remote conversations use RemoteThreadId since ThreadId is only set for local project threads
                var stateId = string.IsNullOrWhiteSpace(session.ThreadId)
                    ? session.RemoteThreadId
                    : session.ThreadId;

                if (!string.IsNullOrWhiteSpace(stateId))
                {
                    result = stateId;
                    branch = string.IsNullOrWhiteSpace(session.ThreadId) ? "RemoteThreadId" : "ThreadId";
                }
                else
                {
                    result = session.PersistencePath;
                    branch = "PersistencePath-fallback";
                }
            }

            // High-frequency call site; logging removed after diagnosis confirmed key resolution is consistent.
            return result;
        }

        private string GetConversationDisplayName(ChatSessionState session)
        {
            if (session.IsRemoteConversation)
            {
                return string.IsNullOrWhiteSpace(session.RemoteThreadLabel)
                    ? ActiveThreadName
                    : session.RemoteThreadLabel;
            }

            if (TryGetProjectThreadForSession(session, out var project, out var thread))
            {
                return thread.Name;
            }

            return "Workspace Chat";
        }

        private static string GetConversationFallbackWorkingDirectory(ChatSessionState session)
        {
            return session.IsRemoteConversation
                ? session.RemoteDirectory ?? string.Empty
                : session.WorkingDirectory;
        }

        private sealed record PreparedRemoteTranscript(
            RemoteConversationTranscript Transcript,
            List<ChatMessage> UiMessages,
            List<Message> ContextMessages);

        /// <summary>The position of the first user entry in <paramref name="messages"/>, or -1 when there is none.</summary>
        internal static int FindFirstUserTranscriptMessage(IReadOnlyList<RemoteConversationTranscriptMessage> messages)
        {
            if (messages == null)
            {
                return -1;
            }

            for (var index = 0; index < messages.Count; index++)
            {
                if (string.Equals(messages[index]?.Role, "user", StringComparison.OrdinalIgnoreCase))
                {
                    return index;
                }
            }

            return -1;
        }

        private PreparedRemoteTranscript PrepareRemoteTranscript(RemoteConversationTranscript transcript, int totalMessageCount)
        {
            // When the server returns the latest N messages, compute the absolute starting index
            // so each message gets numbered with its true position in the full conversation.
            var startIndex = totalMessageCount > 0 && transcript.Messages.Count > 0
                ? Math.Max(1, totalMessageCount - transcript.Messages.Count + 1)
                : 1;

            // A paged slice is cut at a fixed number of entries, so it usually starts in the
            // middle of a turn: tool results and assistant entries whose user message is above
            // the cut. Built into a bubble, that tail is a fragment whose content depends on
            // where the cut fell, and a bigger slice of the same conversation builds a whole
            // bubble there instead - which the merge cannot match, so it rebuilt the view. Start
            // the shown slice at its first user message; the entries above it belong to the
            // older page.
            var displayedMessages = (IReadOnlyList<RemoteConversationTranscriptMessage>)transcript.Messages;
            if (startIndex > 1)
            {
                var firstUser = FindFirstUserTranscriptMessage(transcript.Messages);
                if (firstUser > 0)
                {
                    displayedMessages = transcript.Messages.Skip(firstUser).ToList();
                    startIndex += firstUser;
                    AutomatonDebug.Log($"[REMOTECHAT] PrepareRemoteTranscript: paged slice of {transcript.Messages.Count} entries starts mid-turn; dropped the {firstUser} entr(ies) above its first user message, numbering from {startIndex} of {totalMessageCount}");
                }
            }

            var uiMessages = BuildRemoteTranscriptMessages(displayedMessages, startIndex);
            var contextMessages = transcript.Messages
                .Select(message => new Message
                {
                    Id = string.IsNullOrWhiteSpace(message.Id) ? Guid.NewGuid().ToString() : message.Id,
                    Role = message.Role,
                    Content = message.Content,
                    Parts = message.Parts ?? []
                })
                .ToList();

            return new PreparedRemoteTranscript(transcript, uiMessages, contextMessages);
        }

        /// <summary>
        /// Wraps a transcript message's attachments for display, filling in the
        /// bytes from the attachment store.
        /// </summary>
        /// <remarks>
        /// A transcript carries metadata only, so the payload is resolved here.
        /// When the file belongs to another device it will not be found; the
        /// attachment is still listed, carrying the reason, rather than being
        /// dropped without explanation.
        /// </remarks>
        private static List<ChatAttachmentViewModel>? BuildAttachmentViewsFromTranscript(
            List<Core.Models.ChatAttachment>? attachments)
        {
            if (attachments is null || attachments.Count == 0)
            {
                return null;
            }

            var views = new List<ChatAttachmentViewModel>();

            foreach (var attachment in attachments)
            {
                if (string.IsNullOrEmpty(attachment.Base64Data))
                {
                    // Fill in from the store when this device already holds the
                    // file. Not finding it is not an error: a transcript carries
                    // metadata only, and an attachment belonging to another
                    // device is fetched from it on first view. Marking it failed
                    // here would hide it from the transcript, and something
                    // hidden is never asked for - which is exactly what stopped
                    // remote screenshots from ever arriving.
                    var bytes = AttachmentStore.TryLoad(attachment.Id);
                    if (bytes is not null)
                    {
                        attachment.Base64Data = Convert.ToBase64String(bytes);
                    }
                }

                views.Add(new ChatAttachmentViewModel(attachment));
            }

            return views.Count == 0 ? null : views;
        }

        private void ApplyRemoteTranscriptToSession(
            ChatSessionState session,
            RemoteConversationTranscript transcript,
            string fallbackThreadLabel,
            bool preserveVisibleMessages = false)
        {
            if (preserveVisibleMessages)
            {
                TrimRefreshToLoadedWindow(transcript, session.RemoteLoadedCount, session.RemoteTotalMessageCount, session.Key);
            }

            var totalMessageCount = transcript.TotalMessageCount ?? transcript.Messages.Count;
            ApplyPreparedRemoteTranscriptToSession(
                session,
                PrepareRemoteTranscript(transcript, totalMessageCount),
                fallbackThreadLabel,
                preserveVisibleMessages);
        }

        private void ApplyPreparedRemoteTranscriptToSession(
            ChatSessionState session,
            PreparedRemoteTranscript preparedTranscript,
            string fallbackThreadLabel,
            bool preserveVisibleMessages = false)
        {
            var transcript = preparedTranscript.Transcript;
            session.RemoteConversationRevision = Math.Max(session.RemoteConversationRevision, transcript.Revision);
            var previousLoadedCount = session.RemoteLoadedCount;
            var previousTotalCount = session.RemoteTotalMessageCount;
            var wasAtBottom = ReferenceEquals(session, _currentChatSession) && IsAtBottom;
            var totalMessageCount = transcript.TotalMessageCount ?? transcript.Messages.Count;
            session.RemoteDirectory = transcript.Directory;
            session.UseRolesEnabled = transcript.UseRolesEnabled;
            session.ShowThinkingEnabled = transcript.ShowThinkingEnabled;
            session.ShowToolCallsEnabled = transcript.ShowToolCallsEnabled;
            session.SelectedProviderKey = string.IsNullOrWhiteSpace(transcript.SelectedProviderKey) ? null : transcript.SelectedProviderKey;
            session.SelectedModelId = string.IsNullOrWhiteSpace(transcript.SelectedModelId) ? null : transcript.SelectedModelId;
            session.ResolvedProviderKey = string.IsNullOrWhiteSpace(transcript.ResolvedProviderKey) ? null : transcript.ResolvedProviderKey;
            session.ResolvedModelId = string.IsNullOrWhiteSpace(transcript.ResolvedModelId) ? null : transcript.ResolvedModelId;
            session.ResolvedBaseUrl = string.IsNullOrWhiteSpace(transcript.ResolvedBaseUrl) ? null : transcript.ResolvedBaseUrl;
            session.ModelSubstitutionReason = string.IsNullOrWhiteSpace(transcript.ModelSubstitutionReason) ? null : transcript.ModelSubstitutionReason;
            session.ReasoningEffort = ReasoningEffortSettings.Normalize(transcript.ReasoningEffort);
            session.Verbosity = ResponseVerbosity.Normalize(transcript.Verbosity);
            session.TaskItems = transcript.TaskList ?? [];

            if (!string.IsNullOrWhiteSpace(session.ResolvedModelId))
            {
                AutomatonDebug.Log(
                    $"[MainWindowViewModel] ApplyRemoteTranscriptToSession: host reports requested={session.SelectedProviderKey ?? "(default)"}:{session.SelectedModelId ?? "(default)"}, resolved={session.ResolvedProviderKey}:{session.ResolvedModelId} at {session.ResolvedBaseUrl ?? "(no base url)"}{(session.ModelSubstitutionReason == null ? string.Empty : $", substituted because {session.ModelSubstitutionReason}")}");
            }

            // Prefer the live busy cache over the transcript's persisted IsProcessing field.
            // The transcript is a snapshot of the conversation state file and its IsProcessing
            // value reflects "the moment it was last saved", not whether the LLM is currently
            // running. The cache is fed by explicit ConversationGenerationStatusChanged signals
            // from the peer and is therefore the authoritative live source. We fall back to the
            // transcript value only when we have no cached entry (e.g. master started after the
            // peer began generating).
            var remoteDeviceId = session.RemoteDevice?.DeviceId;
            var cacheStateId = GetConversationStateId(session);
            var liveBusy = !string.IsNullOrWhiteSpace(remoteDeviceId)
                ? TryGetRemoteBusyCache(remoteDeviceId!, cacheStateId)
                : null;
            var effectiveIsProcessing = liveBusy?.IsProcessing ?? transcript.IsProcessing;
            var effectiveStatusText = liveBusy?.StatusText;
            AutomatonDebug.Log($"[REMOTE_BUSY] ApplyTranscriptToSession: WRITING session.IsProcessing sessionKey={session.Key} remoteDeviceId={remoteDeviceId} remoteThreadId={session.RemoteThreadId} cacheStateId={cacheStateId} transcriptStateId={transcript.StateId} transcriptRevision={transcript.Revision} prevIsProcessing={session.IsProcessing} transcript.IsProcessing={transcript.IsProcessing} liveBusy={(liveBusy == null ? "<no-cache>" : $"isProcessing={liveBusy.IsProcessing} statusText='{liveBusy.StatusText}'")} -> effectiveIsProcessing={effectiveIsProcessing} (cache {(liveBusy == null ? "MISS - using transcript" : "HIT - overriding transcript")})");
            session.IsProcessing = effectiveIsProcessing;
            session.StatusText = !string.IsNullOrWhiteSpace(effectiveStatusText)
                ? effectiveStatusText!
                : (string.IsNullOrWhiteSpace(transcript.StatusText)
                    ? (effectiveIsProcessing ? "LLM busy" : session.StatusText)
                    : transcript.StatusText);
            if (!string.IsNullOrWhiteSpace(transcript.ContextUsage))
            {
                // Computed by the process that owns the conversation, over the messages it
                // actually sends to the model. Local state is a copy refreshed only when a
                // transcript lands, so from here on that figure is the one displayed.
                session.ContextUsage = transcript.ContextUsage;
                session.ContextUsageFromHost = true;
                AutomatonDebug.Log($"[ContextUsage] {session.Key}: transcript reported {transcript.ContextUsage.Replace(Environment.NewLine, " | ")} (isRemote={session.IsRemoteConversation}, stateId={transcript.StateId}, transcriptMessages={transcript.Messages.Count})");
            }
            session.RemoteAvailableModels = transcript.AvailableModels
                .Select(option => new ChatModelOption(
                    string.IsNullOrWhiteSpace(option.ProviderKey) ? null : option.ProviderKey,
                    string.IsNullOrWhiteSpace(option.ModelId) ? null : option.ModelId,
                    option.Label,
                    option.IsDefault))
                .ToList();

            if (session.Context != null)
            {
                session.Context.SessionId = string.IsNullOrWhiteSpace(transcript.SessionId)
                    ? session.Context.SessionId
                    : transcript.SessionId;
                session.Context.Directory = string.IsNullOrWhiteSpace(transcript.Directory)
                    ? session.Context.Directory
                    : transcript.Directory;
                session.Context.Worktree = string.IsNullOrWhiteSpace(transcript.Worktree)
                    ? transcript.Directory
                    : transcript.Worktree;
                session.Context.Messages = preparedTranscript.ContextMessages;
                session.ContextResyncPending = false;
                RefreshSystemPromptIfSafe(session);
            }

            var replacedMessages = !preserveVisibleMessages;
            if (preserveVisibleMessages)
            {
                replacedMessages = !TryApplyRemoteMessagesWithoutReset(session, preparedTranscript.UiMessages);
                if (replacedMessages)
                {
                    // Compared against the syncable count, not the visible one: local notices
                    // inflate the visible count and would make a complete transcript look short.
                    var syncableCount = CollectSyncablePositions(session.Messages).Count;
                    if (preparedTranscript.UiMessages.Count < syncableCount)
                    {
                        AutomatonDebug.LogWarning($"[REMOTECHAT] ApplyRemoteTranscriptToSession: preserved merge failed with shorter transcript; keeping visible messages (sessionKey={session.Key}, incomingCount={preparedTranscript.UiMessages.Count}, syncableCount={syncableCount}, existingCount={session.Messages.Count})");
                        replacedMessages = false;
                    }
                    else
                    {
                        AutomatonDebug.Log($"[REMOTECHAT] ApplyRemoteTranscriptToSession: preserved merge failed; replacing messages (sessionKey={session.Key}, incomingCount={preparedTranscript.UiMessages.Count}, existingCount={session.Messages.Count})");
                        LogReconcileFallbackCause(session, preparedTranscript.UiMessages);
                        BeginSyncNotificationDialog();
                        var messagesToApply = preparedTranscript.UiMessages;
                        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                        {
                            try
                            {
                                session.Messages.ReplaceAll(messagesToApply);
                            }
                            finally
                            {
                                _ = Task.Delay(700).ContinueWith(_ =>
                                    Avalonia.Threading.Dispatcher.UIThread.Post(CloseCompactionNotification));
                            }
                        }, Avalonia.Threading.DispatcherPriority.Background);
                    }
                }
            }
            else
            {
                session.Messages.ReplaceAll(preparedTranscript.UiMessages);
            }

            var loadedMessageCount = replacedMessages
                ? transcript.Messages.Count
                : CalculatePreservedRemoteLoadedCount(
                    previousLoadedCount,
                    previousTotalCount,
                    totalMessageCount,
                    transcript.Messages.Count);
            SetRemotePagingState(
                session,
                loadedMessageCount,
                totalMessageCount,
                transcript.HasMore || loadedMessageCount < totalMessageCount);

            if (ReferenceEquals(session, _currentChatSession))
            {
                var displayName = string.IsNullOrWhiteSpace(transcript.DisplayName) ? fallbackThreadLabel : transcript.DisplayName;
                ActiveThreadName = displayName;
                ActiveConversationPath = string.IsNullOrWhiteSpace(transcript.Directory)
                    ? (session.IsRemoteConversation ? $"Remote via {session.RemoteDevice?.DeviceName}" : session.WorkingDirectory)
                    : transcript.Directory;
                SetActiveChatUseRoles(session.UseRolesEnabled);
                SetActiveChatShowThinking(session.ShowThinkingEnabled);
                SetActiveChatShowToolCalls(session.ShowToolCallsEnabled);
                SetActiveChatCollapseThinking(session.CollapseThinkingEnabled);
                SetActiveChatCollapseToolCalls(session.CollapseToolCallsEnabled);
                SyncActiveChatReasoningEffort(session);
                SyncActiveChatVerbosity(session);
                SyncActiveTaskList(session);
                SyncChatWorkers(session);
                RefreshChatModelOptions(session);
                UpdateDisplayedModelName(session);
                // Any conversation whose turns run in another process reports its own figure,
                // remote device and local headless host alike. Only a conversation this view
                // model runs in-process falls through to the local estimate.
                if (!string.IsNullOrWhiteSpace(transcript.ContextUsage))
                {
                    AutomatonDebug.Log($"[ContextUsage] {session.Key}: displaying transcript figure {transcript.ContextUsage.Replace(Environment.NewLine, " | ")}");
                    ContextUsage = transcript.ContextUsage;
                }
                else
                {
                    AutomatonDebug.Log($"[ContextUsage] {session.Key}: transcript carried no figure, falling back to the local estimate");
                    UpdateSessionContextUsage(session);
                }

                if (wasAtBottom && preparedTranscript.UiMessages.Count > 0)
                {
                    Avalonia.Threading.Dispatcher.UIThread.Post(
                        OnRequestScrollToBottom,
                        Avalonia.Threading.DispatcherPriority.Background);
                }
            }
        }

        /// <summary>
        /// A background refresh asks for a hundred more messages than are loaded, so the slice is
        /// sure to cover what is on screen plus anything new. Merged as it came, those extra older
        /// messages landed on screen too: the merge prepends them, and a fallback rebuild shows the
        /// whole slice. Every refresh grew the chat by a page the reader never asked for, until a
        /// 100-message chat showed its whole history (479 bubbles, 8 Nov 2026), crossed into the
        /// virtualized list and jittered whenever it was scrolled. Cut the slice back to what was
        /// loaded plus what is new, so only "load older" makes a chat longer.
        /// </summary>
        internal static void TrimRefreshToLoadedWindow(RemoteConversationTranscript transcript, int previousLoadedCount, int previousTotalCount, string? sessionKey)
        {
            if (transcript == null)
            {
                throw new ArgumentNullException(nameof(transcript));
            }

            if (previousLoadedCount <= 0 || previousTotalCount <= 0)
            {
                AutomatonDebug.Log($"[REMOTECHAT] TrimRefreshToLoadedWindow: Exit - nothing loaded before, keeping all {transcript.Messages.Count} (sessionKey={sessionKey})");
                return;
            }

            var totalMessageCount = transcript.TotalMessageCount ?? transcript.Messages.Count;
            var keep = CalculatePreservedRemoteLoadedCount(previousLoadedCount, previousTotalCount, totalMessageCount, transcript.Messages.Count);
            if (keep <= 0 || transcript.Messages.Count <= keep)
            {
                AutomatonDebug.Log($"[REMOTECHAT] TrimRefreshToLoadedWindow: Exit - slice of {transcript.Messages.Count} is within the loaded window of {keep} (sessionKey={sessionKey})");
                return;
            }

            var dropped = transcript.Messages.Count - keep;
            transcript.Messages = transcript.Messages.Skip(dropped).ToList();
            transcript.HasMore = true;
            AutomatonDebug.Log($"[REMOTECHAT] TrimRefreshToLoadedWindow: Exit - dropped {dropped} older message(s) the refresh over-fetched; keeping the latest {keep} of {totalMessageCount} (previously {previousLoadedCount} of {previousTotalCount}, sessionKey={sessionKey})");
        }

        private static int CalculatePreservedRemoteLoadedCount(
            int previousLoadedCount,
            int previousTotalCount,
            int totalMessageCount,
            int transcriptMessageCount)
        {
            if (previousLoadedCount <= 0 || previousTotalCount <= 0)
            {
                return transcriptMessageCount;
            }

            var newlyAddedMessageCount = Math.Max(0, totalMessageCount - previousTotalCount);
            return Math.Min(totalMessageCount, previousLoadedCount + newlyAddedMessageCount);
        }

        internal static bool TryApplyRemoteMessagesWithoutReset(
            ChatSessionState session,
            IReadOnlyList<ChatMessage> incomingMessages)
        {
            AutomatonDebug.Log("[RECONCILE] TryApplyRemoteMessagesWithoutReset: Entry");

            if (session == null)
            {
                AutomatonDebug.LogError("[RECONCILE] TryApplyRemoteMessagesWithoutReset: Exit - session is null");
                return false;
            }

            if (incomingMessages == null)
            {
                AutomatonDebug.LogError($"[RECONCILE] TryApplyRemoteMessagesWithoutReset: Exit - incomingMessages is null (sessionKey={session.Key})");
                return false;
            }

            // Local notices - "Conversation cleared", "Generation cancelled." and friends -
            // exist only here. The host's transcript has no counterpart for them, so each one
            // occupies a slot that shifts every later message by one; aligning on them is what
            // used to fail the merge and replace the whole visible conversation.
            var syncablePositions = CollectSyncablePositions(session.Messages);
            var localOnlyCount = session.Messages.Count - syncablePositions.Count;

            AutomatonDebug.LogInfo(
                $"[RECONCILE] align: sessionKey={session.Key} visible={session.Messages.Count} syncable={syncablePositions.Count} localOnly={localOnlyCount} incoming={incomingMessages.Count}");
            LogTranscriptShapes(session.Messages, incomingMessages);

            if (incomingMessages.Count == 0)
            {
                var appliedEmpty = syncablePositions.Count == 0;
                AutomatonDebug.LogInfo($"[RECONCILE] Exit - incoming transcript empty, applied={appliedEmpty}");
                return appliedEmpty;
            }

            if (syncablePositions.Count == 0)
            {
                // Nothing of the transcript is on screen yet - a fresh view, or one holding
                // only notices. Appending keeps the notices where they are.
                foreach (var incomingMessage in incomingMessages)
                {
                    session.Messages.Add(incomingMessage);
                }

                AutomatonDebug.LogInfo($"[RECONCILE] Exit - appended {incomingMessages.Count} message(s) after {localOnlyCount} local notice(s)");
                return true;
            }

            if (syncablePositions.Count > incomingMessages.Count)
            {
                AutomatonDebug.LogWarning(
                    $"[RECONCILE] Exit - refused: syncable={syncablePositions.Count} exceeds incoming={incomingMessages.Count} (sessionKey={session.Key})");
                return false;
            }

            var existingSyncable = new List<ChatMessage>(syncablePositions.Count);
            foreach (var position in syncablePositions)
            {
                existingSyncable.Add(session.Messages[position]);
            }

            var alignment = TryAlignExistingOntoIncoming(existingSyncable, incomingMessages);
            if (alignment == null)
            {
                AutomatonDebug.LogWarning(
                    $"[RECONCILE] Exit - no alignment: {existingSyncable.Count} visible message(s) could not all be placed in a {incomingMessages.Count}-message transcript (sessionKey={session.Key})");
                return false;
            }

            AutomatonDebug.LogInfo(
                $"[RECONCILE] aligned existing->incoming [{string.Join(",", alignment)}] (sessionKey={session.Key})");

            // Matched messages are updated in place. Identity is preserved deliberately:
            // replacing them would re-render every bubble, which on a 30k-character paste
            // is the visible "reset" even when the content is identical.
            for (var index = 0; index < existingSyncable.Count; index++)
            {
                var existingMessage = existingSyncable[index];
                var incomingMessage = incomingMessages[alignment[index]];
                var wasUnindexed = existingMessage.MessageIndex < 0;
                existingMessage.MessageIndex = incomingMessage.MessageIndex;
                existingMessage.MessageIndexTotal = incomingMessage.MessageIndexTotal;
                existingMessage.MessageIndexIsApproximate = incomingMessage.MessageIndexIsApproximate;

                ApplyFinalRemoteAssistantContent(existingMessage, incomingMessage, wasUnindexed);
            }

            // Then splice in whatever the host has between them that we never saw - the
            // turn processor's synthetic user-role nudges, most often.
            var insertedCount = 0;
            for (var index = 0; index < existingSyncable.Count; index++)
            {
                var gapStart = index == 0 ? 0 : alignment[index - 1] + 1;
                for (var incomingIndex = gapStart; incomingIndex < alignment[index]; incomingIndex++)
                {
                    // Recomputed each time: every insert shifts the positions after it.
                    var visiblePosition = session.Messages.IndexOf(existingSyncable[index]);
                    if (visiblePosition < 0)
                    {
                        AutomatonDebug.LogError($"[RECONCILE] lost existing message at aligned index {index}; skipping insert");
                        continue;
                    }

                    session.Messages.Insert(visiblePosition, incomingMessages[incomingIndex]);
                    insertedCount++;
                }
            }

            var appendedCount = 0;
            for (var incomingIndex = alignment[^1] + 1; incomingIndex < incomingMessages.Count; incomingIndex++)
            {
                session.Messages.Add(incomingMessages[incomingIndex]);
                appendedCount++;
            }

            AutomatonDebug.LogInfo(
                $"[RECONCILE] Exit - merged in place: updated={existingSyncable.Count}, inserted={insertedCount}, appended={appendedCount}, notices kept={localOnlyCount} (sessionKey={session.Key})");
            return true;
        }

        /// <summary>
        /// Maps every visible message onto the position it occupies in the host's transcript.
        ///
        /// The host's copy is a superset of ours, not a shifted copy of it: the turn processor
        /// injects synthetic user-role messages mid-turn (loop nudges, the ungrounded-tool-call
        /// correction) and persists them, so the transcript that comes back has messages
        /// *between* ones we already show. A contiguous window can absorb an offset at the
        /// front and nothing else, which is why an injected nudge used to force a full replace.
        ///
        /// Matching runs from the end so the latest alignment wins, which is the same
        /// preference the contiguous search had.
        /// </summary>
        /// <returns>
        /// For each existing message, its index in <paramref name="incomingMessages"/>; or
        /// null when one of them has no compatible counterpart, which means the transcript
        /// genuinely diverged and the caller should fall back to replacing.
        /// </returns>
        private static int[]? TryAlignExistingOntoIncoming(
            IReadOnlyList<ChatMessage> existingMessages,
            IReadOnlyList<ChatMessage> incomingMessages)
        {
            if (existingMessages == null || incomingMessages == null)
            {
                AutomatonDebug.LogError("[RECONCILE] TryAlignExistingOntoIncoming: null message list");
                return null;
            }

            var alignment = new int[existingMessages.Count];
            var searchFrom = incomingMessages.Count - 1;

            for (var existingIndex = existingMessages.Count - 1; existingIndex >= 0; existingIndex--)
            {
                var matchedIndex = -1;

                // Never search below existingIndex: the messages before this one still need
                // somewhere to go.
                for (var incomingIndex = searchFrom; incomingIndex >= existingIndex; incomingIndex--)
                {
                    if (AreCompatibleRemoteMessages(existingMessages[existingIndex], incomingMessages[incomingIndex]))
                    {
                        matchedIndex = incomingIndex;
                        break;
                    }
                }

                if (matchedIndex < 0)
                {
                    AutomatonDebug.LogWarning(
                        $"[RECONCILE] unmatched: existing[{existingIndex}] kind={existingMessages[existingIndex]?.Kind} found no counterpart in incoming[{existingIndex}..{searchFrom}]");
                    return null;
                }

                alignment[existingIndex] = matchedIndex;
                searchFrom = matchedIndex - 1;
            }

            return alignment;
        }

        /// <summary>
        /// The positions in <paramref name="messages"/> that the host's transcript can be
        /// aligned against - everything except local-only notices. See
        /// <see cref="ChatMessage.IsLocalOnly"/>.
        /// </summary>
        private static List<int> CollectSyncablePositions(IReadOnlyList<ChatMessage> messages)
        {
            var positions = new List<int>();

            if (messages == null)
            {
                AutomatonDebug.LogError("[RECONCILE] CollectSyncablePositions: messages is null");
                return positions;
            }

            for (var index = 0; index < messages.Count; index++)
            {
                var message = messages[index];
                if (message == null)
                {
                    AutomatonDebug.LogWarning($"[RECONCILE] CollectSyncablePositions: null message at {index}");
                    continue;
                }

                if (message.IsLocalOnly)
                {
                    continue;
                }

                positions.Add(index);
            }

            return positions;
        }

        /// <summary>
        /// One line carrying the shape of both transcripts, so a reconciliation decision can
        /// be read out of the syslog without the message bodies. Kinds are single letters -
        /// U(ser), A(ssistant), S(ystem), E(rror), T(ool) - and a local-only notice is marked
        /// with a leading '~', which is what a misalignment looks like at a glance.
        /// </summary>
        private static void LogTranscriptShapes(
            IReadOnlyList<ChatMessage> existingMessages,
            IReadOnlyList<ChatMessage> incomingMessages)
        {
            const int maxEntries = 40;

            AutomatonDebug.LogInfo(
                $"[RECONCILE] shape existing={DescribeShape(existingMessages, maxEntries)} incoming={DescribeShape(incomingMessages, maxEntries)}");
        }

        private static string DescribeShape(IReadOnlyList<ChatMessage> messages, int maxEntries)
        {
            if (messages == null)
            {
                return "(null)";
            }

            if (messages.Count == 0)
            {
                return "(empty)";
            }

            var builder = new StringBuilder();
            var shown = Math.Min(messages.Count, maxEntries);

            for (var index = 0; index < shown; index++)
            {
                var message = messages[index];
                if (index > 0)
                {
                    builder.Append(',');
                }

                if (message == null)
                {
                    builder.Append('?');
                    continue;
                }

                if (message.IsLocalOnly)
                {
                    builder.Append('~');
                }

                builder.Append(DescribeKind(message.Kind));
            }

            if (messages.Count > shown)
            {
                builder.Append($",+{messages.Count - shown}");
            }

            return builder.ToString();
        }

        private static char DescribeKind(ChatMessage.ChatMessageKind kind)
        {
            return kind switch
            {
                ChatMessage.ChatMessageKind.User => 'U',
                ChatMessage.ChatMessageKind.Assistant => 'A',
                ChatMessage.ChatMessageKind.System => 'S',
                ChatMessage.ChatMessageKind.Error => 'E',
                ChatMessage.ChatMessageKind.Tool => 'T',
                _ => '?'
            };
        }

        private static void ApplyFinalRemoteAssistantContent(
            ChatMessage existingMessage,
            ChatMessage incomingMessage,
            bool wasUnindexed)
        {
            if (existingMessage.Kind != ChatMessage.ChatMessageKind.Assistant ||
                incomingMessage.Kind != ChatMessage.ChatMessageKind.Assistant)
            {
                return;
            }

            var incomingContent = NormalizeMessageContent(incomingMessage.Content);
            if (string.IsNullOrWhiteSpace(incomingContent))
            {
                return;
            }

            var existingContent = NormalizeMessageContent(existingMessage.Content);
            if (string.Equals(existingContent, incomingContent, StringComparison.Ordinal))
            {
                return;
            }

            if (wasUnindexed)
            {
                var existingRawContent = existingMessage.Content ?? string.Empty;
                var incomingRawContent = incomingMessage.Content ?? string.Empty;
                if (!string.IsNullOrEmpty(existingRawContent) &&
                    incomingRawContent.StartsWith(existingRawContent, StringComparison.Ordinal))
                {
                    existingMessage.AppendContent(incomingRawContent[existingRawContent.Length..]);
                }

                return;
            }

            // Force synchronous reparse to ensure MessageParts are updated before returning.
            // AppendContent uses async reparse which can leave MessageParts stale.
            existingMessage.ForceSyncReparse();

            if (string.IsNullOrWhiteSpace(existingContent) ||
                incomingContent.StartsWith(existingContent, StringComparison.Ordinal))
            {
                existingMessage.Content = incomingMessage.Content;
            }
        }

        // FindCompatibleRemoteMessageWindow used to slide a contiguous window over the
        // incoming transcript. It was replaced by TryAlignExistingOntoIncoming, which
        // covers the same cases and also the one it could not: a message inserted between
        // two the client already shows.

        private static bool AreCompatibleRemoteMessages(ChatMessage existingMessage, ChatMessage incomingMessage)
        {
            if (existingMessage == null || incomingMessage == null)
            {
                AutomatonDebug.LogWarning($"[MERGECMP] AreCompatibleRemoteMessages: null arg existing={existingMessage != null} incoming={incomingMessage != null}");
                return false;
            }

            if (existingMessage.Kind != incomingMessage.Kind)
            {
                AutomatonDebug.LogWarning($"[MERGECMP] reject: KIND mismatch existing.Kind={existingMessage.Kind} incoming.Kind={incomingMessage.Kind} existing.MessageIndex={existingMessage.MessageIndex} incoming.MessageIndex={incomingMessage.MessageIndex}");
                return false;
            }

            if (existingMessage.MessageIndex >= 0)
            {
                // Numbers estimated from a paged slice move with the slice's size (11:51,
                // 29 Oct 2026: the same bubble was #281 in a 100-entry slice and #191 in a
                // 200-entry one), so only exact numbers can veto a match. The content check
                // below still applies either way.
                var indicesComparable = !existingMessage.MessageIndexIsApproximate && !incomingMessage.MessageIndexIsApproximate;
                if (indicesComparable && incomingMessage.MessageIndex != existingMessage.MessageIndex)
                {
                    AutomatonDebug.LogWarning($"[MERGECMP] reject: INDEXED INDEX mismatch kind={existingMessage.Kind} existing.MessageIndex={existingMessage.MessageIndex} incoming.MessageIndex={incomingMessage.MessageIndex}");
                    return false;
                }

                var existingNormIdx = NormalizeMessageContent(existingMessage.Content);
                var incomingNormIdx = NormalizeMessageContent(incomingMessage.Content);
                if (string.Equals(existingNormIdx, incomingNormIdx, StringComparison.Ordinal))
                {
                    LogNormalizationAbsorbedDifference("INDEXED EXACT", existingMessage, incomingMessage);
                    return true;
                }

                LogMergeContentDivergence("INDEXED EXACT", existingMessage, incomingMessage, existingNormIdx, incomingNormIdx);
                return false;
            }

            var existingContent = NormalizeMessageContent(existingMessage.Content);
            var incomingContent = NormalizeMessageContent(incomingMessage.Content);
            if (string.Equals(existingContent, incomingContent, StringComparison.Ordinal))
            {
                LogNormalizationAbsorbedDifference("UNINDEXED EXACT", existingMessage, incomingMessage);
                return true;
            }

            if (existingMessage.Kind != ChatMessage.ChatMessageKind.Assistant)
            {
                LogMergeContentDivergence("UNINDEXED NON-ASSISTANT", existingMessage, incomingMessage, existingContent, incomingContent);
                return false;
            }

            if (string.IsNullOrWhiteSpace(existingContent) || string.IsNullOrWhiteSpace(incomingContent))
            {
                return true;
            }

            if (incomingContent.StartsWith(existingContent, StringComparison.Ordinal) ||
                existingContent.StartsWith(incomingContent, StringComparison.Ordinal))
            {
                return true;
            }

            LogMergeContentDivergence("UNINDEXED ASSISTANT PREFIX", existingMessage, incomingMessage, existingContent, incomingContent);
            return false;
        }

        private static void LogMergeContentDivergence(string branch, ChatMessage existingMessage, ChatMessage incomingMessage, string existingNorm, string incomingNorm)
        {
            var firstDiff = -1;
            var common = Math.Min(existingNorm.Length, incomingNorm.Length);
            for (var i = 0; i < common; i++)
            {
                if (existingNorm[i] != incomingNorm[i])
                {
                    firstDiff = i;
                    break;
                }
            }

            if (firstDiff < 0 && existingNorm.Length != incomingNorm.Length)
            {
                firstDiff = common;
            }

            string ExtractWindow(string source, int center, int radius)
            {
                if (string.IsNullOrEmpty(source))
                {
                    return string.Empty;
                }

                var start = Math.Max(0, center - radius);
                var end = Math.Min(source.Length, center + radius);
                var snippet = source.Substring(start, end - start);
                return snippet
                    .Replace("\\", "\\\\", StringComparison.Ordinal)
                    .Replace("\n", "\\n", StringComparison.Ordinal)
                    .Replace("\r", "\\r", StringComparison.Ordinal)
                    .Replace("\t", "\\t", StringComparison.Ordinal);
            }

            var radius = 40;
            var center = firstDiff < 0 ? Math.Max(existingNorm.Length, incomingNorm.Length) - 1 : firstDiff;
            var existingWindow = ExtractWindow(existingNorm, center, radius);
            var incomingWindow = ExtractWindow(incomingNorm, center, radius);
            var existingTail = ExtractWindow(existingNorm, Math.Max(0, existingNorm.Length - 1), radius);
            var incomingTail = ExtractWindow(incomingNorm, Math.Max(0, incomingNorm.Length - 1), radius);

            // The decisive line carries the [RECONCILE] tag as well, so one grep for
            // [RECONCILE] returns the whole reset story - the merge decision and the
            // divergence that forced it. Without it this line is only reachable by
            // knowing to grep [MERGECMP] separately.
            var tag = string.Equals(branch, "RECONCILE", StringComparison.Ordinal)
                ? "[MERGECMP] [RECONCILE]"
                : "[MERGECMP]";

            // Tool chrome and model prose fail for different reasons and want different
            // fixes, so name which one this was rather than leaving it to be read off
            // the snippets.
            var inToolBlock = IsInsideToolCallBlock(existingNorm, center) ||
                              IsInsideToolCallBlock(incomingNorm, center);

            AutomatonDebug.LogWarning(
                $"{tag} reject: {branch} kind={existingMessage.Kind} existing.MessageIndex={existingMessage.MessageIndex} incoming.MessageIndex={incomingMessage.MessageIndex} existing.Len={existingNorm.Length} incoming.Len={incomingNorm.Length} firstDiff={firstDiff} inToolBlock={inToolBlock} existing@diff='{existingWindow}' incoming@diff='{incomingWindow}' existing.tail='{existingTail}' incoming.tail='{incomingTail}'");
        }

        /// <summary>
        /// Whether <paramref name="index"/> falls inside a &lt;toolcall&gt; block, i.e. the
        /// difference at that point is tool chrome rather than anything the model said.
        /// That distinction is what the 29 Aug 2026 reset turned on.
        /// </summary>
        private static bool IsInsideToolCallBlock(string content, int index)
        {
            if (string.IsNullOrEmpty(content))
            {
                return false;
            }

            if (index < 0 || index >= content.Length)
            {
                return false;
            }

            var open = content.LastIndexOf("<toolcall>", index, StringComparison.OrdinalIgnoreCase);
            if (open < 0)
            {
                return false;
            }

            var close = content.LastIndexOf("</toolcall>", index, StringComparison.OrdinalIgnoreCase);
            return close < open;
        }

        /// <summary>
        /// Logs the case the tool-progress normalization exists for: the raw contents differ,
        /// normalization made them equal, and a message that would have forced a full
        /// ReplaceAll now merges in place. Whitespace-only absorption is deliberately not
        /// logged - the normalizer has always done that and it happens on nearly every
        /// stream-final compare.
        /// </summary>
        private static void LogNormalizationAbsorbedDifference(
            string branch,
            ChatMessage existingMessage,
            ChatMessage incomingMessage)
        {
            if (existingMessage == null || incomingMessage == null)
            {
                AutomatonDebug.LogWarning($"[MERGECMP] LogNormalizationAbsorbedDifference: null arg existing={existingMessage != null} incoming={incomingMessage != null}");
                return;
            }

            var existingRaw = (existingMessage.Content ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal);
            var incomingRaw = (incomingMessage.Content ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal);
            if (string.Equals(existingRaw, incomingRaw, StringComparison.Ordinal))
            {
                return;
            }

            var existingProgress = ToolProgressBlockRegex.Match(existingRaw);
            var incomingProgress = ToolProgressBlockRegex.Match(incomingRaw);
            if (!existingProgress.Success && !incomingProgress.Success)
            {
                return;
            }

            if (string.Equals(existingProgress.Value, incomingProgress.Value, StringComparison.Ordinal))
            {
                return;
            }

            var existingBlock = existingProgress.Value.Replace("\n", "\\n", StringComparison.Ordinal);
            var incomingBlock = incomingProgress.Value.Replace("\n", "\\n", StringComparison.Ordinal);

            AutomatonDebug.Log(
                $"[MERGECMP] [RECONCILE] absorbed: TOOLPROGRESS branch={branch} kind={existingMessage.Kind} existing.MessageIndex={existingMessage.MessageIndex} incoming.MessageIndex={incomingMessage.MessageIndex} existing='{existingBlock}' incoming='{incomingBlock}'");
        }

        /// Emits a single decisive `[RECONCILE]` line at the point we fall back to
        /// ReplaceAll (the "Reconciling conversation with server..." overlay). The
        /// per-window `[MERGECMP] reject` lines are noisy — TryAlignExistingOntoIncoming
        /// logs a reject for every candidate alignment it probes — so they don't
        /// tell you which divergence actually forced the rebuild. This re-runs the
        /// same compatibility logic against the latest (most-likely) alignment and
        /// reports the first message that genuinely diverges, so the cause is
        /// greppable as a single line in the syslog overlay.
        private static void LogReconcileFallbackCause(ChatSessionState session, IReadOnlyList<ChatMessage> incomingMessages)
        {
            // Local notices are excluded here for the same reason the merge excludes them:
            // reporting a mismatch against a message the host has never seen names the
            // symptom rather than the cause.
            var existing = new List<ChatMessage>();
            foreach (var position in CollectSyncablePositions(session.Messages))
            {
                existing.Add(session.Messages[position]);
            }

            AutomatonDebug.LogInfo(
                $"[RECONCILE] fallback diagnosis: sessionKey={session.Key} visible={session.Messages.Count} syncable={existing.Count} incoming={incomingMessages.Count}");

            if (incomingMessages.Count < existing.Count)
            {
                AutomatonDebug.LogWarning(
                    $"[RECONCILE] fallback ReplaceAll cause=SHORTER_TRANSCRIPT existingCount={existing.Count} incomingCount={incomingMessages.Count} sessionKey={session.Key}");
                return;
            }

            // Align existing onto the tail of incoming — the same window the merge
            // aligner prefers (TryAlignExistingOntoIncoming matches from the end first). This is a
            // contiguous view of a merge that now tolerates insertions, so treat it as a hint
            // to the first divergence, not as the alignment the merge actually attempted.
            var startIndex = incomingMessages.Count - existing.Count;
            for (var i = 0; i < existing.Count; i++)
            {
                var e = existing[i];
                var inc = incomingMessages[startIndex + i];

                if (e.Kind != inc.Kind)
                {
                    AutomatonDebug.LogWarning(
                        $"[RECONCILE] fallback ReplaceAll cause=KIND_MISMATCH atMessage={i} existing.Kind={e.Kind} incoming.Kind={inc.Kind} existingCount={existing.Count} incomingCount={incomingMessages.Count} sessionKey={session.Key}");
                    return;
                }

                var en = NormalizeMessageContent(e.Content);
                var cn = NormalizeMessageContent(inc.Content);
                if (string.Equals(en, cn, StringComparison.Ordinal))
                {
                    continue;
                }

                // Assistant content is allowed to differ as long as one is a prefix
                // of the other (streaming tail still arriving) — mirrors AreCompatibleRemoteMessages.
                if (e.Kind == ChatMessage.ChatMessageKind.Assistant &&
                    (string.IsNullOrWhiteSpace(en) || string.IsNullOrWhiteSpace(cn) ||
                     cn.StartsWith(en, StringComparison.Ordinal) || en.StartsWith(cn, StringComparison.Ordinal)))
                {
                    continue;
                }

                AutomatonDebug.LogWarning(
                    $"[RECONCILE] fallback ReplaceAll cause=CONTENT_DIVERGE atMessage={i} kind={e.Kind} existingCount={existing.Count} incomingCount={incomingMessages.Count} sessionKey={session.Key}");
                LogMergeContentDivergence("RECONCILE", e, inc, en, cn);
                return;
            }

            // No per-message divergence at the latest alignment — the merge failed
            // to find any compatible window (ordering/insertion shift), not a content edit.
            AutomatonDebug.LogWarning(
                $"[RECONCILE] fallback ReplaceAll cause=NO_COMPATIBLE_WINDOW existingCount={existing.Count} incomingCount={incomingMessages.Count} sessionKey={session.Key}");
        }

        private static readonly Regex ConsecutiveNewlinesRegex = new("\n{2,}", RegexOptions.Compiled);

        /// <summary>
        /// The live tool-progress block <see cref="ChatMessage"/> maintains while a turn is
        /// running - <c>&lt;toolcall&gt;[called tool(s): N]\ncurrent: &lt;one-liner&gt;&lt;/toolcall&gt;</c>.
        /// Both the count and the one-liner are rewritten in place on every tool entry, so the
        /// same message legitimately carries a different block on the client than in the host's
        /// persisted copy, purely because of when each was captured.
        /// See ChatMessage.BuildToolCountBlock.
        /// </summary>
        private static readonly Regex ToolProgressBlockRegex = new(
            @"<toolcall>\[called tool\(s\): \d+\](?:\ncurrent:[^\n]*)?</toolcall>",
            RegexOptions.Compiled);

        private const string ToolProgressPlaceholder = "<toolcall>[called tool(s)]</toolcall>";

        private static string NormalizeMessageContent(string content)
        {
            // Persist-time normalization on the master collapses runs of `\n`
            // to a single `\n` (e.g. `\n\n</think>` becomes `\n</think>`).
            // Apply the same collapse on both sides of the merge comparator so
            // whitespace-only differences between the streamed bytes and the
            // re-fetched persisted content do not break the prefix check and
            // trigger a needless ReplaceAll + scroll-to-top.
            var normalized = (content ?? string.Empty)
                .Replace("\r\n", "\n", StringComparison.Ordinal);
            normalized = ConsecutiveNewlinesRegex.Replace(normalized, "\n");

            // Neutralise the live tool-progress block. It is a rendering of in-flight UI
            // state, not conversational content, so a client that has seen one more tool
            // entry than the host had persisted would otherwise look like an edited message
            // and force a full ReplaceAll. This was the confirmed cause of the 29 Aug 2026
            // reset: existing "[called tool(s): 3]" against incoming "[called tool(s): 2]",
            // byte-identical either side of that digit.
            normalized = ToolProgressBlockRegex.Replace(normalized, ToolProgressPlaceholder);
            return normalized.Trim();
        }

        private List<ChatMessage> BuildRemoteTranscriptMessages(IEnumerable<RemoteConversationTranscriptMessage> transcriptMessages, int startIndex = 1)
        {
            var messages = new List<ChatMessage>();
            ChatMessage? currentAssistantMessage = null;

            foreach (var message in transcriptMessages)
            {
                if (string.Equals(message.Role, "system", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (string.Equals(message.Role, "user", StringComparison.OrdinalIgnoreCase))
                {
                    // Carry the files the message was sent with. A local chat is
                    // answered through this same protocol, so without this every
                    // conversation loses its images as soon as it is rebuilt.
                    var userMsg = ChatMessage.UserMessage(
                        message.Content,
                        BuildAttachmentViewsFromTranscript(message.Attachments));
                    messages.Add(userMsg);
                    currentAssistantMessage = null;
                    continue;
                }

                if (string.Equals(message.Role, "assistant", StringComparison.OrdinalIgnoreCase))
                {
                    // Role replies are stored as assistant messages so the model sees
                    // them, but they must not be merged into the preceding assistant
                    // bubble — they are a different speaker and get their own label.
                    if (TryParseRoleTranscriptMessage(message.Content, out var parsedRoleName, out var parsedRoleBody))
                    {
                        var roleMsg = ChatMessage.RoleAssistantMessage(parsedRoleName, parsedRoleBody);
                        messages.Add(roleMsg);
                        currentAssistantMessage = null;
                        continue;
                    }

                    var createdAssistantMessage = false;
                    if (currentAssistantMessage == null)
                    {
                        currentAssistantMessage = ChatMessage.AssistantMessage(string.Empty);
                        messages.Add(currentAssistantMessage);
                        createdAssistantMessage = true;
                    }

                    AppendAssistantMessageContent(currentAssistantMessage, new Message
                    {
                        Id = message.Id,
                        Role = message.Role,
                        Content = message.Content,
                        Parts = message.Parts ?? []
                    });

                    if (createdAssistantMessage &&
                        string.IsNullOrWhiteSpace(currentAssistantMessage.Content) &&
                        !currentAssistantMessage.HasToolEntries)
                    {
                        messages.Remove(currentAssistantMessage);
                        currentAssistantMessage = null;
                    }

                    continue;
                }

                if (string.Equals(message.Role, "tool", StringComparison.OrdinalIgnoreCase))
                {
                    var toolName = message.Parts?.FirstOrDefault()?.Tool ?? "unknown";
                    if (currentAssistantMessage == null)
                    {
                        currentAssistantMessage = GetOrCreateAssistantUiMessage(messages);
                    }
                    currentAssistantMessage.AddToolEntry(CreateToolResultActivityEntry(toolName, new ToolResult
                    {
                        Title = toolName,
                        Output = message.Content
                    }));
                    continue;
                }

                messages.Add(ChatMessage.SystemMessage($"{message.Role}: {message.Content}", isLocalOnly: false));
                currentAssistantMessage = null;
            }

            NumberVisibleMessages(messages, startIndex);
            return messages;
        }

        /// <summary>
        /// Numbers the bubbles that were actually built, rather than the transcript entries
        /// behind them.
        ///
        /// The two counts are not the same and never were: the system prompt and tool
        /// results produce no bubble, consecutive assistant entries merge into one, and an
        /// assistant entry that turns out to be empty is dropped again. Numbering as the
        /// transcript was walked meant a bubble could carry a number several higher than its
        /// own position and a total counting things that are never drawn - "#2 of 6" on the
        /// last of three bubbles. The label sits on a bubble, so it counts bubbles.
        ///
        /// <paramref name="startIndex"/> carries the offset when the host returned only the
        /// latest slice of a long conversation. It is derived from transcript entries, so on
        /// a paged conversation it is an upper bound on the bubbles above rather than an
        /// exact count; with the whole conversation present - the ordinary case - it is 1
        /// and the numbering is exact.
        /// </summary>
        internal static void NumberVisibleMessages(List<ChatMessage> messages, int startIndex)
        {
            if (messages == null)
            {
                AutomatonDebug.LogError("NumberVisibleMessages: messages is null");
                return;
            }

            // Local-only notices are not part of the conversation, so they are left
            // unnumbered - MessageIndex of -1 renders as no label at all.
            var numbered = new List<ChatMessage>(messages.Count);
            foreach (var message in messages)
            {
                if (message == null || message.IsLocalOnly)
                {
                    continue;
                }

                numbered.Add(message);
            }

            var total = startIndex - 1 + numbered.Count;
            var approximate = startIndex > 1;
            for (var index = 0; index < numbered.Count; index++)
            {
                numbered[index].MessageIndex = startIndex + index;
                numbered[index].MessageIndexTotal = total;
                numbered[index].MessageIndexIsApproximate = approximate;
            }

            AutomatonDebug.Log($"NumberVisibleMessages: numbered {numbered.Count} bubble(s) of {messages.Count} visible from {startIndex}, total={total}");
        }

        /// <summary>
        /// Recognises the "[Role: Name]" prefix that <see cref="RoleExecutionService.FormatRoleContent"/>
        /// writes, so a role reply loaded from a transcript renders the same way it did
        /// when it was first generated.
        /// </summary>
        private static bool TryParseRoleTranscriptMessage(string? content, out string roleName, out string body)
        {
            roleName = string.Empty;
            body = string.Empty;

            if (string.IsNullOrWhiteSpace(content))
            {
                return false;
            }

            const string prefix = "[Role: ";
            if (!content.StartsWith(prefix, StringComparison.Ordinal))
            {
                return false;
            }

            var closingIndex = content.IndexOf(']', prefix.Length);
            if (closingIndex <= prefix.Length)
            {
                return false;
            }

            roleName = content[prefix.Length..closingIndex];
            body = content[(closingIndex + 1)..].TrimStart('\r', '\n');
            return true;
        }

        private static ChatMessage GetOrCreateAssistantUiMessage(List<ChatMessage> messages)
        {
            if (messages.Count > 0)
            {
                var last = messages[^1];
                if (last.Kind == ChatMessage.ChatMessageKind.Assistant)
                {
                    return last;
                }
            }

            var assistant = ChatMessage.AssistantMessage(string.Empty);
            messages.Add(assistant);
            return assistant;
        }
}
