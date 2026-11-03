using Automaton.Core.Models;
using Automaton.Core.Models.Goals;

namespace Automaton.Core.Services.Goals;

/// <summary>
/// Where a chat's work actually lives: the working folder of the goal it is on.
///
/// A chat's own directory is often not that - a projectless chat sits in the user's home folder
/// while its goal works in a game's repository - so anything that wants to look at the work
/// (a Code Critic role reading the pending git changes) asks here first. The goal is chosen as
/// the goal status readout chooses it (<see cref="GoalDigestBuilder"/>): the goal the chat is
/// bound to, otherwise the only active goal in the project.
/// </summary>
public static class GoalChatFolder
{
    /// <summary>The goal's working folder when it exists on this machine, otherwise null.</summary>
    public static string? Resolve(GoalTrackingService service, string? projectId, string? sessionId)
    {
        if (service == null)
        {
            throw new ArgumentNullException(nameof(service));
        }

        var goal = ResolveGoal(service, projectId, sessionId)?.Goal;
        if (goal == null)
        {
            return null;
        }

        var folder = goal.WorkingFolder?.Trim();
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            AutomatonDebug.Log($"GoalChatFolder.Resolve: goal {goal.Id} has no working folder on this machine ('{folder}')");
            return null;
        }

        AutomatonDebug.Log($"GoalChatFolder.Resolve: chat {sessionId ?? "(none)"} -> goal {goal.Id} folder {folder}");
        return folder;
    }

    /// <summary>
    /// The goal a chat is on: the one it is bound to, or the project's only active goal. A bound
    /// chat's goal decides its project, so a projectless chat still finds the goal it works on.
    /// </summary>
    public static GoalHeader? ResolveGoal(GoalTrackingService service, string? projectId, string? sessionId)
    {
        if (service == null)
        {
            throw new ArgumentNullException(nameof(service));
        }

        // A chat bound to a goal works in that goal's project, whatever folder the chat itself
        // sits in: the Exile chat (29 Sep 2026) lives in the home-folder project but its goal is
        // in "exile-game", and looking in the chat's own project found no goal at all.
        var boundProjectId = string.IsNullOrWhiteSpace(sessionId) ? null : service.GetBoundProjectId(sessionId!);
        if (!string.IsNullOrWhiteSpace(boundProjectId))
        {
            projectId = boundProjectId;
        }

        if (string.IsNullOrWhiteSpace(projectId))
        {
            AutomatonDebug.Log($"GoalChatFolder.ResolveGoal: chat {sessionId ?? "(none)"} has no project and no goal binding - no goal");
            return null;
        }

        var caller = GoalCaller.ForSystem(projectId);
        var active = service.ListGoals(caller, GoalStatus.Active)
            .Concat(service.ListGoals(caller, GoalStatus.Blocked))
            .ToList();
        var boundId = string.IsNullOrWhiteSpace(sessionId) ? null : service.GetBinding(sessionId!);

        var header = active.FirstOrDefault(candidate => string.Equals(candidate.Goal.Id, boundId, StringComparison.OrdinalIgnoreCase))
            ?? (active.Count == 1 ? active[0] : null);
        if (header == null)
        {
            AutomatonDebug.Log($"GoalChatFolder.ResolveGoal: chat {sessionId ?? "(none)"} in project {projectId} - no single goal ({active.Count} active, bound={boundId ?? "none"})");
            return null;
        }

        AutomatonDebug.Log($"GoalChatFolder.ResolveGoal: chat {sessionId ?? "(none)"} -> goal {header.Goal.Id}");
        return header;
    }
}
