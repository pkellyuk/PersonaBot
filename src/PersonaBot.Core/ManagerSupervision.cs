using System.Text.Json;
using Automaton.Core.Models;
using Automaton.Core.Models.Goals;

namespace PersonaBot;

internal enum ManagerMode { Off, Report, GetItDone }

internal sealed record ManagerSupervision(ManagerMode Mode = ManagerMode.Off, int Minutes = 5)
{
    internal const int MinimumMinutes = 1;
    internal const int MaximumMinutes = 30;

    internal static bool CanPromptAutomatically(TrackedGoal goal, GoalRun run, bool needsHuman) =>
        goal.Status == GoalStatus.Active && run.State != GoalRunState.Stopped && !needsHuman &&
        (goal.Tasks.Any(task => task.Status == GoalTaskStatus.Doing) || GoalProgress.For(goal).NextRunnable != null ||
            goal.Tasks.All(task => task.Status is GoalTaskStatus.Done or GoalTaskStatus.Skipped));

    internal static ManagerSupervision Load(string machineId)
    {
        var value = PersonaBotDatabase.EnsureReady().ExecuteScalar<string>(
            "SELECT Value FROM PersonaBotPreferences WHERE Key = @Key", ChatStore.P("@Key", "ManagerSupervision:" + machineId));
        if (value == null) return new();
        var saved = JsonSerializer.Deserialize<ManagerSupervision>(value);
        return saved is null || !Enum.IsDefined(saved.Mode) ? new() :
            saved with { Minutes = Math.Clamp(saved.Minutes, MinimumMinutes, MaximumMinutes) };
    }

    internal void Save(string machineId) =>
        PersonaBotDatabase.EnsureReady().Execute("""
            INSERT INTO PersonaBotPreferences (Key, Value) VALUES (@Key, @Value)
            ON CONFLICT(Key) DO UPDATE SET Value = excluded.Value
            """, ChatStore.P("@Key", "ManagerSupervision:" + machineId), ChatStore.P("@Value", JsonSerializer.Serialize(this)));
}
