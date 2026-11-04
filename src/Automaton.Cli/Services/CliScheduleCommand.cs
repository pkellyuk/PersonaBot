using System.Globalization;
using System.Text.Json;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace Automaton.Cli.Services;

internal sealed record CliScheduleCommand(string Area, string Action, IReadOnlyList<string> Arguments, IReadOnlyDictionary<string, string> Options)
{
    internal string Format => Options.GetValueOrDefault("--format", "text");
    internal static CliScheduleCommand Parse(string[] args)
    {
        if (args.Length < 2) throw new ArgumentException("Supply a calendar/inbox action. See --help.");
        var area = args[0]; var action = args[1];
        var (count, flags) = (area, action) switch
        {
            ("calendar", "list") => (0, "--all --status"),
            ("calendar", "create" or "preview") => (0, "--file --definition --chat"),
            ("calendar", "edit") => (1, "--file --definition --stamp"),
            ("calendar", "show" or "source") => (1, ""),
            ("calendar", "history") => (1, "--offset --limit"),
            ("calendar", "pause" or "resume") => (1, ""),
            ("calendar", "complete") => (1, "--date --series --yes"),
            ("calendar", "cancel" or "delete" or "skip") => (1, "--yes"),
            ("inbox", "list") => (0, "--status --offset --limit"),
            ("inbox", "show" or "source" or "read" or "archive") => (1, ""),
            _ => throw new ArgumentException($"Unknown {area} action '{action}'. See --help.")
        };
        var allowed = (flags + " --format").Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        var options = new Dictionary<string, string>(StringComparer.Ordinal); var positional = new List<string>();
        for (var i = 2; i < args.Length; i++)
        {
            var key = args[i];
            if (!key.StartsWith('-')) { positional.Add(key); continue; }
            if (!allowed.Contains(key)) throw new ArgumentException($"{key} is not valid for {area} {action}.");
            var value = "true";
            if (key is not ("--all" or "--yes" or "--series"))
            {
                if (++i == args.Length || args[i].StartsWith("--", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(args[i])) throw new ArgumentException($"{key} requires a value.");
                value = args[i];
            }
            if (!options.TryAdd(key, value)) throw new ArgumentException($"{key} was specified more than once.");
        }
        if (positional.Count != count || positional.Any(string.IsNullOrWhiteSpace)) throw new ArgumentException($"{area} {action} requires {count} positional argument(s).");
        if (area == "calendar" && action is "create" or "preview" or "edit" && options.ContainsKey("--file") == options.ContainsKey("--definition"))
            throw new ArgumentException("Supply --file PATH or --definition JSON, exclusively.");
        if (area == "calendar" && action is "create" or "preview" && !options.ContainsKey("--chat")) throw new ArgumentException("Calendar creation/preview requires an explicit --chat ID_OR_NAME.");
        if (action is "complete" or "cancel" or "delete" or "skip" && !options.ContainsKey("--yes")) throw new ArgumentException($"calendar {action} requires --yes to confirm the named action.");
        if (options.ContainsKey("--date") && options.ContainsKey("--series")) throw new ArgumentException("Choose --date or --series, exclusively.");
        if (options.ContainsKey("--all") && options.ContainsKey("--status")) throw new ArgumentException("Use --all or --status, exclusively.");
        if (options.GetValueOrDefault("--format", "text") is not ("text" or "json")) throw new ArgumentException("Use --format text or json.");
        if (options.TryGetValue("--status", out var status))
        {
            var values = area == "inbox" ? new[] { "unread", "read", "archived", "active", "all" } : ["pending", "paused", "completed", "cancelled", "all"];
            if (!values.Contains(status, StringComparer.OrdinalIgnoreCase)) throw new ArgumentException("Unsupported status filter.");
        }
        foreach (var key in new[] { "--offset", "--limit" })
            if (options.TryGetValue(key, out var number) && (!int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n < (key == "--limit" ? 1 : 0) || key == "--limit" && n > 100))
                throw new ArgumentException($"{key} must be non-negative; limit must be 1–100.");
        if (options.TryGetValue("--date", out var date)) Date(date);
        return new(area, action, positional, options);
    }
    internal static DateTime Date(string value) => DateTime.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
        ? date : throw new ArgumentException("Use a date in yyyy-MM-dd format.");

    private async Task<CalendarTaskDraft> ReadDraft(CancellationToken token)
    {
        var json = Options.GetValueOrDefault("--definition");
        if (Options.TryGetValue("--file", out var file))
        {
            if (new FileInfo(file).Length > 65536) throw new ArgumentException("Calendar definition files must be at most 64 KiB.");
            json = await File.ReadAllTextAsync(file, token);
        }
        if (json == null || json.Length > 65536) throw new ArgumentException("Calendar definitions must be at most 64 KiB.");
        return CliCalendarService.Draft(json);
    }

    internal async Task<object> ExecuteAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var service = new CliCalendarService(); var id = Arguments.FirstOrDefault() ?? "";
        var offset = Options.TryGetValue("--offset", out var start) ? int.Parse(start, CultureInfo.InvariantCulture) : 0;
        var limit = Options.TryGetValue("--limit", out var size) ? int.Parse(size, CultureInfo.InvariantCulture) : 50;
        if (Area == "inbox")
        {
            var inbox = new InboxService(); var origins = new CliInboxOrigins();
            if (Action == "list")
            {
                var status = Options.GetValueOrDefault("--status", "active").ToLowerInvariant();
                var items = await inbox.ListAsync(status is "active" or "all" ? null : status);
                if (status == "active") items = items.Where(item => item.Status != InboxItemStatus.Archived).ToList();
                return items.Skip(offset).Take(limit).Select(item => new { item, origin = origins.Get(item.Id) }).ToList();
            }
            var item = await inbox.GetAsync(id) ?? throw new ArgumentException("Inbox item not found.");
            if (Action == "source") return await origins.Source(item);
            if (Action == "read") await inbox.MarkReadAsync(id);
            if (Action == "archive") await inbox.ArchiveAsync(id);
            return new { item = await inbox.GetAsync(id), origin = origins.Get(id) };
        }
        if (Action == "list")
        {
            var tasks = await service.Calendar.ListAllAsync();
            var status = Options.ContainsKey("--all") ? "all" : Options.GetValueOrDefault("--status", "pending");
            return tasks.Where(task => status.Equals("all", StringComparison.OrdinalIgnoreCase) || task.Status.ToString().Equals(status, StringComparison.OrdinalIgnoreCase)).ToList();
        }
        if (Action is "create" or "preview")
        {
            var draft = await ReadDraft(token);
            if (Action == "create") return await service.Create(draft, Options["--chat"], token);
            var task = service.PrepareNew(draft, Options["--chat"]);
            return new { task, schedule = CalendarTaskDraft.Preview(task, DateTime.UtcNow), saved = false };
        }
        if (Action == "edit") return await service.Edit(id, await ReadDraft(token), token, Options.GetValueOrDefault("--stamp"));
        if (Action == "show") return await service.Show(id);
        var current = await service.Get(id);
        if (Action == "history") return (await service.Calendar.ListRunsAsync(id)).Skip(offset).Take(limit).ToList();
        if (Action == "source") return new { stateId = await service.LocalSource(current.SourceSessionId ?? current.Schedule.TargetSessionId) };
        token.ThrowIfCancellationRequested();
        switch (Action)
        {
            case "pause": await service.Calendar.SetStatusAsync(id, CalendarTaskStatus.Paused); break;
            case "resume": await service.Calendar.ResumeAsync(id); break;
            case "cancel": await service.Calendar.CancelTaskAsync(id); break;
            case "complete":
                var recurring = !current.IsWatch && current.TaskType == CalendarTaskType.Recurring;
                if (recurring && !Options.ContainsKey("--date") && !Options.ContainsKey("--series")) throw new ArgumentException("Choose --date YYYY-MM-DD for an occurrence or --series for the whole recurring entry.");
                if (!recurring && Options.ContainsKey("--date")) throw new ArgumentException("--date applies only to a recurring task occurrence.");
                await service.Calendar.CompleteTaskAsync(id, Options.TryGetValue("--date", out var date) ? CliCalendarService.Occurrence(current, date) : null); break;
            case "skip":
                if (current.IsClaimed) throw new InvalidOperationException("Wait for the owned run before skipping the next occurrence.");
                await service.Calendar.SkipNextAsync(id); break;
            case "delete":
                if (current.IsClaimed) throw new InvalidOperationException("Stop the owned run and wait before deleting this entry.");
                await service.Calendar.DeleteTaskAsync(id, onlyIfIdle: true); return new { deleted = id };
        }
        return await service.Get(id);
    }

    internal static async Task<int> DispatchAsync(CliScheduleCommand command, TextWriter output, TextWriter error, CancellationToken token)
    {
        object? data = null; string? message = null; var exit = 0;
        try { data = await command.ExecuteAsync(token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { exit = 130; message = "Command cancelled."; }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or FileNotFoundException or TimeZoneNotFoundException or InvalidTimeZoneException)
        { exit = 2; message = ex.Message; }
        catch (Exception ex) { exit = 1; message = ex.Message; }
        WriteResult(command, output, error, exit, data, message); return exit;
    }
    internal static void WriteResult(CliScheduleCommand command, TextWriter output, TextWriter error, int exit, object? data = null, string? message = null)
    {
        if (command.Format == "json") output.WriteLine(JsonSerializer.Serialize(new { schemaVersion = 1, type = "result", command = command.Area + " " + command.Action, exitCode = exit, data, error = message }, CliGoalCommand.Json));
        else { if (data != null) output.WriteLine(JsonSerializer.Serialize(data, CliGoalCommand.Json)); if (message != null) error.WriteLine(message); }
    }
}
