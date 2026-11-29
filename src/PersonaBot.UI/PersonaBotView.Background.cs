using System.Diagnostics;
using Avalonia.Threading;

namespace PersonaBot;

/// <summary>
/// Bots at work in the background. A bot's task (a run) carries on when the person switches to another bot or chat:
/// its replies, tool calls and status line go into its own record instead of the chat on screen, and when it finishes
/// its chat is saved as usual. The bot timeline (PersonaBotView.BotTimeline.cs) shows each one with a one-line
/// status; finishing, needing the person, or getting stuck is news (<see cref="BackgroundNews"/>), and the bot flies
/// in to say so. Opening its chat again picks the live run back up, still working. A Guide Me run carries on too (the
/// session ends, the task doesn't). A paused goal stays suspended when switching chats.
/// </summary>
public sealed partial class PersonaBotView
{
    /// <summary>One task a bot is running: in the chat on screen, or carried on in the background.</summary>
    private sealed class ChatRun
    {
        public ChatRun(Persona persona, ChatStore store, string chatId, string title, TestingChat chat, CancellationTokenSource cancel)
        {
            Persona = persona;
            Store = store;
            ChatId = chatId;
            Title = title;
            Chat = chat;
            Cancel = cancel;
        }

        public Persona Persona { get; }
        public ChatStore Store { get; }
        public string ChatId { get; }
        public string Title { get; }
        public TestingChat Chat { get; }
        public CancellationTokenSource Cancel { get; }
        public string? GoalId { get; init; }
        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public DateTime Started { get; } = DateTime.Now;

        private long _streamRepliesUntil;
        public bool ShouldStreamReplies() => Environment.TickCount64 < Volatile.Read(ref _streamRepliesUntil);
        public void StreamRepliesUntil(long expires) => Volatile.Write(ref _streamRepliesUntil, expires);

        /// <summary>Which opening of the chat on screen it belongs to (PersonaBotView's chat generation).</summary>
        public int Generation { get; set; }

        /// <summary>Carried on after the person switched away: what it says goes to <see cref="Entries"/>.</summary>
        public bool InBackground { get; set; }

        /// <summary>The chat's transcript while in the background (it was on screen until then).</summary>
        public List<TranscriptEntry> Entries { get; set; } = [];

        /// <summary>The chat's draft and queued messages when the person switched away, saved with it at the end.</summary>
        public string? Draft { get; set; }
        public List<QueuedMessage>? Queue { get; set; }

        /// <summary>Its latest status line ("I'm checking the checkout total."), for the timeline.</summary>
        public string Activity { get; set; } = Loc.Text("Working…");

        /// <summary>Its last reply, for the news when it finishes.</summary>
        public string? LastReply { get; set; }
    }

    /// <summary>What a background bot's news is about.</summary>
    public enum BotNewsKind
    {
        NeedsYou,
        Done,
        Stuck
    }

    /// <summary>A background bot's news: who, what about, a line to say, and how to open its chat.</summary>
    public sealed record BotNews(Persona Persona, BotNewsKind Kind, string Line, Action Open, Action Dismiss, string? Reply = null);

    /// <summary>A background bot finished, needs the person, or is stuck (raised on the UI thread): it flies in to say so.</summary>
    public static event Action<PersonaBotView, BotNews>? BackgroundNews;

    private ChatRun? _current;
    private readonly List<ChatRun> _background = [];

    private IEnumerable<ChatRun> LiveChatRuns()
    {
        if (_current is { } current && !current.Finished.Task.IsCompleted) yield return current;
        foreach (var run in _background)
            if (!run.Finished.Task.IsCompleted) yield return run;
    }

    /// <summary>
    /// A run's state. The label stays English: code compares it and the Android companion receives it. Show it with
    /// Loc.Text(label).
    /// </summary>
    private (string Label, string Colour) RunStatus(ChatRun run)
    {
        if (run.Cancel.IsCancellationRequested) return (Loc.Mark("Stopping"), "#FBBF24");
        if (ReferenceEquals(run, _current) && _pausePending) return (Loc.Mark("Pausing"), "#FBBF24");
        if (run.Chat.Control.IsPaused) return (Loc.Mark("Paused"), "#FBBF24");
        return (Loc.Mark("Working"), "#34D399");
    }

    private void NotifyRunChanged(ChatRun? run)
    {
        if (run == null) return;
        UpdateChatRunIndicators();
        PublishBotActivity();
        if (run.GoalId is { } id) GoalRunChanged?.Invoke(id);
    }

    /// <summary>
    /// Where a run's messages go: the chat on screen while it's the one open, else the run's own record (background).
    /// Called from the AI's thread; everything happens on the UI thread, so switching can't lose a message. "On screen"
    /// is the chat that was open when the run started (its generation), not whether the run is still current: the
    /// final reply is posted just as the run finishes, and the finish can land first; judged by "current", that reply
    /// (the bot's answer) was dropped, so Guide Me and Live voice waited for an answer that never showed.
    /// </summary>
    private Action<string, string> RunEmitter(ChatRun run)
    {
        run.Generation = _chatGeneration;
        return (role, text) => Dispatcher.UIThread.Post(() =>
        {
            if (role == "PersonaBot") run.LastReply = text;
            if (run.InBackground)
            {
                run.Entries.Add(new TranscriptEntry(role, text, null, DateTimeOffset.Now));
                return;
            }
            if (run.Generation == _chatGeneration) AppendMessage(role, text, fromRun: true);
            else Trace.WriteLine($"PersonaBotView.RunEmitter: a {role} message for a chat no longer open was dropped");
        });
    }

    /// <summary>Follows a run's status line, for the timeline while it's in the background.</summary>
    private void FollowActivity(ChatRun run)
    {
        run.Chat.ActivityChanged += text => Dispatcher.UIThread.Post(() =>
        {
            if (run.Finished.Task.IsCompleted || run.Activity == text) return;
            run.Activity = text;
            PublishBotActivity();
        });
    }

    /// <summary>
    /// Whether the run on screen may carry on in the background when the person switches: not one already stopping,
    /// not an ordinary paused instruction, and not the chat being cleared or deleted. A Guide Me run may: the
    /// session ends (EndGuide with keepWorking) and the task carries on without the bubble. A paused goal
    /// stays suspended until its chat is opened and the operator resumes it.
    /// </summary>
    private bool CanRunInBackground(ChatRun run, string? deleting, bool clear) =>
        !run.Cancel.IsCancellationRequested && (!_pauseReady || run.GoalId != null) && !_pausePending &&
        !clear && deleting != run.ChatId && !_closing;

    /// <summary>The run on screen carries on in the background: the view lets go of it (and doesn't stop it).</summary>
    private void DetachRun(ChatRun run)
    {
        Trace.WriteLine($"PersonaBotView.DetachRun: {run.Persona.Id}'s chat {run.ChatId} carries on in the background ({_entries.Count} entries so far)");
        run.Entries = _entries.ToList();
        run.Draft = _prompt.Text;
        var queued = new SessionState();
        CaptureQueue(queued);
        run.Queue = queued.Queue;
        run.InBackground = true;
        _background.Add(run);
        _current = null;
        _run = null;
        _runFinished = null;
        // Not disposed: it's still working.
        _chat = null;
        _stop.IsEnabled = false;
        UpdateBusyIndicator();
        UpdateChatRunIndicators();
        PublishBotActivity();
    }

    /// <summary>The background run for chat <paramref name="chatId"/> in <paramref name="store"/>'s project, if one is still working.</summary>
    private ChatRun? BackgroundRunFor(ChatStore store, string chatId) =>
        _background.FirstOrDefault(r => r.ChatId == chatId && r.Store.ProjectId == store.ProjectId && !r.Finished.Task.IsCompleted);

    /// <summary>
    /// The person opened a chat whose bot is still working in the background: the live run comes back on screen, with
    /// everything it said meanwhile, its draft and queue.
    /// </summary>
    private void AttachRun(ChatRun run)
    {
        Trace.WriteLine($"PersonaBotView.AttachRun: {run.Persona.Id}'s chat {run.ChatId} back on screen, {run.Entries.Count} entries, still working");
        _background.Remove(run);
        run.InBackground = false;
        // On screen again, in this opening of the chat.
        run.Generation = _chatGeneration;
        _current = run;
        _chat = run.Chat;
        _run = run.Cancel;
        _runFinished = run.Finished;
        if (run.GoalId != null && run.Chat.Control.IsPaused)
        {
            _pauseReady = true;
            _desktopState.Text = Loc.Text("AI PAUSED · LIVE");
            _desktopState.Foreground = Brush("#FBBF24");
            UpdateToolbarLooks();
            UpdateDesktopHint();
        }
        foreach (var entry in run.Entries) AppendMessage(entry.Role, entry.Text, entry.Image, entry.Time);
        _prompt.Text = run.Draft;
        RestoreQueue(new SessionState { Queue = run.Queue ?? [] });
        _stop.IsEnabled = true;
        UpdateBusyIndicator();
        ShowActivity(run.Activity);
        UpdateChatRunIndicators();
        PublishBotActivity();
    }

    /// <summary>
    /// A background run ended: its chat is saved (transcript, conversation, draft, queue), and what happened is news:
    /// it finished, it needs the person (its last reply asks something), or it got stuck.
    /// </summary>
    private void FinishBackground(ChatRun run, bool replied, bool cancelled, string? failure)
    {
        Trace.WriteLine($"PersonaBotView.FinishBackground enter: {run.Persona.Id}'s chat {run.ChatId}, replied={replied}, cancelled={cancelled}, failure={failure ?? "none"}");
        _background.Remove(run);
        try
        {
            var state = run.Store.Load(run.ChatId);
            state.Transcript = run.Entries;
            run.Chat.Capture(state);
            state.Interrupted = false;
            state.AiPaused = false;
            if (run.Draft != null) state.Draft = run.Draft;
            if (run.Queue != null) state.Queue = run.Queue;
            run.Store.Save(run.ChatId, state);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Trace.TraceWarning($"PersonaBotView.FinishBackground: {run.Persona.Id}'s chat couldn't be saved: {ex.Message}");
        }
        run.Chat.Dispose();
        run.Cancel.Dispose();
        if (_closing)
        {
            Trace.WriteLine("PersonaBotView.FinishBackground exit: closing, no news");
            return;
        }
        var (kind, line) = failure != null ? (BotNewsKind.Stuck, Loc.Format("I got stuck: {0}", ActivityText.Cap(failure)))
            : cancelled ? ((BotNewsKind?)null, Loc.Text("Stopped."))
            : BotNewsFor(run.LastReply);
        AddTimelineResult(run, kind, line);
        if (kind is { } news)
        {
            Trace.WriteLine($"PersonaBotView.FinishBackground: news from {run.Persona.Id}: {news}");
            var persona = run.Persona;
            var chatId = run.ChatId;
            BackgroundNews?.Invoke(this, new BotNews(persona, news, line, () => _ = OpenBotChatAsync(persona, chatId),
                () => DismissTimelineResult(persona.Id, chatId), failure == null ? run.LastReply : null));
        }
        Trace.WriteLine($"PersonaBotView.FinishBackground exit: {kind?.ToString() ?? "stopped"}: {line}");
    }

    /// <summary>
    /// What a finished bot's last reply means: it needs the person when it asks something (a question near its end),
    /// else it's done; with the reply's first sentence as the line to say.
    /// </summary>
    internal static (BotNewsKind? Kind, string Line) BotNewsFor(string? reply)
    {
        if (string.IsNullOrWhiteSpace(reply)) return (BotNewsKind.Done, Loc.Text("I've finished."));
        var flat = string.Join(' ', reply.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Replace("**", "", StringComparison.Ordinal);
        var tail = flat.Length > 240 ? flat[^240..] : flat;
        var asks = tail.Contains('?', StringComparison.Ordinal);
        // The question itself is the line when it asks; otherwise the opening sentence says what it did.
        var line = asks ? LastQuestion(flat) : FirstSentence(flat);
        return (asks ? BotNewsKind.NeedsYou : BotNewsKind.Done, line.Length > 140 ? line[..137] + "…" : line);
    }

    private static string FirstSentence(string text)
    {
        var end = text.IndexOfAny(['.', '!', '?']);
        return end > 10 ? text[..(end + 1)] : text;
    }

    private static string LastQuestion(string text)
    {
        var end = text.LastIndexOf('?');
        if (end < 0) return FirstSentence(text);
        var start = text.LastIndexOfAny(['.', '!', '?', '\n'], Math.Max(0, end - 1));
        return text[(start + 1)..(end + 1)].Trim();
    }

    /// <summary>Opens a bot's chat (switching bot if need be), from the timeline or its news.</summary>
    private async Task OpenBotChatAsync(Persona persona, string chatId)
    {
        ArgumentNullException.ThrowIfNull(persona);
        Trace.WriteLine($"PersonaBotView.OpenBotChatAsync enter: {persona.Id}'s chat {chatId} (open now: {_persona.Id})");
        DismissTimelineResult(persona.Id, chatId);
        if (persona.Id != _persona.Id && _personas != null) await SwitchChatAsync(chatId, persona: persona);
        else if (_chatStore != null && _chatStore.ActiveId != chatId && _chatStore.Chats.Any(c => c.Id == chatId)) await SwitchChatAsync(chatId);
        Trace.WriteLine($"PersonaBotView.OpenBotChatAsync exit: now {_persona.Id}'s chat {_chatStore?.ActiveId}");
    }

    /// <summary>Tells every bot working in the background something it must know at its next step (Control changed).</summary>
    private void TellBackground(string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        foreach (var run in _background)
        {
            Trace.WriteLine($"PersonaBotView.TellBackground: {run.Persona.Id}: {text.Length} chars");
            run.Chat.QueueInstruction(text);
        }
    }

    /// <summary>Stops a background run (from the timeline).</summary>
    private void StopBackground(ChatRun run)
    {
        Trace.WriteLine($"PersonaBotView.StopBackground: {run.Persona.Id}'s chat {run.ChatId}");
        run.Cancel.Cancel();
        NotifyRunChanged(run);
    }

    /// <summary>
    /// Says a background bot's news aloud in its own voice, only when nothing else is being said (so it never talks
    /// over the bot on screen): it waits a little for quiet, else stays silent (the bubble still shows it).
    /// </summary>
    public async Task SayNewsAsync(BotNews news, string announcement, Mascot.MascotActor? speaker)
    {
        if (Voice is not { CanSpeak: true } || !(VoicePreferences.SpeakGuide || _live != null))
        {
            Trace.WriteLine("PersonaBotView.SayNewsAsync: not spoken (no voice, or the bots don't speak)");
            return;
        }
        for (var waited = 0; (_saying || _talkingOver || _micButtonsListening > 0) && waited < 40; waited++) await Task.Delay(250);
        if (_saying || _talkingOver || _micButtonsListening > 0)
        {
            Trace.WriteLine("PersonaBotView.SayNewsAsync: still busy after 10s; not spoken, so as not to talk over it");
            return;
        }
        var why = $"{news.Persona.Name}'s news";
        var voice = VoiceFor(news.Persona);
        NewsBot = speaker;
        if (!UsesHumanSpeech)
            Say($"{announcement} {news.Line}", interrupt: false, why, voice: voice);
        else if (!string.IsNullOrWhiteSpace(news.Reply))
            SayReply(news.Reply, interrupt: false, why, voice: voice,
                pendingStop: VoicePreferences.SpeakGuide ? default : LiveSpeechCancellation);
        else
            Say(announcement, interrupt: false, why, voice: voice);
    }

    /// <summary>A background bot flying in with news: its mouth moves while its news is spoken.</summary>
    public Mascot.MascotActor? NewsBot { get; set; }
}
