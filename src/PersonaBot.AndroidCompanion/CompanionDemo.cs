using System.Runtime.CompilerServices;
using System.Threading.Channels;
using SkiaSharp;

namespace PersonaBot;

// The demo has no socket or saved pairing. Sample data lives only for the demo session.
internal sealed class CompanionDemo : ICompanionClient
{
    private const string MachineId = "demo";
    internal const string NotificationSource = "demo";
    private const string SampleRecordingId = "sample-recording";
    private const string SampleBookingId = "sample-booking";
    private static readonly CompanionBot Bot = new("accountant", "Accountant", "accountant", "#2DD4BF",
        "Organises data and checks spreadsheets");
    private static readonly CompanionMachine Machine = new(MachineId, "Demo desktop", "Running", 2, 2048, "Demo spreadsheet");
    private static readonly string[] VerbosityOptions = ["terse", "normal", "verbose", "human"];

    private readonly DateTimeOffset _started = DateTimeOffset.Now;
    private readonly List<DemoChat> _chats = [];
    private readonly HashSet<Guid> _acceptedMessages = [];
    private readonly List<ActivityLogItem> _runs = [];
    private CompanionGuideState? _guide;
    private CompanionRecordingDetails _recordingDetails = new(RecordingCategory.Uncategorized, 0, null, "");
    private bool _hasRecording = true;
    private (float X, float Y)? _pointer;
    private string _cell = "Quarterly totals";

    private sealed class DemoChat(CompanionChat chat)
    {
        public CompanionChat Chat { get; set; } = chat;
        public List<CompanionMessage> Messages { get; } = [];
        public List<CompanionQueuedMessage> Queue { get; } = [];
        public string Verbosity { get; set; } = "normal";
        public bool SafeModeEnabled { get; set; } = true;
    }

    public CompanionDemo()
    {
        var chat = NewChat("Review sample spreadsheet");
        chat.Messages.Add(new("You", "Summarise the sample sales totals.", _started.AddMinutes(-2)));
        chat.Messages.Add(new("PersonaBot", "April was the strongest month at 64 units. Open Screen to inspect the sample spreadsheet.", _started.AddMinutes(-1)));
        chat.Queue.Add(new("sample-queue", "Check the quarterly total", false));
        AddRun("Summarised sample sales", scheduled: false);
    }

    public string Address => "";
    public bool DirectRemote => false;
    public bool HasDirectory => false;
    public void SetDirectory(CompanionDirectoryAccess? value) { }
    internal CompanionChat? NotificationChat => _chats.FirstOrDefault()?.Chat;

    public Task<CompanionReply> RequestAsync(CompanionRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Task.FromResult(Reply(request));
    }

    private CompanionReply Reply(CompanionRequest request)
    {
        var chat = _chats.Find(item => item.Chat.Key == request.Chat);
        switch (request.Action)
        {
            case "overview":
                return new(Pc: "Demo workspace", Chats: Chats(), Machines: [Machine], Bots: [Bot],
                    SupportsNewChat: true, SupportsScreenControl: true, SupportsChatCommands: true,
                    SupportsHelper: true, SupportsCalendar: true, SupportsActivityLog: true);
            case "new-chat":
                return new(CreatedChat: NewChat("New demo chat").Chat);
            case "calendar":
                return Calendar(request.CalendarWeek);
            case "calendar-run-now":
                AddRun("Reviewed sample sales", scheduled: true);
                return new(Notice: "The sample booking ran.");
            case "calendar-runs":
                return new(ActivityLog: new(_runs.Where(run => run.Scheduled).ToArray(), false));
            case "activity-log":
                var query = request.ActivityLogQuery ?? new();
                return new(SupportsActivityLog: true, ActivityLog: new(_runs
                    .Where(run => (query.Status == null || query.Status == run.Status) &&
                        run.Title.Contains(query.Search, StringComparison.OrdinalIgnoreCase)).ToArray(), false));
            case "helper-look":
                return new(Suggestion: new("April has the highest sample sales. Use Take control to select a cell.", null, []));
            case "guide-start":
                var key = chat?.Chat.Key ?? _chats.FirstOrDefault()?.Chat.Key;
                if (key == null) return new(Error: "Create a demo chat to use Guide Me.");
                _guide = new(Guid.NewGuid(), key, false, null,
                    new(Guid.NewGuid(), "point", "Select an April cell in the sample spreadsheet.", [], .65, .55));
                return new(Guide: _guide);
            case "guide-state":
                return new(Guide: _guide);
            case "guide-reply":
                if (_guide is { } active) _guide = active with { Reply = "You checked the sample spreadsheet.", Step = null };
                return new(Guide: _guide);
            case "guide-end":
                _guide = null;
                return new();
        }
        if (chat == null) return new(Error: "This demo chat is no longer open.");
        return ChatReply(request, chat);
    }

    private CompanionReply ChatReply(CompanionRequest request, DemoChat chat)
    {
        switch (request.Action)
        {
            case "history":
                return new(Messages: chat.Messages.ToArray(), Queue: chat.Queue.ToArray(),
                    SupportsChatCommands: true, SupportsQueueImmediate: true);
            case "send":
                if (request.MessageId is not { } id || _acceptedMessages.Add(id))
                {
                    var text = request.Text ?? "";
                    if (request.Upload is { } upload)
                        text = text.Length == 0 ? $"Attached {upload.Name}" : $"{text}\n\nAttached {upload.Name}";
                    AddReply(chat, text);
                }
                return new();
            case "spoken-reply":
                return new(SpokenReply: chat.Messages.LastOrDefault(message => message.Role == "PersonaBot")?.Text);
            case "stop":
                return new();
            case "cancel-queued":
            case "immediate-queued":
                if (chat.Queue.Find(item => item.Id == request.QueueId) is { } item)
                {
                    chat.Queue.Remove(item);
                    if (request.Action == "immediate-queued") AddReply(chat, item.Preview);
                }
                return new(Queue: chat.Queue.ToArray());
            case "chat-details":
            case "chat-command":
                if (request.Text is "/clear" or "/clear confirm") chat.Messages.Clear();
                return new(Goals: [new("sample-goal", "Review monthly totals", "Active", "1 of 2 tasks complete",
                    [new("Open sample spreadsheet", "Completed"), new("Check the total", "Todo")])]);
            case "chat-preferences":
                if (request.Text == "verbosity" && request.Value is { } value && VerbosityOptions.Contains(value))
                    chat.Verbosity = value;
                if (request.Text == "safe-mode" && request.Value is "on" or "confirmed-off")
                    chat.SafeModeEnabled = request.Value == "on";
                return new(ChatPreferences: new("Sample replies", chat.Verbosity, null, VerbosityOptions, [], chat.SafeModeEnabled));
            case "rename-chat":
                if (!string.IsNullOrWhiteSpace(request.Value)) chat.Chat = chat.Chat with { Title = request.Value };
                return new(Chats: Chats());
            case "pin-chat":
                chat.Chat = chat.Chat with { Pinned = request.Value == "pin" };
                return new(Chats: Chats());
            case "move-chat":
                var index = _chats.IndexOf(chat);
                var target = Math.Clamp(index + (request.Value == "up" ? -1 : 1), 0, _chats.Count - 1);
                (_chats[index], _chats[target]) = (_chats[target], _chats[index]);
                return new(Chats: Chats());
            case "delete-chat":
                _chats.Remove(chat);
                return new();
            case "message-image":
                return new(MessageImage: RenderFrame(null, "Quarterly totals"));
        }
        return RecordingReply(request);
    }

    private CompanionReply RecordingReply(CompanionRequest request)
    {
        switch (request.Action)
        {
            case "recording-list":
            case "recording-search":
                var matches = "Sample spreadsheet".Contains(request.RecordingQuery?.Search ?? "", StringComparison.OrdinalIgnoreCase);
                return new(Recordings: _hasRecording && matches
                    ? [new(SampleRecordingId, true, false, _started.AddMinutes(-2), _started.AddMinutes(-1), Bot.Name,
                        "Sample spreadsheet", "A short snapshot of the demo workspace.", _recordingDetails.Category,
                        _recordingDetails.Priority, _recordingDetails.Status, Thumbnail: RenderFrame(null, "Quarterly totals"))]
                    : []);
            case "recording-timeline":
                return new(RecordingTimesMs: [0, 1000], RecordingDetails: _recordingDetails, RecordingCount: 2,
                    RecordingStartPosition: 0, RecordingFrameLabels: ["Monthly sales", "Quarterly totals"]);
            case "recording-frames":
                return new(RecordingFrames: new byte[]?[]
                    {
                        RenderFrame(null, "Monthly sales"), RenderFrame((520, 270), "Quarterly totals")
                    }.Skip(request.RecordingOffset).ToArray());
            case "recording-edit" when request.RecordingEdit is { } edit:
                _recordingDetails = new(edit.Category ?? _recordingDetails.Category, edit.Priority ?? _recordingDetails.Priority,
                    edit.ChangeStatus ? edit.Status : _recordingDetails.Status, edit.Notes ?? _recordingDetails.Notes);
                return new(RecordingDetails: _recordingDetails);
            case "recording-delete":
                _hasRecording = false;
                return new();
            case "recording-folder":
                return new(Error: "The demo recording is bundled sample data and has no Windows folder.");
            case "recording-review-start":
            case "recording-review-status":
            case "recording-review-cancel":
                return new(RecordingReview: new(false, 1, 1, 1, 0));
            default:
                return new(Error: "That action requires a paired Windows PC.");
        }
    }

    private CompanionChat[] Chats() => _chats.Select(item => item.Chat).ToArray();

    private DemoChat NewChat(string title)
    {
        var chat = new DemoChat(new(new(MachineId, Bot.Id, Guid.NewGuid().ToString("N")),
            Machine.Name, Bot.Name, title, Bot.Colour!, DateTimeOffset.Now, null, false));
        _chats.Add(chat);
        return chat;
    }

    private void AddReply(DemoChat chat, string text)
    {
        var now = DateTimeOffset.Now;
        chat.Messages.Add(new("You", text, now));
        chat.Messages.Add(new("PersonaBot", "This is a sample reply. In the paired app, your selected bot answers from your Windows workspace.", now.AddMilliseconds(1)));
        chat.Chat = chat.Chat with { Updated = now };
    }

    private void AddRun(string title, bool scheduled)
    {
        var key = _chats.FirstOrDefault()?.Chat.Key;
        var time = DateTimeOffset.Now;
        _runs.Insert(0, new(Guid.NewGuid().ToString("N"), Bot.Id, Bot.Name, null, key?.ChatId,
            _chats.FirstOrDefault()?.Chat.Title, title, "Completed using sample data", time.AddSeconds(-4), time,
            ActivityStatus.Success, scheduled, key != null, key));
    }

    private CompanionReply Calendar(DateOnly? requested)
    {
        var today = DateOnly.FromDateTime(_started.LocalDateTime);
        var start = requested ?? today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
        var booking = start.AddDays(2).ToDateTime(new(10, 0));
        return new(SupportsCalendar: true, Calendar: new(start,
            [new("Review sample sales", Bot.Name, Bot.Colour, booking, booking.AddMinutes(15), true,
                BookingRepeat.Weekly, 0, "Open the sample sales spreadsheet and verify the quarterly total.",
                SampleBookingId, SupportsRunNow: true)], null));
    }

    public async IAsyncEnumerable<byte[]> FramesAsync(CompanionRequest request, [EnumeratorCancellation] CancellationToken token,
        Action<CompanionScreenIdentity?>? screenIdentity = null)
    {
        screenIdentity?.Invoke(new(Machine.Name, request.Chat != null));
        (float X, float Y)? previousPointer = null;
        string? previousCell = null;
        while (!token.IsCancellationRequested)
        {
            if (previousPointer != _pointer || previousCell != _cell)
            {
                previousPointer = _pointer;
                previousCell = _cell;
                yield return RenderFrame(previousPointer, previousCell);
            }
            await Task.Delay(125, token);
        }
    }

    public async Task ControlAsync(CompanionRequest request, ChannelReader<CompanionInput> commands,
        Action acquired, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        acquired();
        try
        {
            await foreach (var input in commands.ReadAllAsync(token))
            {
                if (input.Kind == "pointer")
                    _pointer = ((float)Math.Clamp(input.X, 0, 1) * 799, (float)Math.Clamp(input.Y, 0, 1) * 449);
                else if (input.Kind == "text" && input.Text is { Length: > 0 } text)
                    _cell = text.Length > 45 ? text[..45] : text;
                else if (input.Kind == "key" && input.Text is "BackSpace" && _cell.Length > 0)
                    _cell = _cell[..^1];
            }
        }
        finally { _pointer = null; }
    }

    private static byte[] RenderFrame((float X, float Y)? pointer, string cell)
    {
        using var bitmap = new SKBitmap(800, 450);
        using var canvas = new SKCanvas(bitmap);
        using var paint = new SKPaint { IsAntialias = true };
        using var title = new SKFont(SKTypeface.Default, 23);
        using var text = new SKFont(SKTypeface.Default, 16);
        canvas.Clear(SKColor.Parse("#152438"));
        Fill(20, 72, 780, 430, "#F0F5FB");
        Fill(20, 72, 780, 111, "#16766D");
        Write("PersonaBot demo   /   Sample sales", 28, 46, title, "#E9F7FF");
        Write("Sales by month", 38, 98, text, "#FFFFFF");
        Write(cell, 38, 143, text, "#18314B");
        string[] months = ["January", "February", "March", "April"];
        int[] totals = [26, 41, 38, 64];
        for (var i = 0; i < months.Length; i++)
        {
            var row = 169 + 58 * i;
            Fill(34, row, 765, row + 49, i % 2 == 0 ? "#DCE8F4" : "#E9F1FA");
            Write(months[i], 48, row + 30, text, "#18314B");
            Fill(180, row + 13, 180 + totals[i] * 7, row + 35, i == 3 ? "#16766D" : "#587FBA");
            Write(totals[i].ToString(), 673, row + 30, text, "#18314B");
        }
        if (pointer is { } point)
        {
            paint.Color = SKColor.Parse("#1844D2");
            canvas.DrawCircle(point.X, point.Y, 10, paint);
        }
        using var encoded = bitmap.Encode(SKEncodedImageFormat.Jpeg, 82);
        return encoded.ToArray();

        void Fill(int left, int top, int right, int bottom, string colour)
        {
            paint.Color = SKColor.Parse(colour);
            canvas.DrawRect(SKRect.Create(left, top, right - left, bottom - top), paint);
        }

        void Write(string value, float x, float y, SKFont font, string colour)
        {
            paint.Color = SKColor.Parse(colour);
            canvas.DrawText(value, x, y, SKTextAlign.Left, font, paint);
        }
    }
}
