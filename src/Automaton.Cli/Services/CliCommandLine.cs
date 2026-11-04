using System.Globalization;

namespace Automaton.Cli.Services;

internal sealed record CliCommandLine
{
    internal string Command { get; init; } = "chat";
    internal string? Prompt { get; init; }
    internal string? Cwd { get; init; }
    internal string? Provider { get; init; }
    internal string? Model { get; init; }
    internal string? Effort { get; init; }
    internal string? Resume { get; init; }
    internal string? Project { get; init; }
    internal string? Name { get; init; }
    internal CliWorkspaceCommand? Workspace { get; init; }
    internal CliGoalCommand? Goal { get; init; }
    internal CliScheduleCommand? Schedule { get; init; }
    internal CliHistoryCommand? History { get; init; }
    internal CliMcpCommand? Mcp { get; init; }
    internal CliBrowserCommand? Browser { get; init; }
    internal CliDiagnosticsCommand? Diagnostics { get; init; }
    internal CliReviewCommand? Review { get; init; }
    internal CliProfileCommand? Profile { get; init; }
    internal CliConfigCommand? Configuration { get; init; }
    internal CliModelCommand? Models { get; init; }
    internal CliDeviceCommand? Devices { get; init; }
    internal IReadOnlyList<string> McpServers { get; init; } = [];
    internal string Format { get; init; } = "text";
    internal bool Stdin { get; init; }
    internal bool ReadOnly { get; init; }
    internal IReadOnlyList<string> Attachments { get; init; } = [];
    internal int MaxRequests { get; init; } = 20;
    internal int MaxToolCalls { get; init; } = 256;
    internal int? MaxTotalTokens { get; init; }
    internal int TimeoutSeconds { get; init; } = 600;
    internal int MaxOutputCharacters { get; init; } = 1_000_000;
    internal int? MaxTokens { get; init; }
    internal double? Temperature { get; init; }
    internal IReadOnlySet<string> AllowedTools { get; init; } = new HashSet<string>(StringComparer.Ordinal);

    internal static CliCommandLine Parse(string[] args)
    {
        if (args.Length == 0) return new();
        if (args is ["--help" or "-h" or "help"] || args is ["run" or "chat" or "project" or "goal" or "calendar" or "inbox" or "search" or "mcp" or "browser" or "tools" or "doctor" or "review" or "models", "--help" or "-h"] || args is ["chat", "history", "--help" or "-h"] || args is ["tools", "list", "--help" or "-h"])
            return new() { Command = "help" };
        if (args is ["--version" or "version"]) return new() { Command = "version" };
        if (args is ["completion", "powershell" or "bash" or "zsh"])
            return new() { Command = "completion", Prompt = args[1] };
        if (args is ["chat"]) return new();
        if (args is ["devices", "--help" or "-h"]) return new() { Command = "help" };
        if (args[0] == "devices")
        {
            var devices = CliDeviceCommand.Parse(args);
            return new() { Command = devices.Interactive ? "chat" : "devices", Devices = devices, Format = devices.Format };
        }
        if (args[0] == "models")
        {
            var models = CliModelCommand.Parse(args);
            return new() { Command = "models", Models = models, Format = models.Format };
        }
        if (args is ["config", "--help" or "-h"]) return new() { Command = "help" };
        if (args[0] == "config")
        {
            var configuration = CliConfigCommand.Parse(args);
            return new() { Command = "config", Configuration = configuration, Format = configuration.Format };
        }
        if (args is ["profile", "--help" or "-h"]) return new() { Command = "help" };
        if (args[0] == "profile")
        {
            var profile = CliProfileCommand.Parse(args);
            return new() { Command = "profile", Profile = profile, Format = profile.Format };
        }
        if (args[0] == "review")
        {
            var review = CliReviewCommand.Parse(args);
            return new() { Command = "review", Review = review, Format = review.Format };
        }
        if (args[0] is "doctor" or "tools")
        {
            var diagnostics = CliDiagnosticsCommand.Parse(args);
            return new() { Command = "diagnostics", Diagnostics = diagnostics, Format = diagnostics.Format };
        }
        if (args[0] == "mcp") return new() { Command = "mcp", Mcp = CliMcpCommand.Parse(args) };
        if (args[0] == "browser") return new() { Command = "browser", Browser = CliBrowserCommand.Parse(args) };
        if (args[0] == "search" || args is ["chat", "history", ..])
            return new() { Command = "history", History = CliHistoryCommand.Parse(args) };
        if (args[0] == "goal") return new() { Command = "goal", Goal = CliGoalCommand.Parse(args) };
        if (args[0] is "calendar" or "inbox") return new() { Command = args[0], Schedule = CliScheduleCommand.Parse(args) };
        if (args[0] == "chat" && args.Length > 1 && args[1].StartsWith('-'))
        {
            var command = new CliCommandLine();
            var seenOptions = new HashSet<string>();
            for (var i = 1; i < args.Length; i++)
            {
                var key = args[i];
                if (key == "--read-only")
                {
                    if (!seenOptions.Add(key)) throw new ArgumentException("--read-only cannot be repeated.");
                    command = command with { ReadOnly = true }; continue;
                }
                if (key != "--mcp" && !seenOptions.Add(key) || ++i == args.Length || args[i].StartsWith('-') || string.IsNullOrWhiteSpace(args[i]))
                    throw new ArgumentException($"{key} requires one non-empty value and must not be repeated.");
                command = key switch
                {
                    "--resume" => command with { Resume = args[i] }, "--project" => command with { Project = args[i] },
                    "--name" => command with { Name = args[i] }, "--mcp" => command with { McpServers = WithMcp(command.McpServers, args[i]) },
                    _ => throw new ArgumentException($"Unknown chat option '{key}'.")
                };
            }
            if (command.Resume != null && (command.Project != null || command.Name != null))
                throw new ArgumentException("Use --resume alone, or --project with an optional --name for a new chat.");
            if (command.Name != null && command.Project == null) throw new ArgumentException("--name requires --project.");
            CliReadOnlyPolicy.ValidateOptions(command);
            return command;
        }
        if (args[0] is "project" or "chat") return new() { Command = "workspace", Workspace = CliWorkspaceCommand.Parse(args) };
        if (args[0] != "run")
            throw new ArgumentException("Use 'automaton run \"prompt\"' for batch execution, or 'automaton chat' for the terminal UI. See --help.");
        var result = new CliCommandLine { Command = "run" };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var allowed = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 1; i < args.Length; i++)
        {
            var key = args[i];
            if (key == "--")
            {
                if (i + 2 != args.Length || result.Prompt != null) throw new ArgumentException("Supply exactly one prompt argument after --.");
                result = result with { Prompt = args[++i] };
                break;
            }
            if (!key.StartsWith('-'))
            {
                if (result.Prompt != null) throw new ArgumentException("Supply one quoted prompt, or --stdin.");
                result = result with { Prompt = key };
                continue;
            }
            key = key switch { "-g" or "--goal" => "--prompt", "-m" => "--model", "-t" => "--temperature", "-i" or "--iterations" => "--max-requests", _ => key };
            if (key is not ("--allow-tool" or "--attach" or "--mcp") && !seen.Add(key)) throw new ArgumentException($"{key} was specified more than once.");
            string Value()
            {
                if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]) || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    throw new ArgumentException($"{key} requires a value.");
                return args[++i];
            }
            int Positive()
            {
                if (!int.TryParse(Value(), NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value <= 0)
                    throw new ArgumentException($"{key} requires a positive integer.");
                return value;
            }
            result = key switch
            {
                "--stdin" => result with { Stdin = true },
                "--non-interactive" => result, // run is always non-interactive
                "--read-only" => result with { ReadOnly = true },
                "--prompt" => result.Prompt == null ? result with { Prompt = Value() } : throw new ArgumentException("The prompt was specified twice."),
                "--cwd" => result with { Cwd = Path.GetFullPath(Value()) },
                "--provider" => result with { Provider = Value() },
                "--model" => result with { Model = Value() },
                "--effort" => result with { Effort = Value() },
                "--resume" => result with { Resume = Value() },
                "--format" => result with { Format = Value() },
                "--max-requests" => result with { MaxRequests = Positive() },
                "--max-tool-calls" => result with { MaxToolCalls = Positive() },
                "--max-total-tokens" => result with { MaxTotalTokens = Positive() },
                "--timeout" => result with { TimeoutSeconds = Positive() },
                "--max-output-chars" => result with { MaxOutputCharacters = Positive() },
                "--max-tokens" => result with { MaxTokens = Positive() },
                "--temperature" => result with { Temperature = ParseTemperature(Value()) },
                "--allow-tool" => Allow(Value(), result, allowed),
                "--attach" => result with { Attachments = [.. result.Attachments, Value()] },
                "--mcp" => result with { McpServers = WithMcp(result.McpServers, Value()) },
                _ => throw new ArgumentException($"Unknown option '{key}'. See --help.")
            };
        }
        CliReadOnlyPolicy.ValidateOptions(result);
        if (result.Format is not ("text" or "json" or "jsonl")) throw new ArgumentException("--format must be text, json, or jsonl.");
        if (!result.Stdin && result.Prompt == null && result.Attachments.Count > 0) result = result with { Prompt = "" };
        if (result.Stdin == (result.Prompt != null)) throw new ArgumentException("Supply either a quoted prompt or --stdin, exclusively.");
        if (result.Prompt != null && string.IsNullOrWhiteSpace(result.Prompt) && result.Attachments.Count == 0) throw new ArgumentException("The prompt cannot be empty.");
        if (result.TimeoutSeconds > 86400) throw new ArgumentException("--timeout must be at most 86400 seconds.");
        if (result.Attachments.Count > CliAttachments.MaxFiles) throw new ArgumentException($"Attach at most {CliAttachments.MaxFiles} files per turn.");
        if (result.Effort != null)
        {
            result = result with { Effort = result.Effort.Trim().ToLowerInvariant() };
            if (result.Effort is not ("none" or "low" or "medium" or "high" or "xhigh" or "max"))
                throw new ArgumentException("Unknown reasoning effort. Use none, low, medium, high, xhigh, or max, subject to provider support.");
        }
        return result;
    }

    private static double ParseTemperature(string value)
    {
        if (!double.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number) || !double.IsFinite(number) || number < 0 || number > 2)
            throw new ArgumentException("--temperature requires a number from 0 to 2 using a decimal point.");
        return number;
    }

    private static CliCommandLine Allow(string value, CliCommandLine result, HashSet<string> allowed)
    {
        foreach (var tool in value.Split(',', StringSplitOptions.TrimEntries))
        {
            if (tool.Length == 0 || !tool.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-'))
                throw new ArgumentException("--allow-tool requires exact tool ids, separated by commas. Wildcards are not supported.");
            allowed.Add(tool);
        }
        return result with { AllowedTools = allowed };
    }

    private static IReadOnlyList<string> WithMcp(IReadOnlyList<string> names, string name)
    {
        if (names.Count >= 32 || names.Contains(name, StringComparer.OrdinalIgnoreCase) || name.Length is < 1 or > 64 ||
            !char.IsAsciiLetterOrDigit(name[0]) || name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.')))
            throw new ArgumentException("Select up to 32 distinct configured MCP names with --mcp NAME.");
        return [.. names, name];
    }

    internal const string Help = """
        Automaton CLI
        Usage: automaton [chat]
               automaton run "prompt" [options]
               automaton run --stdin [options]
               automaton mcp list|status|show|set|enable|disable|remove|test
               automaton browser doctor|test [--format text|json]
               automaton doctor [--format text|json]
               automaton tools list [--mode chat|run] [--format text|json]
               automaton models list|set|test [--provider ID] [--model ID] [--format text|json]
               automaton devices status|list [--format text|json]
               automaton devices connect DEVICE_ID --check [--timeout 1..120] [--format text|json]
               automaton devices connect DEVICE_ID [--chat CHAT_ID] [--timeout 1..120]
               automaton review [--cwd PATH] [--format text|json]
               automaton profile backup|verify ABSOLUTE_DIRECTORY [--format text|json]
               automaton profile restore BACKUP --to NEW_PROFILE [--format text|json]
               automaton project list|add|show|rename|remove
               automaton chat list|create|clone|show|rename|archive|restore|delete|export|recover
               automaton chat recovery ID [--format text|json]
               automaton chat recover ID --resolution keep-saved|keep-both --review TOKEN --yes
               automaton chat recovery-history ID [--offset N] [--limit 1..100] [--format text|json]
               automaton chat recovery-archive ID ARCHIVE_ID [--format text|json]
               automaton chat --resume ID_OR_NAME
               automaton chat --project ID_OR_NAME [--name TEXT]
               automaton chat --read-only [--resume ID_OR_NAME]
               automaton goal ACTION [arguments] --project ID_OR_NAME [--format text|json]
               automaton calendar ACTION [arguments] [--format text|json]
               automaton inbox list|show|source|read|archive [ID] [--format text|json]
               automaton search "query" [--project ID_OR_NAME] [--archive active|archived|all]
                   [--origin raw|compressed|all] [--cached] [--offset N] [--limit 1..100] [--format text|json]
               automaton chat history ID_OR_NAME [--chapters] [--message ID] [--offset N] [--limit 1..100]
                   [--content-offset N] [--max-chars 1..16000] [--format text|json]
               automaton completion powershell|bash|zsh

        run is non-interactive. It does not start connection listeners or schedulers.
          --attach PATH              Attach a file (repeat up to 8; total 32 MiB; relative to the working folder)
          --read-only                Local review tools only: read, glob, question; no binary staging/remote sends
          --cwd PATH                 Working folder (default: current folder)
          --resume STATE_ID          Continue a saved local chat/run; uses its folder
          --provider ID --model ID   Override the configured conversation model
          --effort LEVEL             Provider-supported reasoning effort
          --format text|json|jsonl   Answer/result output (default: text)
          --stdin                    Read the prompt from standard input
          --allow-tool ID[,ID]       Explicitly permit exact tool ids; default denies tools
          --max-requests N           All model send attempts, including nested/retry (default: 20)
          --max-tool-calls N         All host tool calls, including nested (default: 256)
          --max-total-tokens N       Aggregate token allowance with conservative reservations
          --timeout SECONDS          Execution timeout; stdin has the same bound (default: 600)
          --max-output-chars N       Generated text budget (default: 1000000)
          --max-tokens N             Per-request output token limit
          --temperature NUMBER      From 0 to 2, using a decimal point
          --help, -h                 Show help without initializing the application
          --version                  Show executable version

        Questions return input-required. Permissions for allowed tools are approved
        by the explicit tool allowlist; this is application policy, not OS isolation.
        Background process requests are unavailable in run mode.
        Read-only run still needs --allow-tool read,glob for file access. Conflicting
        allow entries and startup --mcp selections are refused. Local chat review
        can be switched in Menu > Local chat tools when no turn/switch owns the chat.
        Review restricts foreground model tools, not explicit human menu actions,
        application history/cache writes or independent hosted/background work.
        AUTOMATON_CLI_HOME selects an absolute, isolated CLI data directory.
        MCP is opt-in: chat/run --mcp NAME (repeatable). Enabled configuration alone
        never starts a server. mcp set --file CONFIG.json saves one server definition;
        show/enable/disable/test take NAME; remove NAME requires --yes.
        MCP test launches/connects that server without publishing tools and supports
        --timeout 1..300. list/show redact argument values, environment and headers.
        Management commands support --format text|json and start no model/scheduler.
        doctor inspects local model/browser/MCP configuration without starting services.
        tools list describes registered built-ins and mode restrictions (default: run).
        review inspects Git changes against HEAD without services or profile writes.
        Menu > Review changes also shows changes observed during the latest local turn.
        Review is read-only and cannot establish authorship of concurrent edits.
        Diagnostics do not test authentication/connectivity, discover MCP tools, migrate
        configuration or create a database. doctor returns 5 if no usable model is configured.
        One CLI process may use a profile at a time; busy profiles return exit 75.
        Project add: project add PATH [--name TEXT]. Rename: AREA rename ID NAME.
        Chat create: chat create --project ID [--name TEXT]. Clone: chat clone ID [--name TEXT].
        Chat import: chat import FILE (--project ID | --standalone) --yes [--name TEXT].
        Lists accept --format json;
        chat list also accepts --project ID and --all. Chat export accepts json/markdown.
        Delete/remove require --yes; project remove only unregisters empty projects.
        Goal actions: list, show, create TEXT --cwd PATH [--name TEXT], edit ID,
        status ID active|blocked|cancelled, complete ID --yes, delete ID --yes,
        focus ID --chat CHAT, task-add ID TEXT, task-edit ID TASK,
        task-move ID TASK [--after TASK], task-remove ID TASK --yes,
        task-status ID TASK todo|doing|done|blocked|skipped [--evidence TEXT],
        criterion-add ID TEXT [--proof any|check|human] [--check COMMAND],
        criterion-edit ID CRITERION, criterion-remove ID CRITERION --yes,
        criterion-status ID CRITERION unverified|met|notmet --yes [--evidence TEXT],
        gate ID, check-plan ID, check ID --yes [--item CRITERION],
        review-accept ID --yes, review-return ID COMMENT, note ID TEXT,
        journal ID [--limit N] [--before CURSOR], scope-accept/reject ID CHANGE --yes.
        Calendar: list [--all|--status STATUS], show ID, history ID, source ID,
        preview/create --file DEFINITION.json --chat CHAT, edit ID --file PATCH.json,
        pause/resume ID, skip/cancel/delete ID --yes,
        complete ID --yes [--date YYYY-MM-DD|--series]. --definition JSON replaces --file.
        Management commands do not start a scheduler. Keep the interactive CLI running
        for scheduled execution. Inbox list supports --status active|unread|read|archived|all.
        Legacy run aliases: --goal/-g, --model/-m, --temperature/-t,
        --iterations/-i (model request budget). Agent selection is not yet supported.
        config show [--format text|json]       Redacted settings; no connectivity test
        config set KEY VALUE [--format json]  Update one supported setting
        config set systemPrompt --value-file FILE  Assistant instructions (UTF-8)
        config import-providers --file FILE --provider ID [--provider ID ...]
          Import selected entries from a JSON object's providers section.
          Existing IDs require --replace --yes. Other sections are ignored.
          --api-key-env NAME supplies a credential for exactly one selected provider.
          Credentials are stored in the profile, never printed by these commands.
          Supported keys: theme, permissionOverride (none|ask|all), llm.provider,
          llm.model, llm.temperature (0–2|null), llm.maxTokens (1–16000000|null),
          llm.contextLimitTokens (1–16000000), llm.recentMessagesToKeep (0–10000),
          llm.summaryMaxCharacters (1–1000000), systemPrompt (up to 65536 characters).
          Empty systemPrompt restores the default assistant instructions.

        Exit codes: 0 success, 1 failure, 2 usage/config, 3 permission denied,
        4 input required, 5 unavailable, 6 budget exhausted, 75 profile in use,
        124 timeout, 130 cancelled.
        """;

    internal static string Completion(string shell) => shell switch
    {
        "powershell" => "Register-ArgumentCompleter -Native -CommandName automaton -ScriptBlock { param($wordToComplete) 'chat','run','project','goal','calendar','inbox','search','mcp','browser','doctor','tools','review','profile','config','models','devices','completion','--help','--version' | Where-Object { $_ -like \"$wordToComplete*\" } | ForEach-Object { [System.Management.Automation.CompletionResult]::new($_, $_, 'ParameterValue', $_) } }",
        "bash" => "complete -W 'chat run project goal calendar inbox search mcp browser doctor tools review profile config models devices completion --help --version' automaton",
        "zsh" => "#compdef automaton\n_arguments '1:command:(chat run project goal calendar inbox search mcp browser doctor tools review profile config models devices completion --help --version)'",
        _ => throw new ArgumentException("Unknown completion shell.")
    };
}
