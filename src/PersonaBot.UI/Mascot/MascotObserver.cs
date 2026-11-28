using System.Diagnostics;
using System.Numerics;
using Avalonia.Threading;

namespace PersonaBot.Mascot;

/// <summary>
/// Helpful mode's observer. Every 5 to 30 seconds (at random) the helper bot glances around the person's pointer
/// (PersonaBotView.LookAroundPointerAsync). When the place or what's there has changed (Observer.WorthARemark), and it
/// hasn't spoken in the last minute, it thinks (hand to chin, "Hmm…") while it recalls the place (ObserverMemory) and
/// asks the AI for a remark; then it says it in a bubble beside it, with clickable replies. Picking one starts Guide Me
/// on it; "Not now" or ignoring it lets it go. What it learns about the place is remembered for next time.
/// </summary>
public sealed class MascotObserver : IDisposable
{
    /// <summary>How long an unanswered remark stays up.</summary>
    public static readonly TimeSpan RemarkShown = TimeSpan.FromSeconds(30);

    private readonly MascotCompanion _companion;
    private readonly GuideOverlay _overlay;
    private readonly MascotLayer _layer;
    private readonly Func<PersonaBotView?> _view;
    private readonly Func<string?> _blocked;
    private readonly Action<string> _guide;
    private readonly CancellationTokenSource _stop = new();
    private ObserverLook? _last;
    private readonly List<string> _saidLately = [];
    private DateTime _lastRemark = DateTime.MinValue;
    private bool _showing;
    private bool _requestedLook;

    public async Task RequestLookAsync(PersonaBotView view, Automaton.Core.Services.ComputerUse.ScreenPoint point)
    {
        if (_requestedLook || HelperBotMode.Current != HelperBotMode.Helpful) return;
        _requestedLook = true;
        Dismiss(); _companion.Thinking = true;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            var reply = await view.CommentOnAreaAsync(point, timeout.Token);
            if (ReferenceEquals(_view(), view) && HelperBotMode.Current == HelperBotMode.Helpful)
                Show(view, reply?.Say != null ? reply : new ObserverReply(Loc.Text("I couldn't get a useful answer for that area. Check that your selected model supports images, then try again."), null, [], null));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Trace.TraceWarning("Requested helper look failed: " + ex.GetType().Name);
            if (ReferenceEquals(_view(), view) && HelperBotMode.Current == HelperBotMode.Helpful)
                Show(view, new ObserverReply(Loc.Text("I couldn't inspect that area just now. Please try again."), null, [], null));
        }
        finally { _companion.Thinking = false; _requestedLook = false; }
    }
    private long _shownAt;

    /// <param name="blocked">Why the observer may not look now (not Helpful mode, its setting off, a guide or tour, the window behind), or null when it may.</param>
    /// <param name="guide">Starts Guide Me on what the person picked.</param>
    public MascotObserver(MascotCompanion companion, GuideOverlay overlay, MascotLayer layer, Func<PersonaBotView?> view, Func<string?> blocked, Action<string> guide)
    {
        ArgumentNullException.ThrowIfNull(companion);
        ArgumentNullException.ThrowIfNull(overlay);
        ArgumentNullException.ThrowIfNull(layer);
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(blocked);
        ArgumentNullException.ThrowIfNull(guide);
        _companion = companion;
        _overlay = overlay;
        _layer = layer;
        _view = view;
        _blocked = blocked;
        _guide = guide;
        _layer.Frame += OnFrame;
        _ = RunAsync();
        Note("started");
    }

    /// <summary>The observer's own log, observer.log in PersonaBot's data folder (as voice.log), kept under 1 MB.</summary>
    public static string LogFile => Path.Combine(Settings.Root, "observer.log");

    private static readonly object LogGate = new();

    /// <summary>Writes a line to observer.log (and the trace): what it saw, and why it did or didn't speak.</summary>
    private static void Note(string line)
    {
        Trace.WriteLine("MascotObserver: " + line);
        try
        {
            lock (LogGate)
            {
                var file = LogFile;
                if (File.Exists(file) && new FileInfo(file).Length > 1_000_000) File.Move(file, file + ".old", overwrite: true);
                File.AppendAllText(file, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ", System.Globalization.CultureInfo.InvariantCulture) + line + Environment.NewLine);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning($"MascotObserver.Note: couldn't write observer.log: {ex.Message}");
        }
    }

    /// <summary>The allowed check as a bool (for the frame loop).</summary>
    private bool Allowed => _blocked() == null;

    /// <summary>Whether a remark is up in the bubble.</summary>
    public bool Showing => _showing;

    private async Task RunAsync()
    {
        var random = new Random();
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                var wait = Observer.NextWait(random);
                await Task.Delay(wait, _stop.Token);
                await Dispatcher.UIThread.InvokeAsync(() => LookAsync(wait));
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                // One bad look (OCR, the provider) never stops the observer.
                Note($"failed: {ex.GetType().Name}: {ex.Message}");
                _companion.Thinking = false;
            }
        }
        Note("stopped");
    }

    private async Task LookAsync(TimeSpan waited)
    {
        if (_requestedLook) return;
        // Each look says in observer.log what happened, and why it stayed quiet if it did.
        var tick = $"after {waited.TotalSeconds:0}s:";
        if (_showing)
        {
            Note($"{tick} skipped: a remark is still up");
            return;
        }
        if (_blocked() is { } blocked)
        {
            Note($"{tick} skipped: {blocked}");
            return;
        }
        if (_companion.Bot == null)
        {
            Note($"{tick} skipped: the helper bot isn't out");
            return;
        }
        if (_view() is not { } view)
        {
            Note($"{tick} skipped: no machine tab is open");
            return;
        }
        if (view.ObserverBlocked is { } cannot)
        {
            Note($"{tick} skipped: {cannot}");
            return;
        }
        var watch = Stopwatch.StartNew();
        var look = await view.LookAroundPointerAsync(_stop.Token);
        if (look == null)
        {
            Note($"{tick} looked, but there was no frame to read");
            return;
        }
        var worth = Observer.WorthARemark(_last, look);
        var difference = Observer.Difference(_last?.Thumbnail, look.Thumbnail);
        var newWords = Observer.NewWords(_last?.Text, look.Text);
        var since = DateTime.Now - _lastRemark;
        var waitedEnough = since >= Observer.RemarkGap;
        Note($"{tick} looked in {watch.ElapsedMilliseconds} ms at {look.Place ?? "an unknown place"} " +
             $"(window title {(look.Title == null ? $"unknown: {view.ObserverTitleMissing ?? "?"}" : $"\"{look.Title}\"")}): {look.Text.Length} chars read, picture changed {difference:P0}, " +
             $"{newWords:P0} new words, worth a remark={worth}, last remark {(since.TotalDays > 1 ? "never" : $"{since.TotalSeconds:0}s ago")}");
        // A remark is only for something new; the comparison carries on from what was seen, remarked on or not.
        if (worth) _last = look;
        if (!worth)
        {
            Note($"{tick} quiet: nothing new enough{(look.Text.Length < 20 ? " (too little text to go on)" : "")}");
            return;
        }
        if (!waitedEnough)
        {
            Note($"{tick} quiet: spoke {since.TotalSeconds:0}s ago (waits {Observer.RemarkGap.TotalSeconds:0}s between remarks)");
            return;
        }
        if (_blocked() != null || _showing)
        {
            Note($"{tick} quiet: {_blocked() ?? "a remark came up meanwhile"}");
            return;
        }
        _lastRemark = DateTime.Now;
        var memories = look.Place == null ? [] : view.ObserverMemory.Recall(look.Place, DateTime.Now);
        var botsLately = view.ObserverMemory.BotsLately(DateTime.Now);
        Note($"{tick} thinking: {memories.Count} memories of {look.Place ?? "this place"}, {botsLately.Count} lines of what the bots did lately, " +
             $"{_saidLately.Count} recent remarks; asking the AI");
        _companion.Thinking = true;
        ObserverReply? reply;
        watch.Restart();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(40));
            reply = await view.AskObserverAsync(look, memories, [.. _saidLately], botsLately, timeout.Token);
        }
        catch (OperationCanceledException) when (!_stop.IsCancellationRequested)
        {
            Note($"{tick} quiet: the AI didn't answer within 40s");
            return;
        }
        finally
        {
            _companion.Thinking = false;
        }
        if (reply == null)
        {
            Note($"{tick} quiet: the AI's answer after {watch.ElapsedMilliseconds} ms wasn't the JSON asked for (see the trace)");
            return;
        }
        if (look.Place != null && reply.Remember != null)
        {
            view.ObserverMemory.Remember(look.Place, reply.Remember, DateTime.Now);
            Note($"{tick} remembered about {look.Place}: {reply.Remember}");
        }
        if (reply.Say == null)
        {
            Note($"{tick} quiet: the AI had nothing worth saying ({watch.ElapsedMilliseconds} ms)");
            return;
        }
        var late = _blocked() ?? (_companion.Bot == null ? "the helper bot had gone" : _requestedLook || _showing ? "a requested look or another remark took priority" : null);
        if (late != null)
        {
            Note($"{tick} quiet: by the time the AI answered, {late}");
            return;
        }
        Note($"{tick} remark after {watch.ElapsedMilliseconds} ms: \"{reply.Say}\" {(reply.Question == null ? "" : $"\"{reply.Question}\" ")}[{string.Join(" | ", reply.Options)}]");
        // What it said, so the next remark doesn't open the same way ("Late one…" four times in an evening).
        _saidLately.Add(reply.Say);
        if (_saidLately.Count > 5) _saidLately.RemoveAt(0);
        Show(view, reply);
    }

    private void Show(PersonaBotView view, ObserverReply reply)
    {
        Trace.WriteLine($"MascotObserver.Show: {reply.Say!.Length}-char remark, {reply.Options.Count} option(s)");
        var words = reply.Question == null ? reply.Say : reply.Say + "\n" + reply.Question;
        var options = reply.Options.Select(option => new GuideOverlay.Choice(option, () =>
        {
            // "No thanks" and the like only say no: the remark goes, and nothing starts.
            if (Observer.IsDismissive(option))
            {
                Note($"the person picked \"{option}\"; that's a no, so the remark just goes");
                Dismiss();
                return;
            }
            Note($"the person picked \"{option}\"; starting Guide Me on it");
            Dismiss();
            // Guide Me picks it up, knowing what the bot had said.
            _guide($"{option}\n\n(You had just said to me: \"{reply.Say}{(reply.Question == null ? "" : " " + reply.Question)}\")");
        })).ToList();
        _overlay.ShowBubble(words, options, actions: [new GuideOverlay.Choice(Loc.Text("Not now"), Dismiss, ButtonKind.Quiet)]);
        _showing = true;
        _placed = false;
        _shownAt = Environment.TickCount64;
        _companion.Remarking = true;
        if (view.VoicePreferences.SpeakGuide) view.Say(reply.Question == null ? reply.Say : reply.Say + " " + reply.Question, interrupt: true, "the helper's remark", words => OnTalkedOver(reply, words));
    }

    /// <summary>
    /// The person talked over the remark: a "no" takes it down; anything else starts Guide Me on what they said, as
    /// picking a reply does.
    /// </summary>
    private void OnTalkedOver(ObserverReply reply, string words)
    {
        if (!_showing) return;
        if (Observer.IsDismissive(words))
        {
            Note($"the person talked over the remark with a no (\"{words}\"); it goes");
            Dismiss();
            return;
        }
        Note($"the person talked over the remark ({words.Length} chars); starting Guide Me on it");
        Dismiss();
        _guide($"{words}\n\n(You had just said to me: \"{reply.Say}{(reply.Question == null ? "" : " " + reply.Question)}\")");
    }

    /// <summary>Takes the remark down (Not now, it timed out, or something else needs the bubble).</summary>
    public void Dismiss()
    {
        if (!_showing) return;
        Note(Environment.TickCount64 - _shownAt > RemarkShown.TotalMilliseconds ? "remark timed out unanswered" : "remark taken down");
        _showing = false;
        _companion.Remarking = false;
        _overlay.HideBubble();
        _view()?.StopSaying();
    }

    private void OnFrame(float dt)
    {
        if (!_showing) return;
        if (!Allowed || _companion.Bot is not { } bot || Environment.TickCount64 - _shownAt > RemarkShown.TotalMilliseconds)
        {
            Dismiss();
            return;
        }
        // Placed once, beside the bot (which holds still while it's up): the buttons mustn't move under the pointer.
        if (_placed) return;
        _overlay.PlaceBubble(bot.Position, bot.Height);
        _placed = true;
    }

    private bool _placed;

    public void Dispose()
    {
        if (_stop.IsCancellationRequested) return;
        _stop.Cancel();
        _layer.Frame -= OnFrame;
        Dismiss();
        _stop.Dispose();
    }
}
