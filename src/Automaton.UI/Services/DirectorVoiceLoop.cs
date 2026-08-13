using System;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Automaton.AI.Director;
using Automaton.Core.Services;

namespace Automaton.UI.Services;

/// <summary>
/// The spoken conversation with the Director: microphone in, speech out.
///
/// Lives in the UI project because that is where the STT and TTS implementations are,
/// but it holds no view state and knows nothing about the chat. It is a pipe between
/// two things that already exist - the capture device (via
/// <see cref="MicrophoneArbiter"/>) and the Director conversation.
///
/// The turn boundary is <c>SpeechEndedAfterSilence</c>, which the Whisper pipeline
/// raises only once every captured utterance has been transcribed and delivered. That
/// is exactly a spoken turn: everything said since the last pause, complete.
/// </summary>
public sealed class DirectorVoiceLoop
{
    private readonly DirectorConversationService _director;
    private readonly HalfDuplexSpeaker _speaker;
    private readonly MicrophoneArbiter _arbiter;

    private readonly object _lock = new();
    private readonly StringBuilder _heard = new();
    private readonly SemaphoreSlim _voiceTurnGate = new(1, 1);

    private MicrophoneLease? _lease;
    private CancellationTokenSource? _cts;
    private bool _isMuted;

    /// <summary>Raised when the loop starts or stops, so a view can show the state.</summary>
    public event Action<bool>? ActiveChanged;

    /// <summary>Raised when capture is muted or resumed without ending the session.</summary>
    public event Action<bool>? MutedChanged;

    /// <summary>
    /// The locally recognised fragments accumulated for the current spoken turn.
    /// Empty means the live buffer was finalized or deliberately discarded.
    /// </summary>
    public event Action<string>? RecognitionBufferChanged;

    /// <summary>
    /// Recognised speech leaving the live buffer, whether it became a Director turn
    /// or was locally finalized by mute/stop before submission.
    /// </summary>
    public event Action<string>? RecognitionFinalized;

    /// <summary>What the human was heard to say, once a turn is complete.</summary>
    public event Action<string>? Heard;

    /// <summary>What the Director said back. Already spoken by the time this fires.</summary>
    public event Action<string>? Said;

    /// <summary>
    /// A completed transcript rejected as noise or unrelated background speech.
    /// This is a text-only event and is never sent through the speaker.
    /// </summary>
    public event Action<string>? Ignored;

    /// <summary>Short status for a view: "Listening…", "Thinking…", "Speaking…".</summary>
    public event Action<string>? StatusChanged;

    /// <summary>
    /// Optional local context wrapper applied immediately before a recognised turn is
    /// sent to the Director. The unmodified words are still reported through
    /// <see cref="Heard"/>, so UI and diagnostics reflect what the user actually said.
    /// </summary>
    public Func<string, string>? UtteranceTransform { get; set; }

    public DirectorVoiceLoop(
        DirectorConversationService director,
        HalfDuplexSpeaker speaker,
        MicrophoneArbiter arbiter)
    {
        AutomatonDebug.Log("DirectorVoiceLoop: Constructor entry");

        _director = director ?? throw new ArgumentNullException(nameof(director));
        _speaker = speaker ?? throw new ArgumentNullException(nameof(speaker));
        _arbiter = arbiter ?? throw new ArgumentNullException(nameof(arbiter));

        AutomatonDebug.Log("DirectorVoiceLoop: Constructor exit");
    }

    public bool IsActive
    {
        get
        {
            lock (_lock)
            {
                return _lease != null;
            }
        }
    }

    /// <summary>True while the session remains active but microphone capture is stopped.</summary>
    public bool IsMuted
    {
        get
        {
            lock (_lock)
            {
                return _lease != null && _isMuted;
            }
        }
    }

    /// <summary>The transient dictated message currently waiting to be sent.</summary>
    public string RecognitionBuffer
    {
        get
        {
            lock (_lock)
            {
                return _heard.ToString();
            }
        }
    }

    /// <summary>Replaces the transient dictated message, for small edits in the UI.</summary>
    public void SetRecognitionBuffer(string? text)
    {
        string buffer;
        lock (_lock)
        {
            _heard.Clear();
            _heard.Append(text ?? string.Empty);
            buffer = _heard.ToString();
        }

        RecognitionBufferChanged?.Invoke(buffer);
    }

    /// <summary>Discards the transient dictated message without creating a turn.</summary>
    public void ClearRecognitionBuffer()
    {
        SetRecognitionBuffer(string.Empty);
    }

    /// <summary>Sends the transient dictated message through the normal voice-turn flow.</summary>
    public void SendRecognitionBuffer()
    {
        DispatchRecognitionBuffer();
    }

    /// <summary>
    /// Takes the microphone and starts listening. Idempotent.
    ///
    /// Takes rather than asks: the human turned the Director on, which settles who
    /// they want listening. The chat composer's dictation lease is revoked.
    /// </summary>
    public void Start()
    {
        AutomatonDebug.Log("DirectorVoiceLoop.Start: Entry");

        lock (_lock)
        {
            if (_lease != null)
            {
                AutomatonDebug.Log("DirectorVoiceLoop.Start: Exit - already active");
                return;
            }

            _cts = new CancellationTokenSource();
            _lease = _arbiter.Preempt(MicrophoneOwner.Director);

            _lease.TextRecognized += OnTextRecognized;
            _lease.SpeechEndedAfterSilence += OnSpeechEnded;

            _heard.Clear();
            _isMuted = false;
        }

        // Everything the Director says goes out through the half-duplex speaker, which
        // closes the microphone for the duration. Without that it would hear itself
        // and answer its own status reports.
        _director.DirectorSaid += OnDirectorSaid;
        _speaker.BargedIn += OnBargedIn;

        // Only now is there anyone to hear it, so let the Director volunteer news about
        // workers finishing and getting stuck.
        _director.NotificationsEnabled = true;

        _lease!.Start();

        ActiveChanged?.Invoke(true);
        RecognitionBufferChanged?.Invoke(string.Empty);
        StatusChanged?.Invoke("Listening…");

        AutomatonDebug.Log("DirectorVoiceLoop.Start: Exit - listening");
    }

    /// <summary>
    /// Stops or resumes only microphone capture. The Director conversation,
    /// notifications, queued speech, and summary output remain active.
    /// </summary>
    public void ToggleMute()
    {
        MicrophoneLease? lease;
        bool muted;
        string finalizedText;

        lock (_lock)
        {
            if (_lease == null)
            {
                AutomatonDebug.Log("DirectorVoiceLoop.ToggleMute: ignored - session is not active");
                return;
            }

            lease = _lease;
            _isMuted = !_isMuted;
            muted = _isMuted;
            finalizedText = _heard.ToString().Trim();
            _heard.Clear();
        }

        if (muted)
        {
            lease.Stop();
        }
        else
        {
            lease.Start();
        }

        MutedChanged?.Invoke(muted);
        if (!string.IsNullOrWhiteSpace(finalizedText))
        {
            RecognitionFinalized?.Invoke(finalizedText);
        }
        RecognitionBufferChanged?.Invoke(string.Empty);
        StatusChanged?.Invoke(muted ? "Microphone muted" : "Listening…");
        AutomatonDebug.Log($"DirectorVoiceLoop.ToggleMute: muted={muted}");
    }

    /// <summary>
    /// Stops listening and hands the microphone back. Idempotent.
    /// </summary>
    public void Stop()
    {
        AutomatonDebug.Log("DirectorVoiceLoop.Stop: Entry");

        MicrophoneLease? lease;
        CancellationTokenSource? cts;
        string finalizedText;

        bool wasMuted;
        lock (_lock)
        {
            if (_lease == null)
            {
                AutomatonDebug.Log("DirectorVoiceLoop.Stop: Exit - not active");
                return;
            }

            lease = _lease;
            cts = _cts;
            _lease = null;
            _cts = null;
            finalizedText = _heard.ToString().Trim();
            _heard.Clear();
            wasMuted = _isMuted;
            _isMuted = false;
        }

        _director.NotificationsEnabled = false;
        _director.DirectorSaid -= OnDirectorSaid;
        _speaker.BargedIn -= OnBargedIn;

        lease.TextRecognized -= OnTextRecognized;
        lease.SpeechEndedAfterSilence -= OnSpeechEnded;

        // Cut off anything mid-sentence: the human has switched the Director off and
        // should not be talked at afterwards.
        _speaker.Stop();

        lease.Stop();
        lease.Release();

        try
        {
            cts?.Cancel();
            cts?.Dispose();
        }
        catch (ObjectDisposedException)
        {
            // Already torn down elsewhere.
        }

        ActiveChanged?.Invoke(false);
        if (!string.IsNullOrWhiteSpace(finalizedText))
        {
            RecognitionFinalized?.Invoke(finalizedText);
        }
        RecognitionBufferChanged?.Invoke(string.Empty);
        if (wasMuted)
        {
            MutedChanged?.Invoke(false);
        }
        StatusChanged?.Invoke(string.Empty);

        AutomatonDebug.Log("DirectorVoiceLoop.Stop: Exit");
    }

    /// <summary>
    /// Accumulates recognised text. One spoken turn can arrive as several
    /// transcriptions, so nothing is sent until the speaker actually pauses.
    /// </summary>
    private void OnTextRecognized(object? sender, string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        string buffer;
        lock (_lock)
        {
            if (_isMuted)
            {
                return;
            }

            if (_heard.Length > 0)
            {
                _heard.Append(' ');
            }

            _heard.Append(text.Trim());
            buffer = _heard.ToString();
        }

        RecognitionBufferChanged?.Invoke(buffer);
        AutomatonDebug.Log($"[DirectorVoiceLoop] Heard fragment: {text}");
    }

    /// <summary>
    /// The speaker has stopped and everything is transcribed - that is a complete turn.
    /// </summary>
    private void OnSpeechEnded(object? sender, EventArgs e)
    {
        DispatchRecognitionBuffer();
    }

    private void DispatchRecognitionBuffer()
    {
        string utterance;
        CancellationToken token;

        lock (_lock)
        {
            if (_lease == null || _isMuted)
            {
                return;
            }

            utterance = _heard.ToString().Trim();
            _heard.Clear();
            token = _cts?.Token ?? CancellationToken.None;
        }

        RecognitionBufferChanged?.Invoke(string.Empty);
        RecognitionFinalized?.Invoke(utterance);

        if (string.IsNullOrWhiteSpace(utterance))
        {
            AutomatonDebug.Log("[DirectorVoiceLoop] Speech ended with nothing transcribed - ignoring");
            return;
        }

        AutomatonDebug.Log($"[DirectorVoiceLoop] Turn complete: {utterance}");
        Heard?.Invoke(utterance);

        // Fire-and-forget: the audio callback thread must not wait on a model call.
        // DirectorConversationService serialises turns internally, so a second
        // utterance arriving mid-thought queues rather than interleaves.
        var directorUtterance = UtteranceTransform?.Invoke(utterance) ?? utterance;
        var finalizedAt = Stopwatch.GetTimestamp();
        _ = Task.Run(() => RunTurnAsync(utterance, directorUtterance, finalizedAt, token), CancellationToken.None);
    }

    private async Task RunTurnAsync(
        string utterance,
        string directorUtterance,
        long finalizedAt,
        CancellationToken cancellationToken)
    {
        var turnTimer = Stopwatch.StartNew();
        AutomatonDebug.Log($"[DirectorLatency] dispatch-after-transcript={Stopwatch.GetElapsedTime(finalizedAt).TotalMilliseconds:F0}ms");

        StatusChanged?.Invoke("Thinking…");

        try
        {
            // Keep classification and the resulting Director turn in arrival order.
            // Rejected speech never crosses into the persistent Director conversation.
            await _voiceTurnGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                using var humanTurn = _director.ReserveHumanTurn();
                if (_director.VoiceFilteringEnabled)
                {
                    var filterTimer = Stopwatch.StartNew();
                    var accepted = await _director.ShouldAcceptVoiceUtteranceAsync(
                        utterance,
                        directorUtterance,
                        cancellationToken).ConfigureAwait(false);
                    AutomatonDebug.Log($"[DirectorLatency] voice-filter={filterTimer.ElapsedMilliseconds}ms, accepted={accepted}");

                    if (!accepted)
                    {
                        AutomatonDebug.Log($"[DirectorVoiceLoop] Ignored transcript: {utterance}");
                        Ignored?.Invoke(utterance);
                        return;
                    }
                }
                else
                {
                    AutomatonDebug.Log("[DirectorLatency] voice-filter=bypassed");
                }

                // The reply is spoken by OnDirectorSaid, which the conversation raises for
                // both mid-turn `say` calls and the closing reply. Deliberately not spoken
                // from the return value as well - that would say it twice.
                await _director.SendAsync(directorUtterance, cancellationToken).ConfigureAwait(false);
                AutomatonDebug.Log($"[DirectorLatency] model-turn-complete={turnTimer.ElapsedMilliseconds}ms");
            }
            finally
            {
                _voiceTurnGate.Release();
            }
        }
        catch (OperationCanceledException)
        {
            AutomatonDebug.Log("[DirectorVoiceLoop] RunTurnAsync - cancelled");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[DirectorVoiceLoop] RunTurnAsync - failed: {ex.Message}");

            // Say something rather than going silent: from the human's side an
            // unspoken failure is indistinguishable from not being heard at all.
            await SpeakAsync("Sorry, something went wrong at my end.", CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            if (IsActive)
            {
                StatusChanged?.Invoke(IsMuted ? "Microphone muted" : "Listening…");
            }
        }

        AutomatonDebug.Log($"[DirectorLatency] voice-turn-exit={turnTimer.ElapsedMilliseconds}ms");
    }

    private void OnDirectorSaid(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || !IsActive)
        {
            return;
        }

        CancellationToken token;
        lock (_lock)
        {
            token = _cts?.Token ?? CancellationToken.None;
        }

        var queuedAt = Stopwatch.GetTimestamp();
        AutomatonDebug.Log("[DirectorLatency] tts-queued");
        // Sequential inside HalfDuplexSpeaker: a `say` followed by the closing reply
        // queues rather than overlapping.
        _ = Task.Run(() => SpeakAsync(text, token, queuedAt), CancellationToken.None);
    }

    private async Task SpeakAsync(string text, CancellationToken cancellationToken, long queuedAt = 0)
    {
        var speechTimer = Stopwatch.StartNew();
        var queueDelay = queuedAt == 0 ? 0 : Stopwatch.GetElapsedTime(queuedAt).TotalMilliseconds;
        AutomatonDebug.Log($"[DirectorLatency] tts-start queueDelay={queueDelay:F0}ms, chars={text.Length}");
        StatusChanged?.Invoke("Speaking…");

        try
        {
            await _speaker.SpeakAsync(text, cancellationToken).ConfigureAwait(false);
            Said?.Invoke(text);
            AutomatonDebug.Log($"[DirectorLatency] tts-complete={speechTimer.ElapsedMilliseconds}ms");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[DirectorVoiceLoop] SpeakAsync - failed: {ex.Message}");
        }
        finally
        {
            if (IsActive)
            {
                StatusChanged?.Invoke(IsMuted ? "Microphone muted" : "Listening…");
            }
        }
    }

    /// <summary>
    /// The human talked over the Director. Nothing to do but note it - the speaker has
    /// already stopped and re-armed capture, so the interruption becomes the next turn.
    /// </summary>
    private void OnBargedIn(object? sender, EventArgs e)
    {
        AutomatonDebug.Log("[DirectorVoiceLoop] Interrupted by the human");
        StatusChanged?.Invoke(IsMuted ? "Microphone muted" : "Listening…");
    }
}
