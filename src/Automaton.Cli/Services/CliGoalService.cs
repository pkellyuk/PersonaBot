using System.Text.Json;
using Automaton.Core.Models;
using Automaton.Core.Models.Goals;
using Automaton.Core.Services;
using Automaton.Core.Services.Goals;

namespace Automaton.Cli.Services;

/// <summary>Human CLI operations use the transactional shared service, never flattened legacy saves.</summary>
internal sealed class CliGoalService
{
    internal GoalTrackingService Tracking { get; } = new();
    internal GoalCaller Caller(string project) => GoalCaller.ForHuman(new CliWorkspaceService().ResolveProject(project).Id);
    internal List<GoalHeader> List(string project)
    {
        List<GoalHeader> result = [];
        // The shared reader first lists ids, then reads each goal's children.
        // Keep one snapshot so a concurrent delete cannot invalidate that list.
        ConfigDatabase.Instance.ExecuteInTransaction((_, _) => result = Tracking.ListGoals(Caller(project)));
        return result;
    }
    internal TrackedGoal Goal(string project, string id) => Tracking.GetGoal(Caller(project), id);
    internal TrackedGoal Create(string project, string description, string folder, string? title = null)
        => Tracking.CreateGoal(Caller(project), new GoalDraft { Description = description, WorkingFolder = Folder(folder), Title = title });

    internal static string Folder(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) throw new ArgumentException("An explicit working folder is required for the goal.");
        var path = Path.GetFullPath(folder);
        if (!Directory.Exists(path)) throw new DirectoryNotFoundException("The goal working folder must already exist.");
        return path;
    }

    internal object Show(string project, string id)
    {
        var caller = Caller(project); var goal = Tracking.GetGoal(caller, id);
        return new
        {
            goal, progress = GoalProgress.For(goal), gate = Tracking.EvaluateGate(goal),
            journal = Tracking.ReadJournal(caller, id, 100),
            checkRuns = Tracking.ListCheckRuns(caller, id, 100).Select(run => new { run.CriterionId, run.Result, run.ExitCode, run.StartedAt, run.Command }),
            conversations = Tracking.ListConversations(caller, id).Select(chat => new { sessionId = chat.StateId, chat.FirstAt, chat.LastAt })
        };
    }

    internal object Focus(string project, string id, string chatReference)
    {
        var caller = Caller(project);
        var chat = new CliWorkspaceService().ResolveChat(chatReference);
        if (chat.ProjectId != caller.ProjectId) throw new ArgumentException("Select a chat belonging to the goal's project before focusing it.");
        var snapshot = new CliWorkspaceService().Export(chat.StateId).State;
        var state = snapshot?.Deserialize<ConversationState>();
        if (string.IsNullOrWhiteSpace(state?.SessionId)) throw new ArgumentException("Recover and save this chat before assigning a goal.");
        var goal = Tracking.GetGoal(caller, id);
        if (!goal.IsActive) throw new GoalRuleException("Only an active or blocked goal can be focused.");
        Tracking.Bind(GoalCaller.ForHuman(caller.ProjectId!, state.SessionId), state.SessionId, id);
        return new { goalId = id, chat.StateId, state.SessionId };
    }

    internal static T EnumValue<T>(string? value) where T : struct, Enum
    {
        if (string.IsNullOrWhiteSpace(value) || !Enum.GetNames<T>().Any(name => name.Equals(value, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException($"Use one of: {string.Join(", ", Enum.GetNames<T>())}.");
        return Enum.Parse<T>(value, ignoreCase: true);
    }
}
