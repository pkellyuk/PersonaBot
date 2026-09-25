using System.Diagnostics;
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
    /// <summary>Sends <paramref name="text"/> as the user's message, as if typed.</summary>
    Task SendUserTurnAsync(string text);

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

    /// <summary>Speech while Automaton talks counts as an interruption after this long even with no words yet.</summary>
    private const int BargeInWithoutWordsMs = 600;

    private static readonly HashSet<string> Backchannels = new(StringComparer.OrdinalIgnoreCase)
    {
        "uh-huh", "uh", "huh", "mm", "mhm", "mm-hmm", "hmm", "yeah", "yep", "yes", "okay", "ok", "right", "sure", "cool", "nice", "ah", "oh", "aha"
    };

    private readonly LiveVoiceConfig _config;
    private readonly ILiveVoiceChat _chat;
    private readonly Channel<float[]> _frames = Channel.CreateUnbounded<float[]>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource _cts = new();

    private DuplexAudio? _audio;
    private SpeechOutput? _speech;
    private IStreamingSpeechToText? _stt;
    private SileroVad? _vad;
    private SmartTurnDetector? _turnModel;
    private Task _worker = Task.CompletedTask;
    private LiveVoiceState _state = LiveVoiceState.Off;
    private volatile string _latestPartial = string.Empty;
    private string? _interruptedHeard;
    private bool _replyExpected;

    private readonly bool _listenToMicrophone;

    /// <param name="listenToMicrophone">
    /// False for testing: the mic is still opened (the speaker stream and echo cancellation need
    /// it) but what it hears is ignored, and <see cref="InjectAudio"/> supplies the person instead.
    /// </param>
    public LiveVoiceSession(LiveVoiceConfig config, ILiveVoiceChat chat, bool listenToMicrophone = true)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _chat = chat ?? throw new ArgumentNullException(nameof(chat));
        _listenToMicrophone = listenToMicrophone;
    }

    /// <summary>Feeds 16 kHz mono audio as if the mic had heard it (tests and harnesses).</summary>
    public void InjectAudio(ReadOnlySpan<float> samples)
    {
        for (var i = 0; i < samples.Length; i += 160)
        {
            _frames.Writer.TryWrite(samples.Slice(i, Math.Min(160, samples.Length - i)).ToArray());
        }
    }

    /// <summary>The state changed; the string says it in words. Raised on a background thread.</summary>
    public event Action<LiveVoiceState, string>? StateChanged;

    /// <summary>What the person is saying so far, as it streams in. Raised on a background thread.</summary>
    public event Action<string>? Transcript;

    /// <summary>Something went wrong that ends the session.</summary>
    public event Action<string>? Failed;

    public LiveVoiceState State => _state;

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

        var mode = _config.ResolveEchoCancellation();
        _audio = new DuplexAudio(mode, _config.ResolveWarmUpMs(mode));
        _speech = new SpeechOutput(_audio, new KokoroTextToSpeech(KokoroTextToSpeech.ServerFor(_config.TtsPort), _config.TtsVoice, _config.TtsSpeed));
        _speech.FirstAudio += ms => AutomatonDebug.Log($"[LIVEVOICE] Session: reply audible {ms} ms after its first text");
        _audio.FrameCaptured += frame =>
        {
            if (_listenToMicrophone)
            {
                _frames.Writer.TryWrite((float[])frame.Clone());
            }
        };
        _audio.Failed += ex => Fail($"The microphone stopped: {ex.Message}");
        _audio.Start();

        _worker = Task.Run(() => WorkAsync(mode, _cts.Token));
        await Task.Delay(_config.ResolveWarmUpMs(mode), cancellationToken).ConfigureAwait(false);
        SetState(LiveVoiceState.Listening, $"Listening ({_audio.MicrophoneName}, {EchoCheck.Describe(mode)})");
        AutomatonDebug.Log($"[LIVEVOICE] Session.StartAsync: Exit - {ttsMessage} / {sttMessage}");
    }

    /// <summary>More text of the reply being generated.</summary>
    public void OnReplyText(string delta)
    {
        if (_speech == null || !_replyExpected || string.IsNullOrEmpty(delta))
        {
            return;
        }

        _speech.AddText(delta);
        if (_state == LiveVoiceState.Thinking)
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
        _replyExpected = false;
        _speech.EndReply();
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
                        if (!automatonBusy)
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

                    if (bargeInCandidate && !bargeInConfirmed && taker.InTurn)
                    {
                        bargeInMs += ChunkMs;
                        if (IsRealInterruption(_latestPartial) || bargeInMs >= BargeInWithoutWordsMs)
                        {
                            bargeInConfirmed = true;
                            BargeIn(bargeInMs);
                        }
                    }

                    if (completed != null)
                    {
                        await OnTurnCompletedAsync(completed, bargeInCandidate && !bargeInConfirmed, cancellationToken).ConfigureAwait(false);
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

        _replyExpected = false;
        _interruptedHeard = heard;
        AutomatonDebug.Log($"[LIVEVOICE] Session: BARGE-IN after {afterMs} ms ('{_latestPartial}'); heard '{heard}'; reply stopped={wasReplying}");
        SetState(LiveVoiceState.UserSpeaking, "Hearing you…");
    }

    private async Task OnTurnCompletedAsync(CompletedTurn turn, bool unconfirmedBargeIn, CancellationToken cancellationToken)
    {
        if (unconfirmedBargeIn)
        {
            // "Mm-hm" while Automaton talked: not an interruption, and not a message either.
            AutomatonDebug.Log($"[LIVEVOICE] Session: '{_latestPartial}' while Automaton spoke was a backchannel; carrying on");
            await _stt!.CancelTurnAsync().ConfigureAwait(false);
            return;
        }

        var stopwatch = Stopwatch.StartNew();
        var text = (await _stt!.FinishTurnAsync(cancellationToken).ConfigureAwait(false)).Trim();
        AutomatonDebug.Log($"[LIVEVOICE] Session: turn ended ({turn.Reason}, p={turn.Probability:0.00}), text in {stopwatch.ElapsedMilliseconds} ms: '{text}'");
        Transcript?.Invoke(string.Empty);
        if (text.Length == 0 || !text.Any(char.IsLetterOrDigit))
        {
            SetState(LiveVoiceState.Listening, "Listening");
            return;
        }

        // Only when words were actually heard: an interruption before any sound (while the reply
        // was still being thought about) tells the model nothing its stopped reply does not.
        var message = text;
        if (!string.IsNullOrWhiteSpace(_interruptedHeard))
        {
            message = $"[I interrupted you. I heard you say: \"{_interruptedHeard}\" - I did not hear the rest.]\n{text}";
        }

        _interruptedHeard = null;

        _speech!.BeginReply();
        _replyExpected = true;
        SetState(LiveVoiceState.Thinking, "Thinking…");
        await _chat.SendUserTurnAsync(message).ConfigureAwait(false);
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

    private void SetState(LiveVoiceState state, string detail)
    {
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
