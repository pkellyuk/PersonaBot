using Automaton.Core.Services;

namespace Automaton.Core.Director;

/// <summary>Why the auto-send is, or is not, counting down.</summary>
public enum DirectorAutoSendStatus
{
    /// <summary>Turned off. Nothing sends by itself.</summary>
    Off,

    /// <summary>A recording is in progress; the human is plainly not finished.</summary>
    Listening,

    /// <summary>
    /// Words are still on their way back. Sending now would put the tail of this
    /// message at the head of the next one.
    /// </summary>
    WaitingForTranscript,

    /// <summary>On, but there is nothing composed to send.</summary>
    Armed,

    /// <summary>On, with text, but no host has accepted us - so there is nobody to send to.</summary>
    NotAttached,

    /// <summary>Counting down. <see cref="DirectorAutoSendState.RemainingMs"/> says how much is left.</summary>
    CountingDown,

    /// <summary>The pause elapsed. The caller should send now.</summary>
    Fired
}

/// <summary>What the auto-send is doing, and the line a client can put on screen for it.</summary>
public sealed record DirectorAutoSendState(DirectorAutoSendStatus Status, string Text, int RemainingMs)
{
    /// <summary>True only on the tick that the pause elapsed.</summary>
    public bool ShouldSend => Status == DirectorAutoSendStatus.Fired;
}

/// <summary>
/// "A long enough silence sends the message", as a decision rather than a timer.
///
/// Deliberately owns no clock and no callback. Android drives it from a
/// <c>Handler</c> and MonoGame from the game loop, and neither of those belongs in
/// shared code - but the rules about *when* a message is allowed to send itself are the
/// same on both, and having two copies of those rules is how the two clients would come
/// to disagree about it.
///
/// The caller passes a monotonic millisecond reading. Wall-clock time must not be used:
/// a clock correction mid-countdown would either send instantly or never.
/// </summary>
public sealed class DirectorAutoSend
{
    /// <summary>How long a silence has to last before the composed message goes by itself.</summary>
    public const int PauseDefaultMs = 2500;

    /// <summary>
    /// Below this the timer fires between two dictated phrases and sends half a sentence;
    /// there is no useful value under a second.
    /// </summary>
    public const int PauseMinimumMs = 1000;

    /// <summary>Above this it is not an auto-send, it is a forgotten message.</summary>
    public const int PauseMaximumMs = 60000;

    /// <summary>How often a host should call <see cref="Tick"/> while counting down.</summary>
    public const int TickIntervalMs = 250;

    private readonly object _stateLock = new();

    /// <summary>Zero means "not counting down". Monotonic milliseconds, as supplied by the caller.</summary>
    private long _deadlineMs;

    /// <summary>True while a countdown is running.</summary>
    public bool IsCountingDown
    {
        get
        {
            lock (_stateLock)
            {
                return _deadlineMs != 0;
            }
        }
    }

    /// <summary>
    /// Returns the pause the countdown will actually use, so a value written by an older
    /// build - or by hand - cannot produce a timer that fires instantly or never.
    /// </summary>
    public static int ClampPauseMs(int pauseMs) => Math.Clamp(pauseMs, PauseMinimumMs, PauseMaximumMs);

    /// <summary>The one spelling of a duration these clients show. "2.5s".</summary>
    public static string FormatSeconds(int milliseconds) => $"{milliseconds / 1000.0:0.0}s";

    /// <summary>
    /// Restarts the silence the auto-send is waiting for.
    ///
    /// Called from everything that means "the user is not finished": a keystroke, a
    /// dictated phrase landing, a recording starting. Every reason not to arm the timer
    /// is decided here rather than at the call sites, so there is one description of
    /// when a message is allowed to send itself.
    /// </summary>
    public DirectorAutoSendState Touch(DirectorAutoSendConditions conditions, long nowMs)
    {
        AutomatonDebug.Log(
            $"DirectorAutoSend.Touch: Entry - enabled={conditions.Enabled}, recording={conditions.IsRecording}, " +
            $"pending={conditions.PendingDictationCount}, hasText={conditions.HasComposedText}, attached={conditions.IsAttached}");

        Cancel();

        var pauseMs = ClampPauseMs(conditions.PauseMs);

        if (!conditions.Enabled)
        {
            return Exit(new DirectorAutoSendState(
                DirectorAutoSendStatus.Off,
                "Hold to talk, then press Send.",
                0));
        }

        if (conditions.IsRecording)
        {
            return Exit(new DirectorAutoSendState(DirectorAutoSendStatus.Listening, "Listening…", 0));
        }

        // Words still on their way back would land in the box after it had been sent, so
        // the next message would open with the tail of this one.
        if (conditions.PendingDictationCount > 0)
        {
            return Exit(new DirectorAutoSendState(
                DirectorAutoSendStatus.WaitingForTranscript,
                "Waiting for the transcript…",
                0));
        }

        if (!conditions.HasComposedText)
        {
            return Exit(new DirectorAutoSendState(
                DirectorAutoSendStatus.Armed,
                $"Armed · pause {FormatSeconds(pauseMs)}",
                0));
        }

        if (!conditions.IsAttached)
        {
            return Exit(new DirectorAutoSendState(
                DirectorAutoSendStatus.NotAttached,
                "Not attached — will not send.",
                0));
        }

        lock (_stateLock)
        {
            // A deadline of exactly zero would read as "not counting down". One
            // millisecond later is indistinguishable to a human and unambiguous here.
            var deadlineMs = nowMs + pauseMs;
            _deadlineMs = deadlineMs == 0 ? 1 : deadlineMs;
        }

        AutomatonDebug.Log($"DirectorAutoSend.Touch: armed for {pauseMs}ms");
        return Exit(new DirectorAutoSendState(
            DirectorAutoSendStatus.CountingDown,
            $"Sending in {FormatSeconds(pauseMs)}…",
            pauseMs));

        static DirectorAutoSendState Exit(DirectorAutoSendState state)
        {
            AutomatonDebug.Log($"DirectorAutoSend.Touch: Exit - {state.Status}");
            return state;
        }
    }

    /// <summary>
    /// Advances the countdown. Returns a state whose <see cref="DirectorAutoSendState.ShouldSend"/>
    /// is true exactly once per countdown, on the tick the pause elapsed.
    ///
    /// Not logged per tick: at <see cref="TickIntervalMs"/> that is four lines a second
    /// of a countdown that is already visible on screen.
    /// </summary>
    public DirectorAutoSendState Tick(long nowMs)
    {
        long deadlineMs;
        lock (_stateLock)
        {
            deadlineMs = _deadlineMs;
        }

        if (deadlineMs == 0)
        {
            return new DirectorAutoSendState(DirectorAutoSendStatus.Off, string.Empty, 0);
        }

        var remainingMs = deadlineMs - nowMs;
        if (remainingMs > 0)
        {
            return new DirectorAutoSendState(
                DirectorAutoSendStatus.CountingDown,
                $"Sending in {FormatSeconds((int)remainingMs)}…",
                (int)remainingMs);
        }

        // Cleared before the caller is told to send, so a re-entrant Touch from inside
        // the send cannot see a countdown that has already fired.
        lock (_stateLock)
        {
            _deadlineMs = 0;
        }

        AutomatonDebug.LogInfo("DirectorAutoSend.Tick: the pause elapsed, sending");
        return new DirectorAutoSendState(DirectorAutoSendStatus.Fired, "Sending…", 0);
    }

    /// <summary>Stops any countdown. Idempotent.</summary>
    public void Cancel()
    {
        lock (_stateLock)
        {
            if (_deadlineMs == 0)
            {
                return;
            }

            _deadlineMs = 0;
        }

        AutomatonDebug.Log("DirectorAutoSend.Cancel: countdown cleared");
    }
}

/// <summary>
/// Everything <see cref="DirectorAutoSend.Touch"/> needs to decide whether a countdown
/// is allowed to run. Gathered by the client from its own widgets and session.
/// </summary>
public readonly record struct DirectorAutoSendConditions
{
    /// <summary>Whether the user has turned auto-send on at all.</summary>
    public bool Enabled { get; init; }

    /// <summary>The configured pause. Clamped before use.</summary>
    public int PauseMs { get; init; }

    /// <summary>True while a recording is in progress.</summary>
    public bool IsRecording { get; init; }

    /// <summary>How many presses are still waiting on a transcript.</summary>
    public int PendingDictationCount { get; init; }

    /// <summary>True when the composed message has something in it.</summary>
    public bool HasComposedText { get; init; }

    /// <summary>True when a host has accepted this client.</summary>
    public bool IsAttached { get; init; }
}
