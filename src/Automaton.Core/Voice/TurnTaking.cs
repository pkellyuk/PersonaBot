using Automaton.Core.Services;

namespace Automaton.Core.Voice;

public sealed class SpeechDetectorOptions
{
    /// <summary>Probability at or above which a chunk counts as speech.</summary>
    public float StartThreshold { get; init; } = 0.5f;

    /// <summary>Probability below which a chunk counts as silence (hysteresis under the start).</summary>
    public float EndThreshold { get; init; } = 0.35f;

    /// <summary>Speech must last this long before it counts (filters clicks and coughs).</summary>
    public int MinSpeechMs { get; init; } = 96;

    /// <summary>Silence this long ends a stretch of speech (LIVEVOICE.md §3: ~200 ms hangover).</summary>
    public int HangoverMs { get; init; } = 200;
}

public enum SpeechEvent
{
    None,
    Started,
    Ended
}

/// <summary>
/// Turns per-chunk speech probabilities into "speech started" / "speech ended" (LIVEVOICE.md §2.2).
/// Pure logic, fed a probability per chunk and the chunk's length, so it is tested without audio.
/// </summary>
public sealed class SpeechDetector
{
    private readonly SpeechDetectorOptions _options;
    private int _voicedMs;
    private int _silentMs;

    public SpeechDetector(SpeechDetectorOptions? options = null)
    {
        _options = options ?? new SpeechDetectorOptions();
    }

    public bool InSpeech { get; private set; }

    public SpeechEvent Push(float probability, int chunkMs)
    {
        if (!InSpeech)
        {
            _voicedMs = probability >= _options.StartThreshold ? _voicedMs + chunkMs : 0;
            if (_voicedMs >= _options.MinSpeechMs)
            {
                InSpeech = true;
                _silentMs = 0;
                return SpeechEvent.Started;
            }

            return SpeechEvent.None;
        }

        _silentMs = probability < _options.EndThreshold ? _silentMs + chunkMs : 0;
        if (_silentMs >= _options.HangoverMs)
        {
            InSpeech = false;
            _voicedMs = 0;
            return SpeechEvent.Ended;
        }

        return SpeechEvent.None;
    }

    public void Reset()
    {
        InSpeech = false;
        _voicedMs = 0;
        _silentMs = 0;
    }
}

public enum TurnEndReason
{
    /// <summary>Smart Turn heard a finished turn at a pause.</summary>
    Complete,

    /// <summary>Smart Turn heard an unfinished turn, but the pause outlasted the timeout.</summary>
    Timeout,

    /// <summary>The turn reached the longest a turn may be.</summary>
    MaxLength
}

public sealed class TurnTakerOptions
{
    /// <summary>Smart Turn probability at which a pause ends the turn.</summary>
    public float CompleteThreshold { get; init; } = 0.5f;

    /// <summary>A pause this long ends the turn even when Smart Turn says unfinished (LIVEVOICE.md §2.3).</summary>
    public int TimeoutMs { get; init; } = 1500;

    /// <summary>
    /// A turn with less speech than this is only judged once its pause reaches
    /// <see cref="ShortTurnPauseMs"/>. "Hey Automaton," followed by a 350 ms breath sounds finished
    /// to Smart Turn (p 0.84 in the phase 3 test), but a question usually follows it.
    /// </summary>
    public int ShortTurnMs { get; init; } = 2000;

    /// <summary>The pause a short turn needs before it is judged, counted from the VAD's end of speech (after its 200 ms hangover).</summary>
    public int ShortTurnPauseMs { get; init; } = 400;

    /// <summary>Audio kept from before speech started, so the first word's onset is not cut.</summary>
    public int PreRollMs { get; init; } = 300;

    public int MaxTurnMs { get; init; } = 60_000;
}

/// <summary>What one turn produced: its audio and why it ended.</summary>
public sealed class CompletedTurn
{
    public float[] Audio { get; init; } = [];
    public TurnEndReason Reason { get; init; }

    /// <summary>Smart Turn's verdict at the pause that ended it (NaN when it did not run).</summary>
    public float Probability { get; init; } = float.NaN;
}

/// <summary>
/// Decides when the person has finished their turn (LIVEVOICE.md §2.3): speech is collected while
/// the VAD hears it; at each pause Smart Turn is asked whether the turn sounds finished; if it
/// says no, the turn still ends once the pause outlasts the timeout. Speech that resumes before
/// that simply continues the turn.
///
/// Fed 16 kHz audio in chunks with the VAD's verdict for each; the clock is the audio itself, so
/// it is exact and testable. The turn model is a delegate, so tests can use a fake one.
/// </summary>
public sealed class TurnTaker
{
    private readonly Func<float[], float> _isComplete;
    private readonly TurnTakerOptions _options;
    private readonly List<float> _turn = new();
    private readonly Queue<float[]> _preRoll = new();
    private int _preRollSamples;
    private bool _inTurn;
    private bool _pauseChecked;
    private int _pauseMs;
    private float _lastProbability = float.NaN;

    public TurnTaker(Func<float[], float> isComplete, TurnTakerOptions? options = null)
    {
        _isComplete = isComplete ?? throw new ArgumentNullException(nameof(isComplete));
        _options = options ?? new TurnTakerOptions();
    }

    public bool InTurn => _inTurn;

    /// <summary>The turn so far - for streaming it to STT and for barge-in decisions.</summary>
    public int TurnMs => _turn.Count * 1000 / 16000;

    /// <summary>A chunk of audio with the VAD's event for it. Returns the turn when it ends.</summary>
    public CompletedTurn? Push(ReadOnlySpan<float> chunk, SpeechEvent speech, bool inSpeech)
    {
        var chunkMs = chunk.Length * 1000 / 16000;
        if (!_inTurn)
        {
            KeepPreRoll(chunk);
            if (speech != SpeechEvent.Started)
            {
                return null;
            }

            _inTurn = true;
            _pauseMs = 0;
            _pauseChecked = false;
            foreach (var earlier in _preRoll)
            {
                _turn.AddRange(earlier);
            }

            _preRoll.Clear();
            _preRollSamples = 0;
            AutomatonDebug.Log($"[LIVEVOICE] TurnTaker: turn started (pre-roll {_turn.Count * 1000 / 16000} ms)");
            return null;
        }

        _turn.AddRange(chunk.ToArray());
        if (TurnMs >= _options.MaxTurnMs)
        {
            return Finish(TurnEndReason.MaxLength);
        }

        if (inSpeech && speech != SpeechEvent.Ended)
        {
            // Talking again: any pause so far was only a pause.
            _pauseMs = 0;
            _pauseChecked = false;
            return null;
        }

        _pauseMs += chunkMs;
        var needPauseMs = TurnMs - _pauseMs < _options.ShortTurnMs ? _options.ShortTurnPauseMs : 0;
        if (!_pauseChecked && _pauseMs >= needPauseMs)
        {
            // Once per pause (the VAD's hangover has already passed): is the turn finished?
            _pauseChecked = true;
            _lastProbability = _isComplete(_turn.ToArray());
            AutomatonDebug.Log($"[LIVEVOICE] TurnTaker: pause after {TurnMs} ms, turn complete p={_lastProbability:0.00}");
            if (_lastProbability >= _options.CompleteThreshold)
            {
                return Finish(TurnEndReason.Complete);
            }
        }

        return _pauseMs >= _options.TimeoutMs ? Finish(TurnEndReason.Timeout) : null;
    }

    public void Reset()
    {
        _turn.Clear();
        _preRoll.Clear();
        _preRollSamples = 0;
        _inTurn = false;
        _pauseMs = 0;
        _pauseChecked = false;
        _lastProbability = float.NaN;
    }

    private CompletedTurn Finish(TurnEndReason reason)
    {
        var turn = new CompletedTurn { Audio = _turn.ToArray(), Reason = reason, Probability = _lastProbability };
        AutomatonDebug.Log($"[LIVEVOICE] TurnTaker: turn ended ({reason}) after {turn.Audio.Length * 1000 / 16000} ms, p={_lastProbability:0.00}");
        Reset();
        return turn;
    }

    private void KeepPreRoll(ReadOnlySpan<float> chunk)
    {
        _preRoll.Enqueue(chunk.ToArray());
        _preRollSamples += chunk.Length;
        var limit = _options.PreRollMs * 16;
        while (_preRollSamples > limit && _preRoll.Count > 1)
        {
            _preRollSamples -= _preRoll.Dequeue().Length;
        }
    }
}
