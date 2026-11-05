using System.Globalization;
using System.Text.Json;

namespace Automaton.Cli.Services;

internal sealed record CliHistoryCommand(string Action, string Target, string Format, string? Project,
    string Archive, string Origin, bool Cached, bool Chapters, string? MessageId, int Offset, int Limit,
    int ContentOffset, int MaxChars, int TimeoutSeconds)
{
    internal static CliHistoryCommand Parse(string[] args)
    {
        var search = args[0] == "search";
        var start = search ? 1 : 2;
        var flags = new Dictionary<string, string>();
        var positionals = new List<string>();
        var allowed = search ? new[] { "--format", "--project", "--archive", "--origin", "--cached", "--offset", "--limit", "--timeout" }
            : ["--format", "--chapters", "--message", "--offset", "--limit", "--content-offset", "--max-chars", "--timeout"];
        for (var i = start; i < args.Length; i++)
        {
            var key = args[i];
            if (key == "--") { positionals.AddRange(args.Skip(i + 1)); break; }
            if (!key.StartsWith('-')) { positionals.Add(key); continue; }
            if (!allowed.Contains(key)) throw new ArgumentException($"Unknown {args[0]} option '{key}'.");
            var value = "true";
            if (key is not ("--cached" or "--chapters"))
            {
                if (++i == args.Length || string.IsNullOrWhiteSpace(args[i]) || args[i].StartsWith('-'))
                    throw new ArgumentException($"{key} requires a value.");
                value = args[i];
            }
            if (!flags.TryAdd(key, value)) throw new ArgumentException($"{key} was specified more than once.");
        }
        if (positionals.Count != 1 || string.IsNullOrWhiteSpace(positionals[0]) || positionals[0].Length > (search ? 1000 : 4096))
            throw new ArgumentException(search ? "Supply one quoted search query of 1–1000 characters." : "Supply one chat id or name.");
        string Value(string key, string fallback) => flags.GetValueOrDefault(key, fallback);
        int Number(string key, int fallback, int min, int max)
        {
            if (!flags.TryGetValue(key, out var value)) return fallback;
            if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number < min || number > max)
                throw new ArgumentException($"{key} requires an integer from {min} to {max}.");
            return number;
        }
        var format = Value("--format", "text");
        var archive = Value("--archive", "active");
        var origin = Value("--origin", "all");
        if (format is not ("text" or "json")) throw new ArgumentException("--format must be text or json.");
        if (archive is not ("active" or "archived" or "all")) throw new ArgumentException("--archive must be active, archived or all.");
        if (origin is not ("raw" or "compressed" or "all")) throw new ArgumentException("--origin must be raw, compressed or all.");
        return new(search ? "search" : "chat history", positionals[0], format, flags.GetValueOrDefault("--project"),
            archive, origin, flags.ContainsKey("--cached"), flags.ContainsKey("--chapters"), flags.GetValueOrDefault("--message"),
            Number("--offset", 0, 0, 1_000_000), Number("--limit", 20, 1, 100),
            Number("--content-offset", 0, 0, int.MaxValue), Number("--max-chars", 4000, 1, 16000), Number("--timeout", 30, 1, 3600));
    }

    internal async Task<object> ExecuteAsync(CancellationToken token)
    {
        // Keep reconciliation and SQLite work off the terminal event loop. Check
        // cancellation between conversations; no model/network work is started.
        return await Task.Run<object>(() =>
        {
            if (Action == "search")
            {
                var projectId = Project == null ? null : new CliWorkspaceService().ResolveProject(Project).Id;
                var search = new CliSearchService();
                return search.Search(Target, Offset, Limit, projectId, Archive, Origin, Cached, token);
            }
            return new CliHistoryService().Read(Target, Chapters, Offset, Limit, MessageId, ContentOffset, MaxChars, token);
        }, token).ConfigureAwait(false);
    }

    internal static async Task<int> DispatchAsync(CliHistoryCommand command, TextWriter output, TextWriter error, CancellationToken token)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(command.TimeoutSeconds));
        using var combined = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token);
        object? data = null;
        string? message = null;
        var exit = 0;
        try { data = await command.ExecuteAsync(combined.Token); }
        catch (OperationCanceledException) { exit = token.IsCancellationRequested ? 130 : 124; message = exit == 130 ? "Command cancelled." : "History/search timed out. Index progress was retained; retry to continue."; }
        catch (ArgumentException ex) { exit = 2; message = ex.Message; }
        catch (InvalidOperationException ex) { exit = 5; message = ex.Message; }
        catch (Exception ex) { exit = 1; message = ex.Message; }
        WriteResult(command, output, error, exit, data, message);
        return exit;
    }

    internal static void WriteResult(CliHistoryCommand command, TextWriter output, TextWriter error, int exit, object? data = null, string? message = null)
    {
        if (command.Format == "json")
            output.WriteLine(JsonSerializer.Serialize(new { schemaVersion = 1, type = "result", command = command.Action, exitCode = exit, data, error = message }, JsonOptions));
        else if (message != null) error.WriteLine(message);
        else if (data is CliSearchPage search)
        {
            output.WriteLine($"Local keyword search; index {search.Freshness}; offset {search.Offset}; more: {search.HasMore}");
            foreach (var hit in search.Hits)
                output.WriteLine($"{Clean(hit.StateId)}\t{Clean(hit.MessageId ?? "(no message id)")}\t{hit.Origin}\t{Clean(hit.MarkedSnippet.Replace("\u0001", "[").Replace("\u0002", "]"))}");
        }
        else if (data is CliHistoryPage history)
        {
            output.WriteLine($"Local {history.Store} history: {Clean(history.StateId)}; revision {history.Revision}; offset {history.Offset}; more: {history.HasMore}");
            foreach (var item in history.Messages)
            {
                output.WriteLine($"[{item.Position}] {Clean(item.Role)} — {Clean(item.MessageId)} (content offset {item.ContentOffset}, length {item.ContentLength}, more: {item.HasMoreContent})");
                output.WriteLine(Clean(item.Content));
            }
        }
    }

    // Terminal output must not execute persisted ANSI/OSC sequences. JSON retains
    // exact content escaped by the serializer; text is deliberately one line per body.
    private static string Clean(string value) => string.Concat(value.Select(c => char.IsControl(c) ? ' ' : c));
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };
}
