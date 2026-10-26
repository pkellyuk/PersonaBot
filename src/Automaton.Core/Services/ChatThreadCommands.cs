using System;
using System.Collections.Generic;
using System.Linq;

namespace Automaton.Core.Services;

/// <summary>One chat as <see cref="ChatThreadCommands"/> reports it.</summary>
public sealed record ChatThreadSummary(
    string ThreadId,
    string Name,
    string ProjectId,
    string ProjectName,
    string ProjectPath,
    string StateId,
    bool IsArchived,
    string? ArchivedAt,
    string LastModifiedAt);

/// <summary>Outcome of a rename, archive or restore.</summary>
public sealed record ChatThreadCommandResult(bool Changed, string Message, ChatThreadSummary? Thread);

/// <summary>
/// Renames, archives and restores the chats this device owns, for callers that are
/// not the UI - the manage_chats tool above all, which reaches other devices by
/// running itself there through the tool_invoke RPC, so this only ever acts on the
/// local database.
/// </summary>
/// <remarks>
/// <para>
/// Each change writes the row, then raises the event the UI already listens to for
/// the same change arriving from a peer. The UI holds the tree in memory and saves
/// it back over the table, so a change it was not told about would be undone by its
/// next save. Last comes <see cref="SystemEvents.RaiseProjectTreeChanged"/>, which
/// publishes a fresh tree snapshot so peers' sidebars follow.
/// </para>
/// <para>
/// Archiving hides a chat and keeps it whole: its row, state and messages stay
/// as they were, and restoring is clearing the flag. It is not the archive that
/// clearing a chat makes of its content, which lives in ConversationState.
/// </para>
/// </remarks>
public sealed class ChatThreadCommands
{
    private readonly ConfigDatabase _database;

    public ChatThreadCommands(ConfigDatabase database)
    {
        AutomatonDebug.Log("ChatThreadCommands: Constructor entry");

        _database = database ?? throw new ArgumentNullException(nameof(database));

        AutomatonDebug.Log("ChatThreadCommands: Constructor exit");
    }

    /// <summary>The instance over the app's own database.</summary>
    public static ChatThreadCommands Default => new(ConfigDatabase.Instance);

    /// <summary>
    /// This device's chats, newest first, optionally only one project's (matched by
    /// id or name) and optionally with the archived ones.
    /// </summary>
    public IReadOnlyList<ChatThreadSummary> List(bool includeArchived, bool archivedOnly = false, string? project = null)
    {
        AutomatonDebug.Log($"ChatThreadCommands.List: Entry - includeArchived={includeArchived}, archivedOnly={archivedOnly}, project={project}");

        IEnumerable<ChatThreadSummary> threads = _database
            .GetAllThreads(includeArchived || archivedOnly)
            .Select(ToSummary);

        if (archivedOnly)
        {
            threads = threads.Where(thread => thread.IsArchived);
        }

        if (!string.IsNullOrWhiteSpace(project))
        {
            var wanted = project.Trim();
            threads = threads.Where(thread =>
                string.Equals(thread.ProjectId, wanted, StringComparison.OrdinalIgnoreCase)
                || string.Equals(thread.ProjectName, wanted, StringComparison.OrdinalIgnoreCase));
        }

        var result = threads.ToList();
        AutomatonDebug.Log($"ChatThreadCommands.List: Exit - {result.Count} chat(s)");
        return result;
    }

    /// <summary>
    /// Finds one chat by thread id, state id or exact name (ignoring case), archived
    /// chats included. A name shared by several chats is refused rather than guessed,
    /// since the caller is about to change whichever one comes back.
    /// </summary>
    /// <exception cref="InvalidOperationException">No chat, or more than one, matches.</exception>
    public ChatThreadSummary Resolve(string chat, string? project = null)
    {
        AutomatonDebug.Log($"ChatThreadCommands.Resolve: Entry - chat={chat}, project={project}");

        if (string.IsNullOrWhiteSpace(chat))
        {
            throw new ArgumentException("A chat id or name is required.", nameof(chat));
        }

        var wanted = chat.Trim();
        var all = List(includeArchived: true, project: project);

        var byId = all.FirstOrDefault(thread =>
            string.Equals(thread.ThreadId, wanted, StringComparison.OrdinalIgnoreCase)
            || string.Equals(thread.StateId, wanted, StringComparison.OrdinalIgnoreCase));
        if (byId != null)
        {
            AutomatonDebug.Log($"ChatThreadCommands.Resolve: Exit - matched by id {byId.ThreadId}");
            return byId;
        }

        var byName = all
            .Where(thread => string.Equals(thread.Name, wanted, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (byName.Count == 1)
        {
            AutomatonDebug.Log($"ChatThreadCommands.Resolve: Exit - matched by name {byName[0].ThreadId}");
            return byName[0];
        }

        if (byName.Count > 1)
        {
            var candidates = string.Join("; ", byName.Select(thread =>
                $"{thread.ThreadId} ({thread.ProjectName}{(thread.IsArchived ? ", archived" : string.Empty)})"));
            AutomatonDebug.Log($"ChatThreadCommands.Resolve: Exit - '{wanted}' is ambiguous, {byName.Count} matches");
            throw new InvalidOperationException(
                $"{byName.Count} chats are called '{wanted}'. Name one by its id, or give the project: {candidates}");
        }

        AutomatonDebug.Log($"ChatThreadCommands.Resolve: Exit - no chat matches '{wanted}'");
        throw new InvalidOperationException(
            $"No chat on this device has the id or name '{wanted}'{(string.IsNullOrWhiteSpace(project) ? string.Empty : $" in project '{project}'")}. Use the list action to see them.");
    }

    /// <summary>Renames <paramref name="thread"/>.</summary>
    public ChatThreadCommandResult Rename(ChatThreadSummary thread, string newName)
    {
        AutomatonDebug.Log($"ChatThreadCommands.Rename: Entry - threadId={thread?.ThreadId}, newName={newName}");

        if (thread == null)
        {
            throw new ArgumentNullException(nameof(thread));
        }

        var trimmed = newName?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            throw new ArgumentException("A chat needs a name.", nameof(newName));
        }

        if (string.Equals(thread.Name, trimmed, StringComparison.Ordinal))
        {
            AutomatonDebug.Log("ChatThreadCommands.Rename: Exit - name unchanged");
            return new ChatThreadCommandResult(false, $"The chat is already called '{trimmed}'.", thread);
        }

        if (!_database.RenameThread(thread.ThreadId, trimmed))
        {
            AutomatonDebug.LogWarning($"ChatThreadCommands.Rename: Exit - thread {thread.ThreadId} vanished before the rename");
            throw new InvalidOperationException($"The chat '{thread.Name}' is no longer on this device.");
        }

        SystemEvents.RaiseRemoteThreadRenamed(new RemoteThreadRenamedEventInfo(thread.ProjectId, thread.ThreadId, trimmed));
        SystemEvents.RaiseProjectTreeChanged();

        var updated = Reload(thread);
        AutomatonDebug.Log($"ChatThreadCommands.Rename: Exit - '{thread.Name}' is now '{trimmed}'");
        return new ChatThreadCommandResult(true, $"Renamed '{thread.Name}' to '{trimmed}'.", updated);
    }

    /// <summary>Archives <paramref name="thread"/>, or restores it when <paramref name="archived"/> is false.</summary>
    public ChatThreadCommandResult SetArchived(ChatThreadSummary thread, bool archived)
    {
        AutomatonDebug.Log($"ChatThreadCommands.SetArchived: Entry - threadId={thread?.ThreadId}, archived={archived}");

        if (thread == null)
        {
            throw new ArgumentNullException(nameof(thread));
        }

        if (thread.IsArchived == archived)
        {
            AutomatonDebug.Log("ChatThreadCommands.SetArchived: Exit - already in that state");
            return new ChatThreadCommandResult(
                false,
                archived ? $"'{thread.Name}' is already archived." : $"'{thread.Name}' is not archived.",
                thread);
        }

        if (!_database.SetThreadArchived(thread.ThreadId, archived))
        {
            AutomatonDebug.LogWarning($"ChatThreadCommands.SetArchived: Exit - thread {thread.ThreadId} vanished first");
            throw new InvalidOperationException($"The chat '{thread.Name}' is no longer on this device.");
        }

        SystemEvents.RaiseThreadArchiveChanged(new ThreadArchiveChangedEventInfo(thread.ProjectId, thread.ThreadId, archived));
        SystemEvents.RaiseProjectTreeChanged();

        var updated = Reload(thread);
        AutomatonDebug.Log($"ChatThreadCommands.SetArchived: Exit - '{thread.Name}' archived={archived}");
        return new ChatThreadCommandResult(
            true,
            archived
                ? $"Archived '{thread.Name}' in {thread.ProjectName}. It is out of the chat lists, nothing in it is lost, and restore brings it back."
                : $"Restored '{thread.Name}' to {thread.ProjectName}.",
            updated);
    }

    private ChatThreadSummary Reload(ChatThreadSummary thread)
    {
        var row = _database.GetThread(thread.ThreadId);
        return row == null ? thread : ToSummary(row);
    }

    private static ChatThreadSummary ToSummary(Dictionary<string, object?> row)
    {
        return new ChatThreadSummary(
            ThreadId: row["Id"] as string ?? string.Empty,
            Name: row["Name"] as string ?? "(chat)",
            ProjectId: row["ProjectId"] as string ?? string.Empty,
            ProjectName: row.TryGetValue("ProjectName", out var projectName) ? projectName as string ?? "(project)" : "(project)",
            ProjectPath: row.TryGetValue("ProjectPath", out var projectPath) ? projectPath as string ?? string.Empty : string.Empty,
            StateId: row["StateFilePath"] as string ?? string.Empty,
            IsArchived: ConfigDatabase.IsThreadRowArchived(row),
            ArchivedAt: row.TryGetValue("ArchivedAt", out var archivedAt) ? archivedAt as string : null,
            LastModifiedAt: row["LastModifiedAt"] as string ?? string.Empty);
    }
}
