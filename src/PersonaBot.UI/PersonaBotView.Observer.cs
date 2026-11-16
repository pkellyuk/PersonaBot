namespace PersonaBot;

/// <summary>
/// Helpful mode's observer, the view's side: a look around the person's pointer on the desktop on show
/// (<see cref="ObserverEyes"/>), the bot's memory of places, and the one short model call for a remark
/// (Mascot/MascotObserver runs the timing and the bubble).
/// </summary>
public sealed partial class PersonaBotView
{
    private ObserverMemory? _observerMemory;

    /// <summary>How recently the person must have moved their pointer over the desktop for the bot to look.</summary>
    public static readonly TimeSpan ObserverPresence = TimeSpan.FromMinutes(3);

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
        : !_screen.IsEffectivelyVisible ? "the desktop isn't on show"
        : _screen.PersonPointerMovedAt == 0 ? "the pointer hasn't been over the desktop yet"
        : Environment.TickCount64 - _screen.PersonPointerMovedAt >= ObserverPresence.TotalMilliseconds
            ? $"the pointer hasn't moved over the desktop for {(Environment.TickCount64 - _screen.PersonPointerMovedAt) / 60000} min"
        : string.IsNullOrWhiteSpace(_settings.Model) ? "no AI model is set up"
        : null;

    /// <summary>Reads the area around the person's pointer (and the window's top bar); null when there's nothing to read.</summary>
    public async Task<ObserverLook?> LookAroundPointerAsync(CancellationToken token)
    {
        var png = _screen.FramePng();
        if (png == null) return null;
        var at = _screen.PersonPointer;
        return await Task.Run(() => ObserverEyes.Look(png, at.X, at.Y), token);
    }

    /// <summary>Asks the AI for a remark on what the bot saw, with what it remembers of the place.</summary>
    public Task<ObserverReply?> AskObserverAsync(ObserverLook look, IReadOnlyList<string> memories, CancellationToken token) =>
        Observer.AskAsync(_settings, BotName, look, memories, token);
}
