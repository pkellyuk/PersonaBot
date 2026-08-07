using System;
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

    private MicrophoneLease? _lease;
    private CancellationTokenSource? _cts;

    /// <summary>Raised when the loop starts or stops, so a view can show the state.</summary>
    public event Action<bool>? ActiveChanged;

    /// <summary>What the human was heard to say, once a turn is complete.</summary>
    public event Action<string>? Heard;

    /// <summary>What the Director said back. Already spoken by the time this fires.</summary>
    public event Action<string>? Said;

    /// <summary>Short status for a view: "Listening…", "Thinking…", "Speaking…".</summary>
    public event Action<string>? StatusChanged;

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
        StatusChanged?.Invoke("Listening…");

        AutomatonDebug.Log("DirectorVoiceLoop.Start: Exit - listening");
    }

    /// <summary>
    /// Stops listening and hands the microphone back. Idempotent.
    /// </summary>
    public void Stop()
    {
        AutomatonDebug.Log("DirectorVoiceLoop.Stop: Entry");

        MicrophoneLease? lease;
        CancellationTokenSource? cts;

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
            _heard.Clear();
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

        lock (_lock)
        {
            if (_heard.Length > 0)
            {
                _heard.Append(' ');
            }

            _heard.Append(text.Trim());
        }

        AutomatonDebug.Log($"[DirectorVoiceLoop] Heard fragment: {text}");
    }

    /// <summary>
    /// The speaker has stopped and everything is transcribed - that is a complete turn.
    /// </summary>
    private void OnSpeechEnded(object? sender, EventArgs e)
    {
        string utterance;
        CancellationToken token;

        lock (_lock)
        {
            if (_lease == null)
            {
                return;
            }

            utterance = _heard.ToString().Trim();
            _heard.Clear();
            token = _cts?.Token ?? CancellationToken.None;
        }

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
        _ = Task.Run(() => RunTurnAsync(utterance, token), CancellationToken.None);
    }

    private async Task RunTurnAsync(string utterance, CancellationToken cancellationToken)
    {
        AutomatonDebug.Log("[DirectorVoiceLoop] RunTurnAsync - entry");

        StatusChanged?.Invoke("Thinking…");

        try
        {
            // The reply is spoken by OnDirectorSaid, which the conversation raises for
            // both mid-turn `say` calls and the closing reply. Deliberately not spoken
            // from the return value as well - that would say it twice.
            await _director.SendAsync(utterance, cancellationToken).ConfigureAwait(false);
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
                StatusChanged?.Invoke("Listening…");
            }
        }

        AutomatonDebug.Log("[DirectorVoiceLoop] RunTurnAsync - exit");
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

        // Sequential inside HalfDuplexSpeaker: a `say` followed by the closing reply
        // queues rather than overlapping.
        _ = Task.Run(() => SpeakAsync(text, token), CancellationToken.None);
    }

    private async Task SpeakAsync(string text, CancellationToken cancellationToken)
    {
        StatusChanged?.Invoke("Speaking…");

        try
        {
            await _speaker.SpeakAsync(text, cancellationToken).ConfigureAwait(false);
            Said?.Invoke(text);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[DirectorVoiceLoop] SpeakAsync - failed: {ex.Message}");
        }
        finally
        {
            if (IsActive)
            {
                StatusChanged?.Invoke("Listening…");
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
        StatusChanged?.Invoke("Listening…");
    }
}
