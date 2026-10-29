using System;
using System.Collections.Generic;
using System.Linq;
using Automaton.Core.Models;

namespace Automaton.Core.Services;

/// <summary>
/// Finds which chat a stored conversation belongs to. Search results know a conversation by its
/// ConversationState row (the state id); the tree knows a chat by its thread and project. The
/// Threads table holds both - its StateFilePath is the state id - so this is a lookup, not a
/// guess from the path's shape.
/// </summary>
public static class ChatLocator
{
    /// <summary>
    /// The chat behind each of <paramref name="stateIds"/>, archived chats included, keyed by
    /// the state id as given. A state id with no chat (the Director, a dream, the archive left
    /// by clearing a chat) is absent from the result.
    /// </summary>
    public static Dictionary<string, ChatLocation> FindByStateIds(ConfigDatabase database, IEnumerable<string> stateIds)
    {
        if (database == null)
        {
            throw new ArgumentNullException(nameof(database));
        }

        var found = new Dictionary<string, ChatLocation>(StringComparer.Ordinal);
        if (stateIds == null)
        {
            return found;
        }

        var wanted = stateIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        AutomatonDebug.Log($"ChatLocator.FindByStateIds: Entry - {wanted.Count} state id(s)");
        if (wanted.Count == 0)
        {
            AutomatonDebug.Log("ChatLocator.FindByStateIds: Exit - nothing to find");
            return found;
        }

        // A few hundred rows at most; one read beats a query per id.
        var byKey = new Dictionary<string, ChatLocation>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in database.GetAllThreads(includeArchived: true))
        {
            var statePath = row.TryGetValue("StateFilePath", out var path) ? path as string : null;
            var threadId = row["Id"] as string;
            var projectId = row["ProjectId"] as string;
            if (string.IsNullOrWhiteSpace(statePath) || string.IsNullOrWhiteSpace(threadId) || string.IsNullOrWhiteSpace(projectId))
            {
                continue;
            }

            byKey[NormalizeKey(statePath)] = new ChatLocation
            {
                ThreadId = threadId,
                ProjectId = projectId,
                Name = row["Name"] as string ?? "(chat)",
                ProjectName = row.TryGetValue("ProjectName", out var projectName) ? projectName as string : null,
                IsArchived = ConfigDatabase.IsThreadRowArchived(row)
            };
        }

        foreach (var stateId in wanted)
        {
            if (byKey.TryGetValue(NormalizeKey(stateId), out var location))
            {
                found[stateId] = location;
            }
        }

        AutomatonDebug.Log($"ChatLocator.FindByStateIds: Exit - {found.Count} of {wanted.Count} are chats");
        return found;
    }

    /// <summary>The state id with its separators made one kind, so a path written either way matches.</summary>
    private static string NormalizeKey(string stateId)
    {
        return stateId.Trim().Replace('/', '\\');
    }
}
