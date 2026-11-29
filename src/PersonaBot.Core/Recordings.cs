using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Automaton.Core.Interfaces;
using Automaton.Core.Services.ComputerUse;

namespace PersonaBot;

public readonly record struct RecordingClassification
{
    private static readonly Dictionary<string, RecordingCategory> Categories =
        Enum.GetValues<RecordingCategory>().ToDictionary(Label, category => category, StringComparer.OrdinalIgnoreCase);

    public RecordingClassification(RecordingCategory category, int priority)
    {
        if (!Enum.IsDefined(category)) throw new ArgumentOutOfRangeException(nameof(category));
        if (priority is < 0 or > 10) throw new ArgumentOutOfRangeException(nameof(priority), "Priority must be from 0 to 10.");
        Category = category;
        Priority = priority;
    }

    public RecordingCategory Category { get; }
    public int Priority { get; }

    public static string Label(RecordingCategory category) => category switch
    {
        RecordingCategory.UiIssue => "UI Issue",
        RecordingCategory.FunctionalIssue => "Functional Issue",
        RecordingCategory.ObservedError => "Observed Error",
        _ => "Uncategorized"
    };

    /// <summary>The category as the person reads it. <see cref="Label"/> stays English: it is what the bots' tools accept and report.</summary>
    public static string DisplayLabel(RecordingCategory category) => RecordingDetailsLabels.Category(category);

    internal static RecordingClassification Parse(JsonElement args)
    {
        var category = RecordingCategory.Uncategorized;
        if (args.TryGetProperty("category", out var value))
        {
            if (value.ValueKind != JsonValueKind.String || !Categories.TryGetValue(value.GetString()!, out category))
                throw new ArgumentException("Use UI Issue, Functional Issue, Observed Error, or Uncategorized.");
        }
        var priority = 0;
        if (args.TryGetProperty("priority", out value) &&
            (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out priority)))
            throw new ArgumentException("Priority must be a whole number from 0 to 10.");
        return new RecordingClassification(category, priority);
    }

    internal static Dictionary<string, JsonSchemaProperty> ToolProperties(Dictionary<string, JsonSchemaProperty> properties)
    {
        properties["category"] = new() { Type = "string", Description = "The type of evidence being captured.", Enum = Categories.Keys.ToList() };
        properties["priority"] = new() { Type = "integer", Description = "Issue priority from 0 (low) to 10 (high). Defaults to 0." };
        return properties;
    }
}

/// <summary>
/// Evidence on the person's timeline: what the desktop showed (with the bots' marks and pointer drawn in),
/// who captured it and why. Frames are JPEG files in the recording's own folder, listed with their time
/// offsets in frames.txt.
/// </summary>
public sealed record Recording(
    string Id, RecordingKind Kind, string? PersonaId, string? ChatId, string MadeBy, string Reason, string? Summary,
    DateTimeOffset StartedAt, DateTimeOffset? EndedAt, string Folder, int FrameCount, RecordingClassification Classification = default)
{
    public const string FramesFile = "frames.txt";

    public RecordingIssueStatus? IssueStatus { get; init; }
    public string IssueNotes { get; init; } = "";

    /// <summary>A video still being recorded.</summary>
    public bool IsLive => Kind == RecordingKind.Video && EndedAt == null;

    public TimeSpan Duration => (EndedAt ?? DateTimeOffset.UtcNow) - StartedAt;

    public static string FrameName(int index) => $"frame-{index:D5}.jpg";

    public string FramePath(int index) => Path.Combine(Folder, FrameName(index));

    /// <summary>The frames written so far, in order, with their offsets from the start.</summary>
    public IReadOnlyList<(int Index, TimeSpan Offset)> Frames()
    {
        var list = Path.Combine(Folder, FramesFile);
        if (!File.Exists(list)) return [];
        var frames = new List<(int, TimeSpan)>();
        using var stream = new FileStream(list, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2 && int.TryParse(parts[0], CultureInfo.InvariantCulture, out var index) && long.TryParse(parts[1], CultureInfo.InvariantCulture, out var ms))
                frames.Add((index, TimeSpan.FromMilliseconds(ms)));
        }
        return frames;
    }
}

/// <summary>The recordings, in PersonaBot's database (PersonaBotRecordings), with their frames under Recordings/ in the data folder.</summary>
public sealed class RecordingStore
{
    private readonly Automaton.Core.Services.ConfigDatabase _db;

    public RecordingStore()
    {
        Trace.WriteLine($"RecordingStore ctor: recordings in {Directory}");
        _db = PersonaBotDatabase.EnsureReady();
    }

    /// <summary>Where recordings' folders go.</summary>
    public static string Directory => Path.Combine(Settings.Root, "Recordings");

    /// <summary>The newest recordings, oldest first (the timeline's order), for one persona or for everyone.</summary>
    public IReadOnlyList<Recording> List(string? personaId, int limit = 200, string? projectId = null, string? chatId = null,
        (DateTimeOffset StartedAt, string Id)? before = null)
    {
        if (limit < 1)
        {
            Trace.TraceWarning($"RecordingStore.List: refused limit {limit}");
            throw new ArgumentOutOfRangeException(nameof(limit));
        }
        Trace.WriteLine($"RecordingStore.List enter: persona {personaId ?? "everyone"}, project {projectId ?? "any"}, limit {limit}");
        var rows = _db.Query(@"SELECT * FROM PersonaBotRecordings
            WHERE (@Persona IS NULL OR PersonaId = @Persona)
              AND (@Project IS NULL OR ChatId IN (SELECT Id FROM Threads WHERE ProjectId = @Project))
              AND (@Chat IS NULL OR ChatId = @Chat)
              AND (@Before IS NULL OR StartedAt < @Before OR (StartedAt = @Before AND Id < @BeforeId))
            ORDER BY StartedAt DESC, Id DESC LIMIT @Limit", ChatStore.P("@Persona", personaId), ChatStore.P("@Chat", chatId),
            ChatStore.P("@Project", projectId), ChatStore.P("@Limit", limit),
            ChatStore.P("@Before", before?.StartedAt.ToString("O", CultureInfo.InvariantCulture)), ChatStore.P("@BeforeId", before?.Id));
        var list = rows.Select(Read).Reverse().ToList();
        Trace.WriteLine($"RecordingStore.List exit: {list.Count} recordings ({list.Count(r => r.IsLive)} live)");
        return list;
    }

    public Recording? Get(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        var recording = _db.Query("SELECT * FROM PersonaBotRecordings WHERE Id = @Id", ChatStore.P("@Id", id)).Select(Read).FirstOrDefault();
        Trace.WriteLine($"RecordingStore.Get: {id} {(recording == null ? "not found" : $"{recording.Kind}, {recording.FrameCount} frames")}");
        return recording;
    }

    /// <summary>Saves a screenshot: one frame, finished at once.</summary>
    public Recording AddScreenshot(byte[] jpeg, string reason, string madeBy, string? personaId, string? chatId, RecordingClassification classification = default)
    {
        ArgumentNullException.ThrowIfNull(jpeg);
        Trace.WriteLine($"RecordingStore.AddScreenshot enter: {jpeg.Length} bytes by {madeBy}, persona {personaId ?? "none"}, chat {chatId ?? "none"}");
        var recording = Begin(RecordingKind.Screenshot, reason, madeBy, personaId, chatId, classification);
        File.WriteAllBytes(recording.FramePath(1), jpeg);
        File.WriteAllText(Path.Combine(recording.Folder, Recording.FramesFile), "1 0\n");
        var done = recording with { EndedAt = recording.StartedAt, FrameCount = 1 };
        Finish(done);
        Trace.WriteLine($"RecordingStore.AddScreenshot: {done.Id} by {madeBy}: {reason}");
        return done;
    }

    /// <summary>Starts a video: registered at once (so the timeline shows it live), frames added by <see cref="ScreenRecording"/>.</summary>
    public ScreenRecording StartVideo(string reason, string madeBy, string? personaId, string? chatId, RecordingClassification classification = default)
    {
        Trace.WriteLine($"RecordingStore.StartVideo enter: by {madeBy}, persona {personaId ?? "none"}, chat {chatId ?? "none"}");
        var recording = Begin(RecordingKind.Video, reason, madeBy, personaId, chatId, classification);
        Trace.WriteLine($"RecordingStore.StartVideo: {recording.Id} by {madeBy}: {reason}");
        return new ScreenRecording(this, recording);
    }

    public void SetClassification(string id, RecordingClassification classification)
    {
        var updated = _db.Execute("UPDATE PersonaBotRecordings SET Category = @Category, Priority = @Priority WHERE Id = @Id",
            ChatStore.P("@Category", classification.Category.ToString()), ChatStore.P("@Priority", classification.Priority), ChatStore.P("@Id", id));
        if (updated == 0) throw new ArgumentException(Loc.Text("This recording has been removed."), nameof(id));
    }

    /// <summary>Saves the fields edited in the viewer, preserving changes to other fields since it opened.</summary>
    public void SaveDetails(Recording original, RecordingClassification classification, RecordingIssueStatus? issueStatus, string issueNotes)
    {
        if (issueStatus is { } status && !Enum.IsDefined(status)) throw new ArgumentOutOfRangeException(nameof(issueStatus));
        ArgumentNullException.ThrowIfNull(issueNotes);
        WriteDetails(original.Id, null, new CompanionRecordingEdit(
            classification.Category != original.Classification.Category ? classification.Category : null,
            classification.Priority != original.Classification.Priority ? classification.Priority : null,
            issueStatus != original.IssueStatus, issueStatus, issueNotes != original.IssueNotes ? issueNotes : null));
    }

    public void SaveDetailsForChat(string chatId, string id, CompanionRecordingEdit edit) => WriteDetails(id, chatId, edit);

    private void WriteDetails(string id, string? chatId, CompanionRecordingEdit edit)
    {
        if (edit.Category is { } category && !Enum.IsDefined(category) || edit.Priority is < 0 or > 10 ||
            edit.Status is { } status && !Enum.IsDefined(status))
            throw new ArgumentException(Loc.Text("Invalid companion request."));
        var updated = _db.Execute("""
            UPDATE PersonaBotRecordings
            SET Category = COALESCE(@Category, Category),
                Priority = COALESCE(@Priority, Priority),
                IssueStatus = CASE WHEN @StatusChanged THEN @IssueStatus ELSE IssueStatus END,
                IssueNotes = COALESCE(@IssueNotes, IssueNotes)
            WHERE Id = @Id AND (@Chat IS NULL OR ChatId = @Chat)
            """,
            ChatStore.P("@Category", edit.Category?.ToString()), ChatStore.P("@Priority", edit.Priority),
            ChatStore.P("@StatusChanged", edit.ChangeStatus), ChatStore.P("@IssueStatus", edit.Status?.ToString()),
            ChatStore.P("@IssueNotes", edit.Notes), ChatStore.P("@Id", id), ChatStore.P("@Chat", chatId));
        if (updated == 0) throw new ArgumentException(Loc.Text("This recording has been removed."));
    }

    /// <summary>Updates only a recording in the calling chat, optionally requiring the classification seen before review.</summary>
    internal bool SetClassificationForChat(string chatId, string id, RecordingClassification classification,
        RecordingClassification? expected = null) =>
        _db.Execute("""
            UPDATE PersonaBotRecordings SET Category = @Category, Priority = @Priority
            WHERE Id = @Id AND ChatId = @Chat
              AND (@PreviousCategory IS NULL OR (Category = @PreviousCategory AND Priority = @PreviousPriority))
            """, ChatStore.P("@Category", classification.Category.ToString()), ChatStore.P("@Priority", classification.Priority),
            ChatStore.P("@Id", id), ChatStore.P("@Chat", chatId), ChatStore.P("@PreviousCategory", expected?.Category.ToString()),
            ChatStore.P("@PreviousPriority", expected?.Priority)) == 1;

    /// <summary>Deletes a recording and its frames.</summary>
    public void Delete(string id)
    {
        Trace.WriteLine($"RecordingStore.Delete enter: {id}");
        var recording = Get(id) ?? throw new ArgumentException($"There is no recording '{id}'.");
        _db.Execute("DELETE FROM PersonaBotRecordings WHERE Id = @Id", ChatStore.P("@Id", id));
        if (System.IO.Directory.Exists(recording.Folder)) System.IO.Directory.Delete(recording.Folder, recursive: true);
        else Trace.WriteLine($"RecordingStore.Delete: {id} had no folder at {recording.Folder}");
        Trace.WriteLine($"RecordingStore.Delete: {id}");
    }

    internal void Finish(Recording recording)
    {
        Trace.WriteLine($"RecordingStore.Finish: {recording.Id} ({recording.Kind}), {recording.FrameCount} frames, summary {recording.Summary?.Length ?? 0} chars");
        _db.Execute("UPDATE PersonaBotRecordings SET Summary = @Summary, EndedAt = @Ended, FrameCount = @Frames WHERE Id = @Id",
            ChatStore.P("@Summary", (object?)recording.Summary ?? DBNull.Value),
            ChatStore.P("@Ended", recording.EndedAt?.ToString("O", CultureInfo.InvariantCulture) ?? (object)DBNull.Value),
            ChatStore.P("@Frames", recording.FrameCount), ChatStore.P("@Id", recording.Id));
    }

    private Recording Begin(RecordingKind kind, string reason, string madeBy, string? personaId, string? chatId, RecordingClassification classification)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(madeBy);
        var why = (reason ?? "").Trim();
        if (why.Length == 0)
        {
            Trace.TraceWarning($"RecordingStore.Begin: refused a {kind} by {madeBy}: no reason given");
            throw new ArgumentException("Say why: a recording needs a reason.");
        }
        if (why.Length > 300)
        {
            Trace.TraceWarning($"RecordingStore.Begin: refused a {kind} by {madeBy}: reason of {why.Length} chars");
            throw new ArgumentException("Keep the reason to 300 characters.");
        }
        var started = DateTimeOffset.UtcNow;
        var id = started.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..6];
        var folder = Path.Combine(Directory, id);
        System.IO.Directory.CreateDirectory(folder);
        var recording = new Recording(id, kind, personaId, chatId, madeBy.Trim(), why, null, started, null, folder, 0, classification);
        _db.Execute(@"INSERT INTO PersonaBotRecordings (Id, Kind, PersonaId, ChatId, MadeBy, Reason, StartedAt, Folder, FrameCount, Category, Priority)
                VALUES (@Id, @Kind, @Persona, @Chat, @By, @Reason, @Started, @Folder, 0, @Category, @Priority)",
            ChatStore.P("@Id", id), ChatStore.P("@Kind", kind.ToString()), ChatStore.P("@Persona", (object?)personaId ?? DBNull.Value),
            ChatStore.P("@Chat", (object?)chatId ?? DBNull.Value), ChatStore.P("@By", recording.MadeBy), ChatStore.P("@Reason", why),
            ChatStore.P("@Started", started.ToString("O", CultureInfo.InvariantCulture)), ChatStore.P("@Folder", id),
            ChatStore.P("@Category", classification.Category.ToString()), ChatStore.P("@Priority", classification.Priority));
        Trace.WriteLine($"RecordingStore.Begin: {kind} {id} in {folder}");
        return recording;
    }

    private static Recording Read(Dictionary<string, object?> row) => new(
        (string)row["Id"]!, Enum.Parse<RecordingKind>((string)row["Kind"]!), row["PersonaId"] as string, row["ChatId"] as string,
        (string)row["MadeBy"]!, (string)row["Reason"]!, row["Summary"] as string,
        DateTimeOffset.Parse((string)row["StartedAt"]!, CultureInfo.InvariantCulture),
        row["EndedAt"] is string ended ? DateTimeOffset.Parse(ended, CultureInfo.InvariantCulture) : null,
        Path.Combine(Directory, (string)row["Folder"]!), Convert.ToInt32(row["FrameCount"], CultureInfo.InvariantCulture),
        new RecordingClassification(Enum.Parse<RecordingCategory>((string)row["Category"]!), Convert.ToInt32(row["Priority"], CultureInfo.InvariantCulture)))
    {
        IssueStatus = row["IssueStatus"] is string status ? Enum.Parse<RecordingIssueStatus>(status) : null,
        IssueNotes = (string)row["IssueNotes"]!
    };
}

/// <summary>
/// A video being recorded: frames are written as they arrive, up to <see cref="MaxDuration"/>; then it
/// stops itself. Thread-safe: frames come from the screen feed, Stop from a tool or a button.
/// </summary>
public sealed class ScreenRecording
{
    public static readonly TimeSpan MaxDuration = TimeSpan.FromMinutes(10);

    private readonly RecordingStore _store;
    private readonly object _gate = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private Recording _recording;

    internal ScreenRecording(RecordingStore store, Recording recording)
    {
        _store = store;
        _recording = recording;
        Trace.WriteLine($"ScreenRecording ctor: {recording.Id}, limit {MaxDuration.TotalMinutes:0} minutes");
    }

    public Recording Recording { get { lock (_gate) return _recording; } }

    public TimeSpan Elapsed => _clock.Elapsed;

    public bool IsStopped { get { lock (_gate) return _recording.EndedAt != null; } }

    /// <summary>Raised once when the recording stops (by request or at the time limit), with the finished recording.</summary>
    public event Action<Recording>? Stopped;

    /// <summary>Adds a frame; returns false once the recording has stopped. At the time limit it stops itself.</summary>
    public bool AddFrame(byte[] jpeg)
    {
        ArgumentNullException.ThrowIfNull(jpeg);
        Recording? finishedNow = null;
        lock (_gate)
        {
            if (_recording.EndedAt != null) return false;
            var index = _recording.FrameCount + 1;
            File.WriteAllBytes(_recording.FramePath(index), jpeg);
            File.AppendAllText(Path.Combine(_recording.Folder, Recording.FramesFile), $"{index} {(long)_clock.Elapsed.TotalMilliseconds}\n");
            _recording = _recording with { FrameCount = index };
            if (_clock.Elapsed >= MaxDuration) finishedNow = FinishLocked(Loc.Format("Stopped at the {0:0}-minute limit.", MaxDuration.TotalMinutes));
        }
        if (finishedNow != null) Stopped?.Invoke(finishedNow);
        return true;
    }

    /// <summary>Stops the recording with a summary of what it shows; returns the finished recording. Stopping twice is harmless.</summary>
    public Recording Stop(string? summary)
    {
        Trace.WriteLine($"ScreenRecording.Stop enter: {Recording.Id}, summary {summary?.Length ?? 0} chars");
        Recording finished;
        lock (_gate)
        {
            if (_recording.EndedAt != null)
            {
                Trace.WriteLine($"ScreenRecording.Stop exit: {_recording.Id} had already stopped");
                return _recording;
            }
            finished = FinishLocked(summary);
        }
        Stopped?.Invoke(finished);
        return finished;
    }

    private Recording FinishLocked(string? summary)
    {
        var clean = string.IsNullOrWhiteSpace(summary) ? null : summary.Trim();
        if (clean is { Length: > 1000 }) clean = clean[..1000];
        _recording = _recording with { Summary = clean, EndedAt = DateTimeOffset.UtcNow };
        _store.Finish(_recording);
        Trace.WriteLine($"ScreenRecording: {_recording.Id} stopped with {_recording.FrameCount} frames after {_clock.Elapsed.TotalSeconds:F0}s");
        return _recording;
    }
}

/// <summary>What the app gives the bots' recording tools: it knows the screen, the persona and the chat.</summary>
public interface IScreenRecorder
{
    /// <summary>The video being recorded, if any.</summary>
    Recording? Active { get; }

    Task<Recording> SnapshotAsync(string reason, string madeBy, CancellationToken token, RecordingClassification classification = default, string? chatId = null);

    Task<Recording> StartAsync(string reason, string madeBy, CancellationToken token, RecordingClassification classification = default, string? chatId = null);

    /// <summary>Stops the video being recorded; null when none was.</summary>
    Task<Recording?> StopAsync(string? summary, CancellationToken token, string? chatId = null);
}

/// <summary>
/// cu_snapshot: a bot keeps one moment of the screen on the person's timeline, with why. Mark what matters
/// with cu_mark first: the screenshot includes the marks.
/// </summary>
public sealed class SnapshotTool(Func<IScreenRecorder?> recorder, string madeBy = "Bot") : ITool
{
    public string Id => "cu_snapshot";

    public string Description =>
        "Save a screenshot of the desktop to the person's timeline, with the reason you took it (for example an issue you found, or a result). " +
        "It includes your cu_mark marks and pointer, then clears the captured marks when the screenshot is saved. " +
        "Set an issue category and priority when applicable. The person can open it later, so say exactly what it shows.";

    public JsonSchema Parameters { get; } = new()
    {
        Properties = RecordingClassification.ToolProperties(new()
        {
            ["reason"] = new() { Type = "string", Description = "What this screenshot shows and why it matters, in one or two sentences." }
        }),
        Required = ["reason"]
    };

    /// <summary>The same tool for one persona, so the timeline says which bot took it.</summary>
    public SnapshotTool For(string persona) => new(recorder, persona);

    public async Task<ToolResult> ExecuteAsync(string args, ToolContext context)
    {
        ArgumentNullException.ThrowIfNull(args);
        Trace.WriteLine($"SnapshotTool.ExecuteAsync enter: by {madeBy}, chat {context.SessionId}");
        if (recorder() == null) Trace.TraceWarning("SnapshotTool.ExecuteAsync: no recorder in this window");
        var target = recorder() ?? throw new InvalidOperationException("Screenshots aren't available in this window.");
        using var doc = JsonDocument.Parse(args);
        var reason = doc.RootElement.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() ?? "" : "";
        var saved = await target.SnapshotAsync(reason, madeBy, context.CancellationToken, RecordingClassification.Parse(doc.RootElement), context.SessionId);
        Trace.WriteLine($"SnapshotTool.ExecuteAsync exit: saved {saved.Id}");
        return new ToolResult
        {
            Title = "Screenshot saved",
            Output = $"Saved screenshot {saved.Id} to the person's timeline at {saved.StartedAt.ToLocalTime():HH:mm:ss}: \"{saved.Reason}\"."
        };
    }
}

/// <summary>
/// cu_record: a bot records the screen while it reproduces a problem or demonstrates something, then
/// stops with a summary. The recording appears live on the person's timeline.
/// </summary>
public sealed class RecordTool(Func<IScreenRecorder?> recorder, string madeBy = "Bot") : ITool
{
    public string Id => "cu_record";

    public string Description =>
        "Record the desktop as a video on the person's timeline. Use action=start with a reason before you reproduce an issue or demonstrate steps, " +
        "set an issue category and priority when applicable, do the steps visibly, then action=stop with a summary. Recordings include your marks and pointer, " +
        $"and stop by themselves after {ScreenRecording.MaxDuration.TotalMinutes:0} minutes.";

    public JsonSchema Parameters { get; } = new()
    {
        Properties = RecordingClassification.ToolProperties(new()
        {
            ["action"] = new() { Type = "string", Description = "start or stop.", Enum = ["start", "stop"] },
            ["reason"] = new() { Type = "string", Description = "For start: what you are about to record and why." },
            ["summary"] = new() { Type = "string", Description = "For stop: what the recording shows (the issue found, or the outcome)." }
        }),
        Required = ["action"]
    };

    public RecordTool For(string persona) => new(recorder, persona);

    public async Task<ToolResult> ExecuteAsync(string args, ToolContext context)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (recorder() == null) Trace.TraceWarning("RecordTool.ExecuteAsync: no recorder in this window");
        var target = recorder() ?? throw new InvalidOperationException("Recording isn't available in this window.");
        using var doc = JsonDocument.Parse(args);
        string Text(string name) => doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        Trace.WriteLine($"RecordTool.ExecuteAsync enter: action \"{Text("action")}\" by {madeBy}, chat {context.SessionId}");
        switch (Text("action"))
        {
            case "start":
                if (target.Active is { } active &&
                    (string.IsNullOrEmpty(context.SessionId) || active.ChatId == context.SessionId))
                {
                    Trace.TraceWarning($"RecordTool.ExecuteAsync: refused start: {active.Id} by {active.MadeBy} is already recording");
                    throw new InvalidOperationException($"A recording is already running (\"{active.Reason}\", by {active.MadeBy}). Stop it first.");
                }
                var started = await target.StartAsync(Text("reason"), madeBy, context.CancellationToken, RecordingClassification.Parse(doc.RootElement), context.SessionId);
                Trace.WriteLine($"RecordTool.ExecuteAsync exit: started {started.Id}");
                return new ToolResult { Title = "Recording", Output = $"Recording {started.Id} to the person's timeline: \"{started.Reason}\". Do the steps visibly, then call cu_record with action=stop and a summary." };
            case "stop":
                var stopped = await target.StopAsync(Text("summary"), context.CancellationToken, context.SessionId);
                Trace.WriteLine($"RecordTool.ExecuteAsync exit: {(stopped == null ? "nothing was recording" : $"stopped {stopped.Id}, {stopped.FrameCount} frames")}");
                return stopped == null
                    ? new ToolResult { Title = "Recording", Output = "No recording was running." }
                    : new ToolResult { Title = "Recording saved", Output = $"Saved a {stopped.Duration.TotalSeconds:0}-second recording ({stopped.FrameCount} frames) to the person's timeline." };
            default:
                Trace.TraceWarning($"RecordTool.ExecuteAsync: refused unknown action \"{Text("action")}\"");
                throw new ArgumentException("action must be start or stop.");
        }
    }
}
