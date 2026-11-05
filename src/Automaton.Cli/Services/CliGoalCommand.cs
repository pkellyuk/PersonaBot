using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Automaton.Core.Models;
using Automaton.Core.Models.Goals;
using Automaton.Core.Services.Goals;

namespace Automaton.Cli.Services;

internal sealed record CliGoalCommand(string Action, IReadOnlyList<string> Arguments, IReadOnlyDictionary<string, string> Options)
{
    internal string Format => Options.GetValueOrDefault("--format", "text");
    internal static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true,
        Converters = { new JsonStringEnumConverter() } };
    internal static CliGoalCommand Parse(string[] args)
    {
        if (args.Length < 2) throw new ArgumentException("Supply a goal action. See --help.");
        var action = args[1];
        var (count, allowed) = action switch
        {
            "list" => (0, ""),
            "show" or "gate" or "check-plan" => (1, ""),
            "create" => (1, "--cwd --name"),
            "edit" => (1, "--cwd --name --description --priority --revision"),
            "status" => (2, "--reason"),
            "complete" => (1, "--summary --yes"),
            "delete" => (1, "--yes"),
            "focus" => (1, "--chat"),
            "task-add" => (2, "--after --depends"),
            "task-edit" => (2, "--description --depends --clear-depends"),
            "task-move" => (2, "--after"),
            "task-remove" => (2, "--yes"),
            "task-status" => (3, "--note --evidence --reason"),
            "criterion-add" => (2, "--proof --check"),
            "criterion-edit" => (2, "--description --proof --check --clear-check"),
            "criterion-remove" => (2, "--yes"),
            "criterion-status" => (3, "--evidence --yes"),
            "scope-accept" or "scope-reject" => (2, "--yes"),
            "check" => (1, "--item --yes"),
            "review-accept" => (1, "--yes"),
            "review-return" => (2, ""),
            "note" => (2, "--kind --item"),
            "journal" => (1, "--limit --before"),
            _ => throw new ArgumentException($"Unknown goal action '{action}'. See --help.")
        };
        var permitted = (allowed + " --project --format").Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        var options = new Dictionary<string, string>(StringComparer.Ordinal); var positional = new List<string>();
        for (var i = 2; i < args.Length; i++)
        {
            var key = args[i];
            if (key == "--") { positional.AddRange(args.Skip(i + 1)); break; }
            if (!key.StartsWith('-')) { positional.Add(key); continue; }
            if (!permitted.Contains(key)) throw new ArgumentException($"{key} is not valid for goal {action}.");
            var value = "true";
            if (key is not ("--yes" or "--clear-check" or "--clear-depends"))
            {
                if (++i == args.Length || args[i].StartsWith("--", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(args[i]))
                    throw new ArgumentException($"{key} requires a non-empty value.");
                value = args[i];
            }
            if (!options.TryAdd(key, value)) throw new ArgumentException($"{key} was specified more than once.");
        }
        if (positional.Count != count || positional.Any(string.IsNullOrWhiteSpace)) throw new ArgumentException($"goal {action} requires {count} positional argument(s).");
        if (!options.ContainsKey("--project")) throw new ArgumentException("Goal commands require an explicit --project ID_OR_NAME.");
        if (action == "create" && !options.ContainsKey("--cwd")) throw new ArgumentException("Goal creation requires an explicit --cwd working folder.");
        if (action == "focus" && !options.ContainsKey("--chat")) throw new ArgumentException("goal focus requires --chat ID_OR_NAME.");
        if (action is "complete" or "delete" or "task-remove" or "criterion-remove" or "criterion-status" or "scope-accept" or "scope-reject" or "check" or "review-accept" && !options.ContainsKey("--yes"))
            throw new ArgumentException($"goal {action} requires --yes to confirm the named action. Inspect the goal with 'goal show' first.");
        if (options.ContainsKey("--clear-check") && options.ContainsKey("--check")) throw new ArgumentException("Use --check or --clear-check, exclusively.");
        if (options.ContainsKey("--clear-depends") && options.ContainsKey("--depends")) throw new ArgumentException("Use --depends or --clear-depends, exclusively.");
        var result = new CliGoalCommand(action, positional, options);
        if (result.Format is not ("text" or "json")) throw new ArgumentException("Goal commands support --format text or json.");
        foreach (var key in new[] { "--priority", "--revision", "--before", "--limit" })
            if (options.TryGetValue(key, out var number) && (!long.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed < (key is "--limit" or "--before" ? 1 : 0) || key is "--priority" or "--limit" && parsed > int.MaxValue))
                throw new ArgumentException($"{key} requires a valid non-negative integer (positive for limits/cursors).");
        return result;
    }

    internal async Task<object> ExecuteAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var service = new CliGoalService(); var tracking = service.Tracking;
        var project = Options["--project"]; var caller = service.Caller(project);
        var goal = Arguments.FirstOrDefault() ?? "";
        string? Opt(string key) => Options.GetValueOrDefault(key);
        string[]? Dependencies() => Options.ContainsKey("--clear-depends") ? [] : Opt("--depends")?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        switch (Action)
        {
            case "list": return service.List(project);
            case "show": return service.Show(project, goal);
            case "gate": return tracking.EvaluateGate(service.Goal(project, goal));
            case "create": return service.Create(project, goal, Options["--cwd"], Opt("--name"));
            case "edit": return tracking.UpdateGoalFields(caller, goal, new GoalFieldChanges { Title = Opt("--name"), Description = Opt("--description"),
                WorkingFolder = Opt("--cwd") is { } folder ? CliGoalService.Folder(folder) : null,
                Priority = Opt("--priority") is { } priority ? int.Parse(priority, CultureInfo.InvariantCulture) : null },
                Opt("--revision") is { } revision ? long.Parse(revision, CultureInfo.InvariantCulture) : null);
            case "status":
                var status = CliGoalService.EnumValue<GoalStatus>(Arguments[1]);
                if (status is GoalStatus.Completed or GoalStatus.AwaitingReview) throw new ArgumentException("Use goal complete or the review commands for completion/review.");
                return tracking.SetGoalStatus(caller, goal, status, Opt("--reason"));
            case "complete": return tracking.RequestCompletion(caller, goal, Opt("--summary"));
            case "delete": tracking.DeleteGoal(caller, goal); return new { deleted = goal };
            case "focus": return service.Focus(project, goal, Options["--chat"]);
            case "task-add": return tracking.AddTask(caller, goal, Arguments[1], Opt("--after"), Dependencies());
            case "task-edit": return tracking.UpdateTask(caller, goal, Arguments[1], Opt("--description"), Dependencies());
            case "task-move": return tracking.MoveTask(caller, goal, Arguments[1], Opt("--after"));
            case "task-remove": tracking.RemoveTask(caller, goal, Arguments[1]); return new { removed = Arguments[1] };
            case "task-status": return tracking.SetTaskStatus(caller, goal, Arguments[1], CliGoalService.EnumValue<GoalTaskStatus>(Arguments[2]), Opt("--note"), Opt("--evidence"), Opt("--reason"));
            case "criterion-add": return tracking.AddCriterion(caller, goal, new GoalCriterionDraft { Description = Arguments[1], CheckCommand = Opt("--check"), RequiredProof = Opt("--proof") is { } proof ? CliGoalService.EnumValue<GoalProofKind>(proof) : null });
            case "criterion-edit": return tracking.UpdateCriterion(caller, goal, Arguments[1], Opt("--description"),
                Options.ContainsKey("--clear-check") ? GoalTrackingService.CheckCommandChange.To(null) : Opt("--check") is { } command ? GoalTrackingService.CheckCommandChange.To(command) : GoalTrackingService.CheckCommandChange.None,
                Opt("--proof") is { } kind ? CliGoalService.EnumValue<GoalProofKind>(kind) : null);
            case "criterion-remove": return tracking.RemoveCriterion(caller, goal, Arguments[1]);
            case "criterion-status": return tracking.SetCriterionStatus(caller, goal, Arguments[1], CliGoalService.EnumValue<GoalCriterionStatus>(Arguments[2]), Opt("--evidence"));
            case "scope-accept": return tracking.ApproveScopeChange(caller, goal, Arguments[1]);
            case "scope-reject": return tracking.RejectScopeChange(caller, goal, Arguments[1]);
            case "check-plan":
                var planned = service.Goal(project, goal);
                return planned.Criteria.Where(item => item.HasCheckCommand).Select(item => new { item.ShortId, item.Description, item.CheckCommand, folder = planned.WorkingFolder }).ToList();
            case "check": return await tracking.RunChecksAsync(caller, goal, Opt("--item"), new ShellGoalCheckRunner(), null, token);
            case "review-accept": return tracking.AcceptReview(caller, goal);
            case "review-return": return tracking.SendBackReview(caller, goal, Arguments[1]);
            case "note": return tracking.AppendJournal(caller, goal, Opt("--kind") ?? GoalJournalKinds.Note, Arguments[1], Opt("--item"));
            case "journal": return tracking.ReadJournal(caller, goal, Opt("--limit") is { } limit ? Math.Min(int.Parse(limit, CultureInfo.InvariantCulture), 100) : 15,
                Opt("--before") is { } before ? long.Parse(before, CultureInfo.InvariantCulture) : null);
            default: throw new ArgumentException("Unknown goal action.");
        }
    }

    internal static async Task<int> DispatchAsync(CliGoalCommand command, TextWriter output, TextWriter error, CancellationToken token)
    {
        object? data = null; string? message = null; var exit = 0;
        try
        {
            data = await command.ExecuteAsync(token);
            if (data is List<GoalCheckOutcome> checks && checks.Any(check => check.Result != GoalCheckResult.Met))
            {
                exit = token.IsCancellationRequested ? 130 : checks.Any(check => check.Result == GoalCheckResult.TimedOut) ? 124 : 1;
                message = "One or more goal checks did not pass. Inspect the returned outcomes.";
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { exit = 130; message = "Goal command cancelled."; }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or DirectoryNotFoundException or GoalRuleException or GoalNotFoundException or GoalConflictException)
        { exit = 2; message = ex.Message; }
        catch (Exception ex) { exit = 1; message = ex.Message; }
        WriteResult(command, output, error, exit, data, message);
        return exit;
    }
    internal static void WriteResult(CliGoalCommand command, TextWriter output, TextWriter error, int exit, object? data = null, string? message = null)
    {
        if (command.Format == "json") output.WriteLine(JsonSerializer.Serialize(new { schemaVersion = 1, type = "result", command = "goal " + command.Action, exitCode = exit, data, error = message }, Json));
        else
        {
            if (data is List<GoalHeader> headers)
                foreach (var header in headers) output.WriteLine($"{Clean(header.Goal.Id)}\t{header.Goal.Status}\t{header.Progress.Describe()}\t{Clean(header.Goal.Title)}");
            else if (data != null) output.WriteLine(JsonSerializer.Serialize(data, Json));
            if (message != null) error.WriteLine(message);
        }
    }
    private static string Clean(string value) => string.Concat(value.Select(character => char.IsControl(character) ? ' ' : character));
}
