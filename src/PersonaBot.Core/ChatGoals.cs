using System.Diagnostics;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Services.Goals;
using Microsoft.Data.Sqlite;

namespace PersonaBot;

/// <summary>Give each PersonaBot chat its own scope in Automaton's project-based goal store.</summary>
public static class ChatGoals
{
    public static string ScopeId(string projectId, string chatId) => $"personabot-goals/{projectId}/{chatId}";

    public static GoalTrackingService Open() => new(PersonaBotDatabase.EnsureReady());

    internal static void EnableModelManagement(ConfigDatabase database)
    {
        if (database.GetSettingValue(GoalTrackingService.ReviewModeSetting) == GoalTrackingService.ModelManagedReviewMode)
            return;

        database.ExecuteInTransaction((_, _) =>
        {
            // Bring goals from the earlier board forward without accepting proposed scope changes or closing work.
            database.Execute("""
                UPDATE GoalCriteria
                SET RequiredProof = CASE WHEN trim(coalesce(CheckCommand, '')) = '' THEN 'Any' ELSE 'Check' END
                WHERE RequiredProof = 'Human' AND GoalId IN
                    (SELECT Id FROM Goals WHERE ProjectId LIKE 'personabot-goals/%' AND Status != @Completed)
                """, new SqliteParameter("@Completed", (int)GoalStatus.Completed));
            database.Execute("""
                UPDATE Goals
                SET Status = CASE WHEN Status = @Review THEN @Active ELSE Status END,
                    ReviewRequestedAt = NULL, PendingScopeChange = NULL, Revision = Revision + 1
                WHERE ProjectId LIKE 'personabot-goals/%' AND (Status = @Review OR PendingScopeChange IS NOT NULL)
                """, new SqliteParameter("@Review", (int)GoalStatus.AwaitingReview),
                new SqliteParameter("@Active", (int)GoalStatus.Active));
            database.SetSettingValue(GoalTrackingService.ReviewModeSetting, GoalTrackingService.ModelManagedReviewMode);
        });
    }

    internal static string RequireScope(string? projectId, string? chatId)
    {
        if (string.IsNullOrWhiteSpace(projectId) || string.IsNullOrWhiteSpace(chatId) ||
            PersonaBotDatabase.EnsureReady().ExecuteScalar<long>(
                "SELECT COUNT(*) FROM PersonaBotChats WHERE ProjectId = @Project AND ThreadId = @Chat",
                new SqliteParameter("@Project", projectId), new SqliteParameter("@Chat", chatId)) != 1)
            throw new InvalidOperationException("This goal tool needs a saved PersonaBot chat.");
        return ScopeId(projectId, chatId);
    }

    internal static void Delete(ConfigDatabase database, string projectId, string chatId)
    {
        database.Execute("DELETE FROM Goals WHERE ProjectId = @Scope",
            new SqliteParameter("@Scope", ScopeId(projectId, chatId)));
    }
}

/// <summary>Automaton's goal checks use the same guest account and shell as PersonaBot's other commands.</summary>
internal sealed class GuestGoalCheckRunner(IGuestShell shell) : IGoalCheckRunner
{
    public async Task<GoalCheckExecution> RunAsync(string command, string workingFolder, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        var result = new GoalCheckExecution();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            var output = (await shell.ExecuteAsync(
                "CDPATH='' cd " + GuestShellText.Quote(workingFolder) + " || exit 1\n" + command, deadline.Token)).TrimEnd();
            const string exitPrefix = "Exit code: ";
            var lastLine = output.LastIndexOf('\n') + 1;
            var trailer = output[lastLine..].TrimEnd('\r');
            if (trailer.StartsWith(exitPrefix, StringComparison.Ordinal) && int.TryParse(trailer[exitPrefix.Length..], out var exitCode))
            {
                result.ExitCode = exitCode;
                output = output[..lastLine].TrimEnd();
            }
            else result.StartError = "The guest did not report an exit code.";
            result.OutputTail = output.Length > ShellGoalCheckRunner.TailChars ? output[^ShellGoalCheckRunner.TailChars..] : output;
        }
        catch (OperationCanceledException)
        {
            result.Cancelled = cancellationToken.IsCancellationRequested;
            result.TimedOut = !result.Cancelled && deadline.IsCancellationRequested;
            if (!result.Cancelled && !result.TimedOut) result.StartError = "The guest shell stopped before the check finished.";
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            result.StartError = ex.Message;
        }
        result.Duration = watch.Elapsed;
        return result;
    }
}
