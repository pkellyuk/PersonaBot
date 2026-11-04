using System.Text;
using System.Text.Json;

namespace Automaton.Cli.Services;

internal sealed record CliWorkspaceCommand(string Area, string Action, IReadOnlyList<string> Arguments,
    string? Project, string? Name, string Format, bool All, bool Confirmed)
{
    internal string? RecoveryMode { get; init; }
    internal string? ReviewToken { get; init; }
    internal int RecoveryOffset { get; init; }
    internal int RecoveryLimit { get; init; } = 50;
    internal bool ImportStandalone { get; init; }
    internal static CliWorkspaceCommand Parse(string[] args)
    {
        if (args.Length < 2) throw new ArgumentException("Supply a project/chat action. See --help.");
        var area = args[0];
        var action = args[1];
        var positionals = new List<string>();
        var flags = new Dictionary<string, string>(StringComparer.Ordinal);
        var allowed = (area, action) switch
        {
            ("project", "list" or "show") => new[] { "--format" },
            ("project", "add") => ["--name", "--format"],
            ("project", "rename") => ["--format"],
            ("project", "remove") => ["--yes", "--format"],
            ("chat", "list") => ["--project", "--all", "--format"],
            ("chat", "create") => ["--project", "--name", "--format"],
            ("chat", "clone") => ["--name", "--format"],
            ("chat", "import") => ["--project", "--standalone", "--name", "--yes", "--format"],
            ("chat", "show" or "rename" or "archive" or "restore" or "export") => ["--format"],
            ("chat", "recover") => ["--format", "--resolution", "--review", "--yes", "--name"],
            ("chat", "delete") => ["--yes", "--format"],
            ("chat", "recovery" or "recovery-archive") => ["--format"],
            ("chat", "recovery-history") => ["--format", "--offset", "--limit"],
            _ => throw new ArgumentException($"Unknown {area} action '{action}'. See --help.")
        };
        for (var i = 2; i < args.Length; i++)
        {
            var key = args[i];
            if (!key.StartsWith('-')) { positionals.Add(key); continue; }
            if (!allowed.Contains(key)) throw new ArgumentException($"Option '{key}' is not valid for {area} {action}.");
            var value = "true";
            if (key is not ("--yes" or "--all" or "--standalone"))
            {
                if (++i == args.Length || args[i].StartsWith('-') || string.IsNullOrWhiteSpace(args[i]))
                    throw new ArgumentException($"{key} requires a value.");
                value = args[i];
            }
            if (!flags.TryAdd(key, value)) throw new ArgumentException($"{key} was specified more than once.");
        }
        var expected = action switch { "list" or "create" => 0, "rename" or "recovery-archive" => 2, _ => 1 };
        if (positionals.Count != expected || positionals.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException($"{area} {action} requires {expected} positional argument(s). See --help.");
        flags.TryGetValue("--project", out var project);
        if (action == "create" && project == null) throw new ArgumentException("chat create requires --project ID_OR_NAME.");
        if (action == "import" && (!flags.ContainsKey("--yes") || (project != null) == flags.ContainsKey("--standalone")))
            throw new ArgumentException("chat import requires --yes and exactly one destination: --project ID_OR_NAME or --standalone.");
        var format = flags.GetValueOrDefault("--format", action == "export" ? "json" : "text");
        if (format is not ("text" or "json") && !(area == "chat" && action == "export" && format == "markdown"))
            throw new ArgumentException("Use --format text or json (chat export also supports markdown).");
        if (action is "delete" or "remove" && !flags.ContainsKey("--yes"))
            throw new ArgumentException($"{area} {action} permanently removes local records. Specify --yes with the exact target to confirm.");
        var resolution = flags.GetValueOrDefault("--resolution"); var review = flags.GetValueOrDefault("--review");
        var offset = 0; var limit = 50;
        if (flags.TryGetValue("--offset", out var rawOffset) && (!int.TryParse(rawOffset, out offset) || offset < 0 || offset > int.MaxValue - 100) || flags.TryGetValue("--limit", out var rawLimit) && (!int.TryParse(rawLimit, out limit) || limit is < 1 or > 100)) throw new ArgumentException("Use archive offset >= 0 and limit 1–100.");
        if (action == "recover" && (resolution == null ? review != null || flags.ContainsKey("--yes") || flags.ContainsKey("--name") : resolution is not ("keep-saved" or "keep-both") || review == null || !flags.ContainsKey("--yes") || resolution != "keep-both" && flags.ContainsKey("--name")))
            throw new ArgumentException("Resolution requires --resolution keep-saved|keep-both --review TOKEN --yes. Only keep-both accepts --name.");
        return new(area, action, positionals, project, flags.GetValueOrDefault("--name"), format,
            flags.ContainsKey("--all"), flags.ContainsKey("--yes")) { RecoveryMode = resolution, ReviewToken = review, RecoveryOffset = offset, RecoveryLimit = limit, ImportStandalone = flags.ContainsKey("--standalone") };
    }

    internal async Task<(object Data, string Text)> ExecuteAsync(CancellationToken token)
    {
        var workspace = new CliWorkspaceService();
        var target = Arguments.FirstOrDefault() ?? string.Empty;
        object data;
        switch (Area, Action)
        {
            case ("project", "list"):
                var projects = workspace.Projects();
                return (projects, string.Join(Environment.NewLine, projects.Select(item => $"{item.Id}\t{Clean(item.Name)}\t{Clean(item.Path)}")));
            case ("project", "add"): data = workspace.AddProject(target, Name); break;
            case ("project", "show"): data = workspace.ResolveProject(target); break;
            case ("project", "rename"): data = workspace.RenameProject(target, Arguments[1]); break;
            case ("project", "remove"):
                workspace.RemoveEmptyProject(target);
                data = new { removed = target, message = "Unregistered the empty project; its folder was preserved." }; break;
            case ("chat", "list"):
                var chats = workspace.Chats(All, Project);
                return (chats, string.Join(Environment.NewLine, chats.Select(item => $"{item.ThreadId ?? item.StateId}\t{Clean(item.Name)}\t{Clean(item.ProjectName ?? "workspace")}\t{(item.Archived ? "archived" : "active")}\t{item.StateId}")));
            case ("chat", "create"): data = await workspace.CreateChatAsync(Project!, Name, token); break;
            case ("chat", "clone"): data = await workspace.CloneChatAsync(target, Name, token); break;
            case ("chat", "import"):
                var import = await workspace.ReviewChatImportAsync(target, Project == null ? null : workspace.ResolveProject(Project), Name, token);
                data = await workspace.ImportChatAsync(import, token); break;
            case ("chat", "rename"): data = await workspace.RenameChatAsync(target, Arguments[1], token); break;
            case ("chat", "archive" or "restore"): data = await workspace.SetArchivedAsync(target, Action == "archive", token); break;
            case ("chat", "delete"):
                await workspace.DeleteChatAsync(target, token); data = new { deleted = target }; break;
            case ("chat", "recover"):
                var chat = workspace.ResolveChat(target);
                if (RecoveryMode != null) { data = await workspace.ResolveRecoveryAsync(chat, ReviewToken!, RecoveryMode == "keep-both", Name, token); break; }
                var persistence = new CliConversationPersistence(chat.StateId, chat.ProjectId);
                await persistence.LoadStateAsync();
                data = new { chat.StateId, message = persistence.RecoveryNotice ?? "No interrupted checkpoint needed recovery." }; break;
            case ("chat", "recovery"): data = workspace.ReviewRecovery(workspace.ResolveChat(target)); break;
            case ("chat", "recovery-history"): data = workspace.RecoveryArchive(workspace.ResolveChat(target), offset: RecoveryOffset, limit: RecoveryLimit); break;
            case ("chat", "recovery-archive"): data = workspace.RecoveryArchive(workspace.ResolveChat(target), Arguments[1]); break;
            case ("chat", "show" or "export"):
                var exported = workspace.Export(target);
                return (exported, Markdown(exported));
            default: throw new ArgumentException("Unknown workspace operation.");
        }
        return (data, JsonSerializer.Serialize(data, JsonOptions));
    }

    internal static async Task<int> DispatchAsync(CliWorkspaceCommand command, TextWriter output, TextWriter error, CancellationToken token)
    {
        object? data = null;
        string? text = null;
        string? message = null;
        var exit = 0;
        try { (data, text) = await command.ExecuteAsync(token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { exit = 130; message = "Command cancelled."; }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or DirectoryNotFoundException or JsonException)
        { exit = 2; message = ex.Message; }
        catch (Exception ex) { exit = 1; message = ex.Message; }
        WriteResult(command, output, error, exit, data, text, message);
        return exit;
    }

    internal static void WriteResult(CliWorkspaceCommand command, TextWriter output, TextWriter error,
        int exit, object? data = null, string? text = null, string? message = null)
    {
        if (command.Format == "json")
            output.WriteLine(JsonSerializer.Serialize(new { schemaVersion = 1, type = "result", command = $"{command.Area} {command.Action}", exitCode = exit, data, error = message }, JsonOptions));
        else if (message != null) error.WriteLine(message);
        else if (text != null) output.WriteLine(text);
    }

    private static string Markdown(CliChatExport exported)
    {
        var text = new StringBuilder($"# {Clean(exported.Chat.Name)}\n\nState: `{exported.Chat.StateId}`\n\n");
        var messages = exported.FullTranscript.Count > 0 ? exported.FullTranscript : exported.Projection;
        foreach (var message in messages)
        {
            text.AppendLine($"## {Clean(message.GetValueOrDefault("Role")?.ToString() ?? "message")}").AppendLine();
            text.AppendLine(message.GetValueOrDefault("Content")?.ToString()).AppendLine();
        }
        if (exported.Recovery != null) text.AppendLine("An unfinished CLI checkpoint exists. Use JSON export to retain that snapshot and all structured tool/message metadata.");
        return text.ToString();
    }
    private static string Clean(string text) => string.Concat(text.Select(character => char.IsControl(character) ? ' ' : character));
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };
}
