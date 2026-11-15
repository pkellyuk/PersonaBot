using System.Text;
using System.Text.Json;
using Automaton.Core.Interfaces;
using Automaton.Core.Services.ComputerUse;
using Automaton.Core.Services.TaskLists;
using Automaton.Tools.Tools;

namespace PersonaBot;

public sealed class GuestTools
{
    private readonly Dictionary<string, ITool> _tools;
    private readonly IGuestShell _shell;
    public IReadOnlyCollection<string> Ids => _tools.Keys;
    /// <param name="taskLists">
    /// Where each chat's task list is kept (Automaton's <see cref="ChatTaskListStore"/>); with one, bots get the
    /// task_list tool and the chat shows the list. Smoke checks pass none.
    /// </param>
    public GuestTools(GuestComputer computer, IGuestShell shell, ITextRecognizer? recognizer = null, ChatTaskListStore? taskLists = null)
    {
        ArgumentNullException.ThrowIfNull(computer);
        ArgumentNullException.ThrowIfNull(shell);
        _shell = shell;
        TaskLists = taskLists;
        Session = new ComputerUseSession((IComputerScreen)computer, new GridOverlayRenderer(), computer, recognizer);
        ITool[] tools = [new BeginGuest(Session), new ComputerUseEndTool(Session), new ComputerUseScreensTool(Session),
            new ComputerUseGridTool(Session), new ComputerUseZoomOutTool(Session), new ComputerUseScreenshotTool(Session),
            new ComputerUseClickTool(Session), new ComputerUseClickAtTool(Session), new ComputerUseMoveTool(Session),
            new ComputerUseDragTool(Session), new ComputerUseScrollTool(Session), new ComputerUseTypeTool(Session),
            new ComputerUseKeyTool(Session), new ComputerUseFindTextTool(Session), new ComputerUsePeekTool(Session),
            new ShellTool(shell), new ReadTool(shell), new WriteTool(shell),
            new SnapshotTool(() => Recorder), new RecordTool(() => Recorder),
            new MarkTool(computer.GetVirtualDesktopBounds, (marks, replace) => MarksChanged?.Invoke(marks, replace))];
        _tools = tools.ToDictionary(t => t.Id, StringComparer.Ordinal);
        if (taskLists != null) _tools[TaskListToolInfo.ToolId] = new TaskListTool(() => taskLists);
        // xidentify: a local model tags the screen. Always offered; it says so when this computer has none.
        var tags = new ScreenTagTool(() => Tagger, token => computer.CaptureAsync(token), (marks, replace) => MarksChanged?.Invoke(marks, replace));
        _tools[tags.Id] = tags;
        // Take control / give back: a bot may take the desktop back itself, saying why (TakeControlTool).
        var take = new TakeControlTool(() => PersonHasControl, (reason, chat) =>
        {
            if (!PersonHasControl) return true;
            if (ControlTakenBack is not { } handler) return false;
            PersonHasControl = false;
            handler(reason, chat);
            return true;
        });
        _tools[take.Id] = take;
        var find = new FindInRecordingsTool(() => RecordingSearch);
        _tools[find.Id] = find;
        System.Diagnostics.Trace.WriteLine($"GuestTools: {_tools.Count} tools, task lists {(taskLists == null ? "off" : "on")}");
    }
    public ComputerUseSession Session { get; }

    /// <summary>The tools that press keys or move the guest's pointer, which take turns with the person's input (RunControl).</summary>
    public static readonly IReadOnlySet<string> InputToolIds = new HashSet<string>(StringComparer.Ordinal)
    {
        "cu_click", "cu_click_at", "cu_move", "cu_drag", "cu_scroll", "cu_type", "cu_key", "cu_focus_window"
    };

    /// <summary>Whether a tool uses the guest's mouse or keyboard.</summary>
    public static bool UsesInput(string tool)
    {
        ArgumentNullException.ThrowIfNull(tool);
        return InputToolIds.Contains(tool);
    }

    /// <summary>Each chat's task list, keyed by chat id; null when bots don't keep one.</summary>
    public ChatTaskListStore? TaskLists { get; }

    /// <summary>Where cu_snapshot and cu_record save to: the app's timeline. Null where there is none (smoke checks).</summary>
    public IScreenRecorder? Recorder { get; set; }

    /// <summary>The timeline find_in_recordings searches; null where there is none (smoke checks).</summary>
    public IRecordingSearch? RecordingSearch { get; set; }

    /// <summary>The host's local vision model for cu_tags; null where there is none.</summary>
    public IScreenTagger? Tagger { get; set; }

    private volatile bool _personHasControl;

    /// <summary>
    /// The person has taken control of this machine's desktop (the Control switch): the bots' mouse and keyboard
    /// tools are refused, with <see cref="PersonHasControlMessage"/>, until it is given back. Looking (screenshots,
    /// grids, text) and the shell still work.
    /// </summary>
    public bool PersonHasControl { get => _personHasControl; set => _personHasControl = value; }

    /// <summary>What a bot is told when it tries the mouse or keyboard while the person has control.</summary>
    public const string PersonHasControlMessage =
        "The person has taken control of the desktop: your mouse and keyboard are switched off until they give it back. " +
        "Don't try again yourself. If the person asked you to carry on, or the task needs the desktop and they have left it, call cu_take_control with a short reason; " +
        "otherwise end your turn now with a short note of what you were about to do, and you will be told when control is given back.";

    /// <summary>Raised when a bot takes the desktop back with cu_take_control: its reason and the chat it came from.</summary>
    public event Action<string, string?>? ControlTakenBack;

    /// <summary>Raised (with the chat's id) when a bot's input was refused because the person has control.</summary>
    public event Action<string?>? InputRefused;

    /// <summary>Raised when a bot draws on the person's view with cu_mark: the marks, and whether they replace those shown.</summary>
    public event Action<IReadOnlyList<ScreenMark>, bool>? MarksChanged;
    public Dictionary<string, JsonSchema> Schemas => _tools.ToDictionary(p => p.Key, p => { p.Value.Parameters.Description = p.Value.Description; return p.Value.Parameters; });
    /// <summary>
    /// Runs one tool. With an <paramref name="account"/> (a persona's), bash, read and write run as that
    /// Linux user in its home folder; without one they run as root (the platform smoke checks).
    /// <paramref name="chatId"/> is the chat the call comes from, which task_list keeps its list under.
    /// </summary>
    public async Task<ToolResult> ExecuteAsync(string id, string arguments, CancellationToken token, GuestAccount? account = null, string? chatId = null)
    {
        token.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(arguments);
        // Bad JSON from the model becomes a tool error the bot can fix, not the end of the chat.
        using var doc = ToolArguments.Parse(id, arguments);
        ValidateArguments(doc.RootElement);
        if (!_tools.TryGetValue(id, out var tool)) throw new ArgumentException("This tool is unavailable in PersonaBot: " + id);
        if (PersonHasControl && UsesInput(id))
        {
            // Take control / give back (as Automaton's VPS handover): the bot may look, not touch.
            System.Diagnostics.Trace.WriteLine($"GuestTools.ExecuteAsync: {id} refused: the person has control (chat {chatId ?? "?"})");
            InputRefused?.Invoke(chatId);
            return new ToolResult { Title = "The person has control", Output = PersonHasControlMessage };
        }
        if (account != null && tool is ShellTool or ReadTool or WriteTool)
        {
            System.Diagnostics.Trace.WriteLine($"GuestTools.ExecuteAsync: {id} as {account.User}");
            var shell = new AccountShell(_shell, account);
            // As a persona, everything shows in its Bot terminal window on the desktop.
            tool = tool switch { ShellTool => new ShellTool(shell, account), ReadTool => new ReadTool(shell, account), _ => new WriteTool(shell, account) };
        }
        // The timeline says which bot captured each screenshot or recording.
        if (account != null && tool is SnapshotTool snapshot) tool = snapshot.For(account.DisplayName);
        if (account != null && tool is RecordTool record) tool = record.For(account.DisplayName);
        var home = account?.Home ?? "/home/tc";
        return await Task.Run(() => tool.ExecuteAsync(arguments, new ToolContext { SessionId = chatId ?? "", Directory = home, Worktree = home, CancellationToken = token }), token);
    }
    public static void ValidateArguments(JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object) throw new ArgumentException("Tool arguments must be an object.");
        foreach (var property in args.EnumerateObject())
            if (property.Name.Equals("deviceId", StringComparison.OrdinalIgnoreCase) || property.Name.Equals("machine", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("PersonaBot tools target only their own Linux guest; device and machine routing is unavailable.");
    }
    private abstract class SimpleTool : ITool
    {
        public abstract string Id { get; }
        public abstract string Description { get; }
        public abstract JsonSchema Parameters { get; }
        public abstract Task<ToolResult> ExecuteAsync(string args, ToolContext context);
        protected static JsonSchema Schema(params string[] fields) => new() { Properties = fields.ToDictionary(f => f, f => new JsonSchemaProperty { Type = "string", Description = f + " inside the Linux guest." }), Required = fields.ToList() };
        protected static string String(JsonElement args, string key) => args.GetProperty(key).GetString() ?? throw new ArgumentException(key + " is required.");
    }
    private sealed class BeginGuest(ComputerUseSession session) : SimpleTool
    {
        public override string Id => "cu_begin";
        public override string Description => "Take control of PersonaBot's Linux guest desktop. All screen, mouse and keyboard tools act only inside this guest.";
        public override JsonSchema Parameters { get; } = Schema("reason");
        public override Task<ToolResult> ExecuteAsync(string args, ToolContext context)
        {
            using var doc = JsonDocument.Parse(args);
            session.Begin(String(doc.RootElement, "reason"));
            return Task.FromResult(new ToolResult { Title = "Guest control ready", Output = "Use cu_grid to inspect the Linux guest desktop." });
        }
    }
    private sealed class ShellTool(IGuestShell shell, GuestAccount? visibleTo = null) : SimpleTool
    {
        public override string Id => "bash";
        public override string Description => "Run a Linux shell script inside the separate Linux guest, as your own Linux user in your home folder. " +
            "The command and its output appear live in your terminal window on the desktop, so the person watching sees it; you get the same output back. " +
            "Standard input is closed, so use non-interactive options (apt-get -y). For browsing, documents and anything visual, use the desktop instead. " +
            "No Windows commands or paths are available. Commands are bounded to 150 seconds.";
        public override JsonSchema Parameters { get; } = Schema("command");
        public override async Task<ToolResult> ExecuteAsync(string args, ToolContext context)
        {
            using var doc = JsonDocument.Parse(args);
            var command = String(doc.RootElement, "command");
            var script = visibleTo == null ? command : BotTerminal.VisibleCommand(command, visibleTo);
            return new ToolResult { Title = "Guest shell", Output = await shell.ExecuteAsync(script, context.CancellationToken) };
        }
    }
    private sealed class ReadTool(IGuestShell shell, GuestAccount? visibleTo = null) : SimpleTool
    {
        public override string Id => "read";
        public override string Description => "Read up to 600 lines of a file inside the Linux guest. For chunking, use bash with sed.";
        public override JsonSchema Parameters { get; } = Schema("path");
        public override async Task<ToolResult> ExecuteAsync(string args, ToolContext context)
        {
            using var doc = JsonDocument.Parse(args);
            var path = String(doc.RootElement, "path");
            var script = "head -n 600 -- " + GuestShellText.Quote(path);
            if (visibleTo != null) script = BotTerminal.WithNote("[read] " + path, script, visibleTo);
            return new ToolResult { Title = "Guest file", Output = await shell.ExecuteAsync(script, context.CancellationToken) };
        }
    }
    private sealed class WriteTool(IGuestShell shell, GuestAccount? visibleTo = null) : SimpleTool
    {
        public override string Id => "write";
        public override string Description => "Write a UTF-8 text file inside the Linux guest, replacing its existing contents. Relative paths are in your home folder, which persists.";
        public override JsonSchema Parameters { get; } = Schema("path", "content");
        public override async Task<ToolResult> ExecuteAsync(string args, ToolContext context)
        {
            using var doc = JsonDocument.Parse(args);
            var octal = GuestShellText.Octal(Encoding.UTF8.GetBytes(String(doc.RootElement, "content")));
            var path = String(doc.RootElement, "path");
            var script = "printf '%b' '" + octal + "' > " + GuestShellText.Quote(path) + "; r=$?; sync; exit $r";
            if (visibleTo != null) script = BotTerminal.WithNote("[wrote] " + path, script, visibleTo);
            return new ToolResult { Title = "Guest file saved", Output = await shell.ExecuteAsync(script, context.CancellationToken) };
        }
    }
}
