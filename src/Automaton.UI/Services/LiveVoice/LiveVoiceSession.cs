using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Automaton.Core.Services;
using Automaton.Core.Voice;

namespace Automaton.UI.Services.LiveVoice;

public enum LiveVoiceState
{
    Off,
    Starting,
    Listening,
    UserSpeaking,
    Thinking,
    Speaking
}

/// <summary>What live voice needs from the chat it talks through (LIVEVOICE.md §5).</summary>
public interface ILiveVoiceChat
{
    /// <summary>
    /// Sends <paramref name="text"/> as the user's message, as if typed. Must return once the
    /// message is on its way, not when the reply is done: the session's worker waits on it.
    /// </summary>
    /// <param name="heardBeforeInterruption">
    /// When this turn talked over a reply, the words of it that were actually heard (see
    /// <see cref="LiveVoiceSession.WithInterruptionNote"/>); otherwise null.
    /// </param>
    Task SendUserTurnAsync(string text, string? heardBeforeInterruption);

    /// <summary>Stops the reply being generated - the cooperative stop, never the host kill.</summary>
    void StopReply();

    /// <summary>Whether a reply is still being generated.</summary>
    bool IsReplying { get; }
}

/// <summary>
/// A live voice conversation (LIVEVOICE.md §2, §4): the mic and speakers open together with echo
/// cancellation; Silero and Smart Turn decide when the person has finished; their words stream to
/// speech-to-text and go to the chat as their message; the reply's text is spoken as it streams;
/// and talking over Automaton interrupts it, with what was actually heard passed on to the model.
///
/// Audio arrives on the capture thread and is handed to one worker, so the turn model (40-90 ms)
/// never stalls capture. Everything the worker decides is logged under [LIVEVOICE].
/// </summary>
public sealed class LiveVoiceSession : IAsyncDisposable
{
    private const int ChunkSamples = SileroVad.ChunkSamples;
    private const int ChunkMs = 32;

    /// <summary>
    /// Speech while Automaton talks counts as an interruption after this long even with no words yet.
    /// Only while it can actually be heard: when it is still thinking there is nothing to talk over,
    /// and a cough or the television must not cancel the reply.
    /// </summary>
    private const int BargeInWithoutWordsMs = 600;

    private static readonly HashSet<string> Backchannels = new(StringComparer.OrdinalIgnoreCase)
    {
        "uh-huh", "uh", "huh", "mm", "mhm", "mm-hmm", "hmm", "yeah", "yep", "yes", "okay", "ok", "right", "sure", "cool", "nice", "ah", "oh", "aha"
    };

    private readonly LiveVoiceConfig _config;
    private readonly ILiveVoiceChat _chat;
    private readonly Channel<float[]> _frames = Channel.CreateUnbounded<float[]>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource _cts = new();

    private ILiveVoiceAudio? _audio;
    private SpeechOutput? _speech;
    private IStreamingSpeechToText? _stt;
    private SileroVad? _vad;
    private SmartTurnDetector? _turnModel;
    private Task _worker = Task.CompletedTask;
    private LiveVoiceState _state = LiveVoiceState.Off;
    private volatile string _latestPartial = string.Empty;
    private string? _interruptedHeard;
    private volatile bool _replyExpected;
    private volatile bool _muted;
    private volatile bool _holding;
    private readonly object _replyGate = new();
    private readonly List<string> _unpromptedWaiting = new();

    private readonly bool _listenToMicrophone;
    private readonly Func<ILiveVoiceAudio>? _audioFactory;

    /// <param name="listenToMicrophone">
    /// False for testing: the mic is still opened (the speaker stream and echo cancellation need
    /// it) but what it hears is ignored, and <see cref="InjectAudio"/> supplies the person instead.
    /// </param>
    /// <param name="audio">
    /// Where the sound comes from and goes to. Null (the default) is this PC's microphone and
    /// speakers, as the live voice settings choose them; a phone supplies its socket
    /// (<see cref="RemoteLiveVoiceAudio"/>).
    /// </param>
    public LiveVoiceSession(LiveVoiceConfig config, ILiveVoiceChat chat, bool listenToMicrophone = true, Func<ILiveVoiceAudio>? audio = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _chat = chat ?? throw new ArgumentNullException(nameof(chat));
        _listenToMicrophone = listenToMicrophone;
        _audioFactory = audio;
    }

    /// <summary>Feeds 16 kHz mono audio as if the mic had heard it (tests and harnesses).</summary>
    public void InjectAudio(ReadOnlySpan<float> samples)
    {
        for (var i = 0; i < samples.Length; i += 160)
        {
            // Muted as the microphone is: silence in its place.
            var length = Math.Min(160, samples.Length - i);
            _frames.Writer.TryWrite(_muted ? new float[length] : samples.Slice(i, length).ToArray());
        }
    }

    /// <summary>The state changed; the string says it in words. Raised on a background thread.</summary>
    public event Action<LiveVoiceState, string>? StateChanged;

    /// <summary>What the person is saying so far, as it streams in. Raised on a background thread.</summary>
    public event Action<string>? Transcript;

    /// <summary>Something went wrong that ends the session.</summary>
    public event Action<string>? Failed;

    public LiveVoiceState State => _state;

    /// <summary>
    /// The microphone is muted: what it hears is replaced by silence, so a turn in progress ends
    /// normally and nothing new starts. Automaton still speaks.
    /// </summary>
    public bool Muted
    {
        get => _muted;
        set
        {
            if (_muted == value)
            {
                return;
            }

            _muted = value;
            AutomatonDebug.Log($"[LIVEVOICE] Session: microphone {(value ? "muted" : "unmuted")}");
        }
    }

    /// <summary>
    /// "Stop listening" was said: everything is still heard, transcribed and shown, but a finished
    /// turn is not sent to the chat and talking does not interrupt Automaton, until "start
    /// listening" is said. Unlike <see cref="Muted"/> the microphone stays live - it has to, to
    /// hear the command that ends it.
    /// </summary>
    public bool IsHolding => _holding;

    /// <summary>Raised when "stop listening" or "start listening" changes <see cref="IsHolding"/>.</summary>
    public event Action<bool>? HoldingChanged;

    private const string HoldingDetail = "Not listening - say \"start listening\" to carry on";

    private static readonly Regex ListeningCommand = new(
        @"^(?:(?:hey|ok|okay)\s+)?(?:automaton\s+)?(?<verb>stop|start)\s+listening(?:\s+(?:again|now|please))?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// Whether a whole turn was one of the two listening commands, and which. Only the entire
    /// utterance counts - "I'll stop listening to that podcast" is a message, not a command.
    /// </summary>
    public static bool TryParseListeningCommand(string? text, out bool startListening)
    {
        startListening = false;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var words = Regex.Replace(text.ToLowerInvariant(), @"[^a-z\s]", " ");
        words = Regex.Replace(words, @"\s+", " ").Trim();
        var match = ListeningCommand.Match(words);
        if (!match.Success)
        {
            return false;
        }

        startListening = string.Equals(match.Groups["verb"].Value, "start", StringComparison.OrdinalIgnoreCase);
        return true;
    }

    /// <summary>
    /// The chat has started a reply that is to be spoken: the one to the person's turn, or one
    /// nobody asked for (the Director's news). Queued behind anything still playing rather than
    /// cutting it off. Followed by <see cref="OnReplyText"/> and <see cref="OnReplyFinished"/>.
    /// </summary>
    public void ExpectReply()
    {
        if (_speech == null)
        {
            AutomatonDebug.Log("[LIVEVOICE] Session.ExpectReply: not started; ignored");
            return;
        }

        lock (_replyGate)
        {
            _speech.BeginReply(afterCurrent: true);
            _replyExpected = true;
        }

        AutomatonDebug.Log("[LIVEVOICE] Session.ExpectReply: a reply is coming");
    }

    /// <summary>
    /// Speaks whole text nobody asked for (a chat summary, an apology after a failure). Waits for
    /// a reply that is still streaming to finish, and then for anything playing, so it never
    /// lands in the middle of another sentence.
    /// </summary>
    public void SpeakUnprompted(string text)
    {
        if (_speech == null || string.IsNullOrWhiteSpace(text))
        {
            AutomatonDebug.Log("[LIVEVOICE] Session.SpeakUnprompted: nothing to say, or not started");
            return;
        }

        lock (_replyGate)
        {
            if (_replyExpected)
            {
                _unpromptedWaiting.Add(text);
                AutomatonDebug.Log($"[LIVEVOICE] Session.SpeakUnprompted: a reply is streaming; {text.Length} chars wait for it");
                return;
            }

            SpeakQueuedLocked(text);
        }

        MarkSpeaking();
    }

    private void SpeakQueuedLocked(string text)
    {
        _speech!.BeginReply(afterCurrent: true);
        _speech.AddText(text);
        _speech.EndReply();
        AutomatonDebug.Log($"[LIVEVOICE] Session: speaking {text.Length} chars nobody asked for");
    }

    /// <summary>The words sent to the model after an interruption: the note of what was heard, then what was said.</summary>
    public static string WithInterruptionNote(string text, string? heardBeforeInterruption)
    {
        // Only when words were actually heard: an interruption before any sound (while the reply
        // was still being thought about) tells the model nothing its stopped reply does not.
        return string.IsNullOrWhiteSpace(heardBeforeInterruption)
            ? text
            : $"[I interrupted you. I heard you say: \"{heardBeforeInterruption}\" - I did not hear the rest.]\n{text}";
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        AutomatonDebug.Log($"[LIVEVOICE] Session.StartAsync: Entry - stt={_config.SttProvider}, setup={_config.AudioSetup}, echo={_config.EchoCancellation}");
        SetState(LiveVoiceState.Starting, "Starting the speech servers…");

        var tts = new TextToSpeechServer();
        var ttsStart = Task.Run(() => tts.StartAsync(_config, "desktop", tieToThisProcess: true, cancellationToken), cancellationToken);
        Task<(bool Ready, string Message)> sttStart = _config.UsesWhisper
            ? Task.FromResult((true, "whisper-server"))
            : Task.Run(() => new SpeechToTextServer().StartAsync(_config, "desktop", tieToThisProcess: true, cancellationToken), cancellationToken);
        var (ttsReady, ttsMessage) = await ttsStart.ConfigureAwait(false);
        var (sttReady, sttMessage) = await sttStart.ConfigureAwait(false);
        if (!ttsReady || !sttReady)
        {
            var problem = !ttsReady ? ttsMessage : sttMessage;
            AutomatonDebug.LogWarning($"[LIVEVOICE] Session.StartAsync: Exit - a server did not start: {problem}");
            throw new InvalidOperationException(problem);
        }

        _stt = _config.UsesWhisper
            ? new WhisperSegmentSpeechToText(new Uri(_config.WhisperServerUrl.TrimEnd('/') + "/"))
            : new NemoRealtimeSpeechToText(NemoRealtimeSpeechToText.EndpointFor(_config.SttPort));
        _stt.Partial += OnPartial;
        _vad = new SileroVad();
        _turnModel = new SmartTurnDetector();

        _audio = _audioFactory?.Invoke() ?? CreateLocalAudio();
        _speech = new SpeechOutput(_audio, new KokoroTextToSpeech(KokoroTextToSpeech.ServerFor(_config.TtsPort), _config.TtsVoice, _config.TtsSpeed));
        _speech.FirstAudio += ms => AutomatonDebug.Log($"[LIVEVOICE] Session: reply audible {ms} ms after its first text");
        _audio.FrameCaptured += frame =>
        {
            if (_listenToMicrophone)
            {
                // Muted: silence in place of the room, so the turn logic still sees time pass.
                _frames.Writer.TryWrite(_muted ? new float[frame.Length] : (float[])frame.Clone());
            }
        };
        _audio.Failed += ex => Fail($"The microphone stopped: {ex.Message}");
        _audio.Start();

        // The mode actually running: Windows' echo cancellation falls back to WebRTC's on a
        // microphone that cannot take it.
        var running = _audio.Mode;
        _worker = Task.Run(() => WorkAsync(running, _cts.Token));
        await Task.Delay(_config.ResolveWarmUpMs(running), cancellationToken).ConfigureAwait(false);
        SetState(LiveVoiceState.Listening, $"Listening ({_audio.MicrophoneName}, {EchoCheck.Describe(running)})");
        AutomatonDebug.Log($"[LIVEVOICE] Session.StartAsync: Exit - {ttsMessage} / {sttMessage}");
    }

    /// <summary>This PC's microphone and speakers, with the echo cancellation the settings and the output call for.</summary>
    private DuplexAudio CreateLocalAudio()
    {
        var mode = _config.ResolveEchoCancellation();
        if (mode != EchoCancellationMode.Off &&
            string.Equals(_config.EchoCancellation?.Trim(), LiveVoiceConfig.Automatic, StringComparison.OrdinalIgnoreCase) &&
            AudioDevices.IsWornOnTheHead(_config.SpeakersId))
        {
            // Automatic echo cancellation, and the output is headphones or a headset: the mic
            // cannot hear it, whatever the audio setup says, so there is no echo to cancel.
            AutomatonDebug.Log("[LIVEVOICE] Session.StartAsync: the output is worn on the head; no echo cancellation needed");
            mode = EchoCancellationMode.Off;
        }

        return new DuplexAudio(mode, _config.ResolveWarmUpMs(mode), _config.MicrophoneId, _config.SpeakersId);
    }

    /// <summary>More text of the reply being generated.</summary>
    public void OnReplyText(string delta)
    {
        if (_speech == null || !_replyExpected || string.IsNullOrEmpty(delta))
        {
            return;
        }

        _speech.AddText(delta);
        MarkSpeaking();
    }

    private void MarkSpeaking()
    {
        // Not while the person is talking: their turn's state wins until it ends.
        if (_state is LiveVoiceState.Thinking or LiveVoiceState.Listening)
        {
            SetState(LiveVoiceState.Speaking, "Speaking - talk to interrupt");
        }
    }

    /// <summary>The reply has been generated in full.</summary>
    public void OnReplyFinished()
    {
        if (_speech == null || !_replyExpected)
        {
            return;
        }

        AutomatonDebug.Log("[LIVEVOICE] Session: reply finished generating");
        lock (_replyGate)
        {
            _replyExpected = false;
            _speech.EndReply();
            foreach (var waiting in _unpromptedWaiting)
            {
                SpeakQueuedLocked(waiting);
            }

            _unpromptedWaiting.Clear();
        }
    }

    private async Task WorkAsync(EchoCancellationMode mode, CancellationToken cancellationToken)
    {
        var detector = new SpeechDetector();
        var taker = new TurnTaker(audio => _turnModel!.Predict(audio), new TurnTakerOptions { TimeoutMs = 1500 });
        var pending = new FrameAccumulator(ChunkSamples);
        var preRoll = new Queue<float[]>();
        var bargeInCandidate = false;
        var bargeInConfirmed = false;
        var bargeInMs = 0;
        var sttOpen = false;

        await foreach (var frame in _frames.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            var chunks = new List<float[]>();
            pending.Add(frame, chunk => chunks.Add((float[])chunk.Clone()));
            foreach (var chunk in chunks)
            {
                try
                {
                    var probability = _vad!.Process(chunk);
                    var speechEvent = detector.Push(probability, ChunkMs);
                    var wasInTurn = taker.InTurn;
                    var completed = taker.Push(chunk, speechEvent, detector.InSpeech);

                    if (!wasInTurn && taker.InTurn)
                    {
                        // A turn began: open speech-to-text with the audio from just before it.
                        var automatonBusy = _speech!.IsSpeaking || _chat.IsReplying || _state == LiveVoiceState.Thinking;
                        bargeInCandidate = automatonBusy;
                        bargeInConfirmed = false;
                        bargeInMs = 0;
                        _latestPartial = string.Empty;
                        await _stt!.StartTurnAsync(cancellationToken).ConfigureAwait(false);
                        sttOpen = true;
                        foreach (var earlier in preRoll)
                        {
                            _stt.PushAudio(earlier);
                        }

                        _stt.PushAudio(chunk);
                        preRoll.Clear();
                        AutomatonDebug.Log($"[LIVEVOICE] Session: speech started (Automaton busy={automatonBusy})");
                        if (!automatonBusy && !_holding)
                        {
                            SetState(LiveVoiceState.UserSpeaking, "Hearing you…");
                        }
                    }
                    else if (taker.InTurn && sttOpen)
                    {
                        _stt!.PushAudio(chunk);
                    }
                    else if (!taker.InTurn)
                    {
                        preRoll.Enqueue(chunk);
                        while (preRoll.Count > 10)
                        {
                            preRoll.Dequeue();
                        }
                    }

                    // Not listening: talk in the room is not for Automaton, so it does not cut it off.
                    if (bargeInCandidate && !bargeInConfirmed && taker.InTurn && !_holding)
                    {
                        bargeInMs += ChunkMs;
                        if (IsRealInterruption(_latestPartial) || (bargeInMs >= BargeInWithoutWordsMs && _speech!.IsAudible))
                        {
                            bargeInConfirmed = true;
                            BargeIn(bargeInMs);
                        }
                    }

                    if (completed != null)
                    {
                        await OnTurnCompletedAsync(completed, bargeInCandidate && !bargeInConfirmed, bargeInMs, cancellationToken).ConfigureAwait(false);
                        sttOpen = false;
                        bargeInCandidate = false;
                        bargeInConfirmed = false;
                    }

                    if (!taker.InTurn && _state is LiveVoiceState.Speaking or LiveVoiceState.Thinking && !_speech!.IsSpeaking && !_chat.IsReplying && !_replyExpected)
                    {
                        SetState(LiveVoiceState.Listening, "Listening");
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    AutomatonDebug.LogError($"[LIVEVOICE] Session: worker error {ex.GetType().Name}: {ex.Message}");
                }
            }
        }
    }

    /// <summary>Talking over Automaton for real: silence it, stop the reply, and keep what was heard.</summary>
    private void BargeIn(int afterMs)
    {
        var heard = _speech!.Interrupt();
        var wasReplying = _chat.IsReplying;
        if (wasReplying)
        {
            _chat.StopReply();
        }

        lock (_replyGate)
        {
            _replyExpected = false;
            _unpromptedWaiting.Clear();
        }

        _interruptedHeard = heard;
        AutomatonDebug.Log($"[LIVEVOICE] Session: BARGE-IN after {afterMs} ms ('{_latestPartial}'); heard '{heard}'; reply stopped={wasReplying}");
        SetState(LiveVoiceState.UserSpeaking, "Hearing you…");
    }

    private async Task OnTurnCompletedAsync(CompletedTurn turn, bool unconfirmedBargeIn, int bargeInMs, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var text = (await _stt!.FinishTurnAsync(cancellationToken).ConfigureAwait(false)).Trim();
        AutomatonDebug.Log($"[LIVEVOICE] Session: turn ended ({turn.Reason}, p={turn.Probability:0.00}), text in {stopwatch.ElapsedMilliseconds} ms: '{text}'");
        Transcript?.Invoke(string.Empty);

        // The two commands are acted on whether or not Automaton is listening, and never sent.
        if (TryParseListeningCommand(text, out var startListening))
        {
            _interruptedHeard = null;
            SetHolding(!startListening, text);
            return;
        }

        if (_holding)
        {
            AutomatonDebug.Log($"[LIVEVOICE] Session: not listening - '{text}' heard and shown but not sent");
            return;
        }

        if (unconfirmedBargeIn)
        {
            if (!IsRealInterruption(text))
            {
                // "Mm-hm" or a noise while Automaton was busy: not an interruption, and not a message either.
                AutomatonDebug.Log($"[LIVEVOICE] Session: '{text}' while Automaton was busy was not an interruption; carrying on");
                return;
            }

            // The words only arrived with the final transcript: it was an interruption after all.
            _latestPartial = text;
            BargeIn(bargeInMs);
        }

        if (text.Length == 0 || !text.Any(char.IsLetterOrDigit))
        {
            SetState(LiveVoiceState.Listening, "Listening");
            return;
        }

        var heard = _interruptedHeard;
        _interruptedHeard = null;

        lock (_replyGate)
        {
            _speech!.BeginReply();
            _replyExpected = true;
        }

        SetState(LiveVoiceState.Thinking, "Thinking…");
        await _chat.SendUserTurnAsync(text, heard).ConfigureAwait(false);
    }

    /// <summary>At least one word that is not just "yeah", "mm-hm" or the like.</summary>
    public static bool IsRealInterruption(string partial)
    {
        if (string.IsNullOrWhiteSpace(partial))
        {
            return false;
        }

        var words = partial.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(w => new string(w.Where(c => char.IsLetterOrDigit(c) || c == '-').ToArray()))
            .Where(w => w.Length > 0)
            .ToList();
        return words.Any(w => !Backchannels.Contains(w));
    }

    private void OnPartial(string text)
    {
        _latestPartial = text;
        Transcript?.Invoke(text);
    }

    /// <summary>Starts or ends "not listening", and says so on the status line.</summary>
    private void SetHolding(bool holding, string heard)
    {
        if (_holding == holding)
        {
            AutomatonDebug.Log($"[LIVEVOICE] Session: '{heard}' - already {(holding ? "not listening" : "listening")}");
            return;
        }

        _holding = holding;
        AutomatonDebug.Log($"[LIVEVOICE] Session: '{heard}' - {(holding ? "stopped listening: turns are shown but not sent" : "listening again")}");
        HoldingChanged?.Invoke(holding);

        // The state itself may not change (Listening either way), so the status is pushed directly.
        var state = _state is LiveVoiceState.UserSpeaking ? LiveVoiceState.Listening : _state;
        _state = state;
        StateChanged?.Invoke(state, holding ? HoldingDetail : DetailFor(state));
    }

    private static string DetailFor(LiveVoiceState state) => state switch
    {
        LiveVoiceState.Thinking => "Thinking…",
        LiveVoiceState.Speaking => "Speaking - talk to interrupt",
        LiveVoiceState.UserSpeaking => "Hearing you…",
        _ => "Listening"
    };

    private void SetState(LiveVoiceState state, string detail)
    {
        // While not listening, the resting status says how to get back.
        if (_holding && state == LiveVoiceState.Listening)
        {
            detail = HoldingDetail;
        }

        if (_state == state && state != LiveVoiceState.Starting)
        {
            return;
        }

        _state = state;
        AutomatonDebug.Log($"[LIVEVOICE] Session: state {state} - {detail}");
        StateChanged?.Invoke(state, detail);
    }

    private void Fail(string reason)
    {
        AutomatonDebug.LogError($"[LIVEVOICE] Session: failed - {reason}");
        Failed?.Invoke(reason);
    }

    public async ValueTask DisposeAsync()
    {
        AutomatonDebug.Log("[LIVEVOICE] Session.DisposeAsync: Entry");
        _cts.Cancel();
        _frames.Writer.TryComplete();
        try
        {
            await _worker.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
        {
        }

        _speech?.Interrupt();
        _audio?.Stop();
        _audio?.Dispose();
        _speech?.Dispose();
        if (_stt != null)
        {
            await _stt.DisposeAsync().ConfigureAwait(false);
        }

        _vad?.Dispose();
        _turnModel?.Dispose();
        SetState(LiveVoiceState.Off, "Live voice off");
        AutomatonDebug.Log("[LIVEVOICE] Session.DisposeAsync: Exit");
    }
}
