using System.Diagnostics;

namespace PersonaBot;

/// <summary>
/// Helpful mode's observer, the view's side: a look around the person's pointer on the desktop on show
/// (<see cref="ObserverEyes"/>), the bot's memory of places, and the one short model call for a remark
/// (Mascot/MascotObserver runs the timing and the bubble).
/// </summary>
public sealed partial class PersonaBotView
{
    public event Action<Automaton.Core.Services.ComputerUse.ScreenPoint>? HelperLookRequested;

    public async Task<ObserverReply?> CommentOnAreaAsync(Automaton.Core.Services.ComputerUse.ScreenPoint point, CancellationToken token)
    {
        var png = _screen.FramePng();
        if (png == null || _preview) return null;
        var look = await Task.Run(() => ObserverEyes.Look(png, point.X, point.Y), token)
            ?? new ObserverLook("No readable text in this area.", null, []);
        using var frame = SkiaSharp.SKBitmap.Decode(png);
        var width = Math.Min(1000, frame.Width); var height = Math.Min(700, frame.Height);
        var left = Math.Clamp(point.X - width / 2, 0, frame.Width - width);
        var top = Math.Clamp(point.Y - height / 2, 0, frame.Height - height);
        using var crop = new SkiaSharp.SKBitmap(width, height);
        using (var canvas = new SkiaSharp.SKCanvas(crop)) canvas.DrawBitmap(frame, new SkiaSharp.SKRect(left, top, left + width, top + height), new SkiaSharp.SKRect(0, 0, width, height));
        using var image = SkiaSharp.SKImage.FromBitmap(crop);
        using var encoded = image.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        return await Observer.AskAsync(_settings, BotName, look, [], [], [], token, encoded.ToArray());
    }
    private ObserverMemory? _observerMemory;

    /// <summary>How recently the person must have moved their pointer over the desktop for the bot to look.</summary>
    public static readonly TimeSpan ObserverPresence = TimeSpan.FromMinutes(3);

    /// <summary>How long after any bot last acted on screen the observer keeps quiet: what's there is the bot's work.</summary>
    public static readonly TimeSpan ObserverAfterBots = TimeSpan.FromSeconds(90);

    /// <summary>How long the window title may take to come back from the computer before the look goes without it.</summary>
    private static readonly TimeSpan TitleWait = TimeSpan.FromSeconds(4);

    private Task<string>? _titleAsk;

    /// <summary>The bot's memory of places (made on first use).</summary>
    public ObserverMemory ObserverMemory => _observerMemory ??= new ObserverMemory();

    /// <summary>Whether the person wants the helper bot to watch and make remarks (Settings).</summary>
    public bool ObserverEnabled => _settings.HelperWatches;

    /// <summary>The open bot's name, for its remarks.</summary>
    public string ObserverName => BotName;

    /// <summary>
    /// Whether the bot may look now: the desktop is on show with a frame, the person has been using it lately, and
    /// the AI isn't working (or guiding), so the bot is the person's companion rather than busy.
    /// </summary>
    public bool ObserverCanLook => ObserverBlocked == null;

    /// <summary>Why the bot may not look now (for observer.log), or null when it may.</summary>
    public string? ObserverBlocked =>
        _preview ? "this is a preview (no AI)"
        : _closing || _booting ? "the machine is starting or closing"
        : _guiding ? "Guide Me is on"
        : _run != null ? "the AI is working on a task"
        : _botScreen != null ? "a bot's own screen is on show (its work, not the person's)"
        : PersonaBotView.LastAiActionAt != 0 && Environment.TickCount64 - PersonaBotView.LastAiActionAt < ObserverAfterBots.TotalMilliseconds
            ? $"a bot acted on screen {(Environment.TickCount64 - PersonaBotView.LastAiActionAt) / 1000}s ago (waits {ObserverAfterBots.TotalSeconds:0}s)"
        : !_screen.IsEffectivelyVisible ? "the desktop isn't on show"
        : _screen.PersonPointerMovedAt == 0 ? "the pointer hasn't been over the desktop yet"
        : Environment.TickCount64 - _screen.PersonPointerMovedAt >= ObserverPresence.TotalMilliseconds
            ? $"the pointer hasn't moved over the desktop for {(Environment.TickCount64 - _screen.PersonPointerMovedAt) / 60000} min"
        : string.IsNullOrWhiteSpace(_settings.Model) ? "no AI model is set up"
        : null;

    /// <summary>
    /// Reads the area around the person's pointer (and the window's top bar), with the exact title of the window
    /// it's over (asked of the computer, so a misread address can be checked); null when there's nothing to read.
    /// </summary>
    public async Task<ObserverLook?> LookAroundPointerAsync(CancellationToken token)
    {
        var png = _screen.FramePng();
        if (png == null) return null;
        var at = _screen.PersonPointer;
        var titleTask = WindowTitleAsync();
        var look = await Task.Run(() => ObserverEyes.Look(png, at.X, at.Y), token);
        if (look == null) return null;
        var title = await titleTask;
        var place = Observer.ResolvePlace(look.Place, title);
        if (place != look.Place) Trace.WriteLine($"PersonaBotView.LookAroundPointerAsync: the address read as \"{look.Place ?? "?"}\" isn't borne out by the title; the place is \"{place}\"");
        return look with { Title = title, Place = place };
    }

    /// <summary>Why the last look had no window title (for observer.log), or null when it had one.</summary>
    public string? ObserverTitleMissing { get; private set; }

    /// <summary>
    /// The title of the window under the person's pointer on the main display (else the active one), from xdotool in
    /// the guest; null when it can't be had in <see cref="TitleWait"/> (not a Linux desktop, the shell busy, no window).
    /// The command is never cancelled: cancelling the guest's shared shell would interrupt whatever else it's running.
    /// </summary>
    private async Task<string?> WindowTitleAsync()
    {
        if (_vm == null || CurrentProfile.AccountStyle is not (GuestAccountStyle.Debian or GuestAccountStyle.SharedRoot))
        {
            ObserverTitleMissing = _vm == null ? "no machine running" : $"not asked on a {CurrentProfile.AccountStyle} machine";
            return null;
        }
        // One at a time: a slow answer still on its way is waited for, not asked again over it.
        if (_titleAsk is { IsCompleted: false })
        {
            ObserverTitleMissing = "the last title asked for hasn't come back yet";
            return null;
        }
        const string script = "export DISPLAY=:0; w=$(xdotool getmouselocation --shell 2>/dev/null | sed -n 's/^WINDOW=//p'); " +
                              "n=$(xdotool getwindowname \"$w\" 2>/dev/null); [ -n \"$n\" ] || n=$(xdotool getactivewindow getwindowname 2>/dev/null); " +
                              "printf 'PB_TITLE:%s\\n' \"$n\"";
        var watch = Stopwatch.StartNew();
        _titleAsk = _vm.Shell.ExecuteAsync(script, CancellationToken.None);
        var finished = await Task.WhenAny(_titleAsk, Task.Delay(TitleWait));
        if (finished != _titleAsk)
        {
            ObserverTitleMissing = $"the computer didn't say within {TitleWait.TotalSeconds:0}s";
            Trace.WriteLine($"PersonaBotView.WindowTitleAsync: {ObserverTitleMissing}");
            return null;
        }
        try
        {
            var output = await _titleAsk;
            var line = output.Split('\n').Select(l => l.TrimEnd('\r')).FirstOrDefault(l => l.StartsWith("PB_TITLE:", StringComparison.Ordinal));
            var title = line?["PB_TITLE:".Length..].Trim();
            ObserverTitleMissing = string.IsNullOrEmpty(title) ? "no window title under the pointer" : null;
            Trace.WriteLine($"PersonaBotView.WindowTitleAsync: {(ObserverTitleMissing ?? $"{title!.Length}-char title")} in {watch.ElapsedMilliseconds} ms");
            return string.IsNullOrEmpty(title) ? null : title.Length > 200 ? title[..200] : title;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException or ArgumentException)
        {
            ObserverTitleMissing = $"asking failed: {ex.Message}";
            Trace.TraceWarning($"PersonaBotView.WindowTitleAsync: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Asks the AI for a remark on what the bot saw, with what it remembers of the place, its own recent remarks, and
    /// what the bots did lately.
    /// </summary>
    public Task<ObserverReply?> AskObserverAsync(ObserverLook look, IReadOnlyList<string> memories, IReadOnlyList<string> saidLately, IReadOnlyList<string> botsLately, CancellationToken token) =>
        Observer.AskAsync(_settings, BotName, look, memories, saidLately, botsLately, token);
}
