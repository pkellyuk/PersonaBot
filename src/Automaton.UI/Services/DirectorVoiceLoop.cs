using System;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Automaton.AI.Director;
using Automaton.Core.Services;
using Automaton.Core.Voice;
using Automaton.UI.Services.LiveVoice;

namespace Automaton.UI.Services;

/// <summary>
/// The spoken conversation with the Director: microphone in, speech out.
///
/// Lives in the UI project because that is where the STT and TTS implementations are,
/// but it holds no view state and knows nothing about the chat. It is a pipe between
/// two things that already exist - the capture device (via
/// <see cref="MicrophoneArbiter"/>) and the Director conversation.
///
/// It runs one of two ways:
/// <list type="bullet">
/// <item><b>Live voice</b> (LIVEVOICE.md §9 phase 7, the default): a <see cref="LiveVoiceSession"/>
/// with echo cancellation, Smart Turn and streaming speech-to-text. The Director's reply is
/// spoken as it streams, and talking over it stops the turn - the cooperative stop.</item>
/// <item><b>Half-duplex</b>: Whisper through the microphone lease, and the
/// <see cref="HalfDuplexSpeaker"/> closing the microphone while it talks. Used when live voice
/// is switched off for the Director, or its servers cannot start. There the turn boundary is
/// <c>SpeechEndedAfterSilence</c>, which the Whisper pipeline raises only once every captured
/// utterance has been transcribed and delivered.</item>
/// </list>
/// Both share the voice filter, the chat-scope wrapper, mute, and the events a view shows.
/// </summary>
public sealed class DirectorVoiceLoop
{
    private readonly DirectorConversationService _director;
    // Null for a remote loop, which has no microphone or speakers here.
    private readonly HalfDuplexSpeaker? _speaker;
    private readonly MicrophoneArbiter? _arbiter;

    // A phone's live voice (LIVEVOICE.md §10i): the session's audio is the phone's socket, there
    // is no half-duplex to fall back to, no microphone to take, and the phone's host - not this
    // loop - decides when the Director may volunteer news.
    private readonly bool _remote;
    private bool _active;
    private readonly Func<LiveVoiceConfig?>? _liveVoiceConfig;

    private readonly object _lock = new();
    private readonly StringBuilder _heard = new();
    private readonly SemaphoreSlim _voiceTurnGate = new(1, 1);

    private MicrophoneLease? _lease;

    /// <summary>A remote loop's live voice could not start, or failed, and the loop has stopped. Says why.</summary>
    public event Action<string>? RemoteEnded;
    private CancellationTokenSource? _cts;
    private bool _isMuted;
    private bool _halfDuplexRunning;
    private LiveVoiceSession? _live;
    private int _directorRepliesRunning;

    // Cancelled by a barge-in: every live turn heard before it is dropped, wherever it had got
    // to (the voice filter, waiting for the Director, or generating).
    private CancellationTokenSource _liveTurnsCts = new();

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

    /// <summary>
    /// What the Director said back. Half-duplex: already spoken by the time this fires. Live:
    /// raised when the reply is complete, having been spoken as it streamed.
    /// </summary>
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

    /// <summary>
    /// Builds the live session. Null (the default) makes one that listens to the microphone; a
    /// harness supplies one fed recorded speech (<see cref="LiveVoiceSession.InjectAudio"/>).
    /// </summary>
    public Func<LiveVoiceConfig, ILiveVoiceChat, LiveVoiceSession>? SessionFactory { get; set; }

    /// <param name="liveVoiceConfig">
    /// Reads the live voice settings when the loop starts; null, or a config with
    /// <see cref="LiveVoiceConfig.DirectorUsesLiveVoice"/> off, means half-duplex.
    /// </param>
    public DirectorVoiceLoop(
        DirectorConversationService director,
        HalfDuplexSpeaker speaker,
        MicrophoneArbiter arbiter,
        Func<LiveVoiceConfig?>? liveVoiceConfig = null)
    {
        AutomatonDebug.Log("DirectorVoiceLoop: Constructor entry");

        _director = director ?? throw new ArgumentNullException(nameof(director));
        _speaker = speaker ?? throw new ArgumentNullException(nameof(speaker));
        _arbiter = arbiter ?? throw new ArgumentNullException(nameof(arbiter));
        _liveVoiceConfig = liveVoiceConfig;

        AutomatonDebug.Log($"DirectorVoiceLoop: Constructor exit - live voice {(liveVoiceConfig == null ? "not offered" : "offered")}");
    }

    private DirectorVoiceLoop(DirectorConversationService director, Func<LiveVoiceConfig?> liveVoiceConfig, Func<LiveVoiceConfig, ILiveVoiceChat, LiveVoiceSession> sessionFactory)
    {
        _director = director ?? throw new ArgumentNullException(nameof(director));
        _liveVoiceConfig = liveVoiceConfig ?? throw new ArgumentNullException(nameof(liveVoiceConfig));
        SessionFactory = sessionFactory ?? throw new ArgumentNullException(nameof(sessionFactory));
        _remote = true;
    }

    /// <summary>
    /// A loop for a phone's live voice: the Director side of the conversation - the voice filter,
    /// the chat scope, the note of what was heard, barge-in, reply streaming - exactly as the
    /// desktop's own, over a session whose audio is the phone (<paramref name="sessionFactory"/>).
    /// </summary>
    public static DirectorVoiceLoop ForRemote(
        DirectorConversationService director,
        Func<LiveVoiceConfig?> liveVoiceConfig,
        Func<LiveVoiceConfig, ILiveVoiceChat, LiveVoiceSession> sessionFactory)
    {
        AutomatonDebug.Log("DirectorVoiceLoop.ForRemote: a loop for a phone's live voice");
        return new DirectorVoiceLoop(director, liveVoiceConfig, sessionFactory);
    }

    /// <summary>True for a phone's loop (<see cref="ForRemote"/>).</summary>
    public bool IsRemote => _remote;

    public bool IsActive
    {
        get
        {
            lock (_lock)
            {
                return _active;
            }
        }
    }

    /// <summary>True while the conversation runs on live voice rather than the half-duplex loop.</summary>
    public bool IsLive
    {
        get
        {
            lock (_lock)
            {
                return _live != null;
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
                return _active && _isMuted;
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
    /// Speaks <paramref name="text"/> through live voice, queued behind whatever the Director is
    /// saying - how chat summaries are heard while the Director listens live. False when live
    /// voice is not running, so the caller uses its own speaker.
    /// </summary>
    public bool TrySpeakLive(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        LiveVoiceSession? live;
        lock (_lock)
        {
            live = _live;
        }

        if (live == null)
        {
            return false;
        }

        AutomatonDebug.Log($"[DirectorVoiceLoop] TrySpeakLive: {text.Length} chars through live voice");
        live.SpeakUnprompted(text);
        return true;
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

        CancellationToken token;
        lock (_lock)
        {
            if (_active)
            {
                AutomatonDebug.Log("DirectorVoiceLoop.Start: Exit - already active");
                return;
            }

            _active = true;
            _cts = new CancellationTokenSource();
            token = _cts.Token;
            _lease = _remote ? null : _arbiter!.Preempt(MicrophoneOwner.Director);
            _heard.Clear();
            _isMuted = false;
        }

        ActiveChanged?.Invoke(true);
        RecognitionBufferChanged?.Invoke(string.Empty);

        // A phone has only live voice: the desktop's "Director on live voice" switch is about this
        // PC's microphone, not the phone's.
        var config = _remote ? ReadRemoteConfig() : ReadLiveVoiceConfig();
        if (config == null)
        {
            StartHalfDuplex("live voice is off for the Director");
            AutomatonDebug.Log("DirectorVoiceLoop.Start: Exit - half-duplex");
            return;
        }

        // The servers can take a while to come up: the lease is held (nothing else takes the
        // microphone meanwhile) and the rest happens in the background.
        StatusChanged?.Invoke("Starting live voice…");
        _ = Task.Run(() => StartLiveAsync(config, token), CancellationToken.None);
        AutomatonDebug.Log("DirectorVoiceLoop.Start: Exit - live voice starting");
    }

    private LiveVoiceConfig ReadRemoteConfig()
    {
        try
        {
            return _liveVoiceConfig?.Invoke() ?? new LiveVoiceConfig();
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[DirectorVoiceLoop] ReadRemoteConfig: could not read the settings, using the defaults - {ex.Message}");
            return new LiveVoiceConfig();
        }
    }

    private LiveVoiceConfig? ReadLiveVoiceConfig()
    {
        try
        {
            var config = _liveVoiceConfig?.Invoke();
            if (config == null || !config.DirectorUsesLiveVoice)
            {
                AutomatonDebug.Log($"[DirectorVoiceLoop] ReadLiveVoiceConfig: half-duplex (config {(config == null ? "missing" : "has the Director off live voice")})");
                return null;
            }

            return config;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[DirectorVoiceLoop] ReadLiveVoiceConfig: could not read the settings, using half-duplex - {ex.Message}");
            return null;
        }
    }

    /// <summary>The Whisper loop: capture through the lease, speech through the half-duplex speaker.</summary>
    private void StartHalfDuplex(string why)
    {
        AutomatonDebug.Log($"[DirectorVoiceLoop] StartHalfDuplex: Entry - {why}");

        if (_remote)
        {
            AutomatonDebug.LogWarning($"[DirectorVoiceLoop] StartHalfDuplex: a phone's loop has no half-duplex ({why}); stopping");
            RemoteEnded?.Invoke(why);
            Stop();
            return;
        }

        MicrophoneLease? lease;
        bool muted;
        lock (_lock)
        {
            lease = _lease;
            if (lease == null || _halfDuplexRunning)
            {
                AutomatonDebug.Log("[DirectorVoiceLoop] StartHalfDuplex: Exit - stopped meanwhile, or already running");
                return;
            }

            _halfDuplexRunning = true;
            muted = _isMuted;
        }

        ApplyChosenMicrophone(lease);
        lease.TextRecognized += OnTextRecognized;
        lease.SpeechEndedAfterSilence += OnSpeechEnded;

        // Everything the Director says goes out through the half-duplex speaker, which
        // closes the microphone for the duration. Without that it would hear itself
        // and answer its own status reports.
        _director.DirectorSaid += OnDirectorSaid;
        _speaker!.BargedIn += OnBargedIn;

        // Only now is there anyone to hear it, so let the Director volunteer news about
        // workers finishing and getting stuck.
        _director.NotificationsEnabled = true;

        if (!muted)
        {
            lease.Start();
        }

        StatusChanged?.Invoke(muted ? "Microphone muted" : "Listening…");
        AutomatonDebug.Log("[DirectorVoiceLoop] StartHalfDuplex: Exit - listening");
    }

    /// <summary>
    /// The half-duplex loop records through the Whisper service, whose devices are WaveIn ones
    /// with ids of their own; the microphone chosen on the Director page (a Windows endpoint id)
    /// is matched to one of them by name. Nothing chosen, or no match, leaves the service's own
    /// device alone.
    /// </summary>
    private void ApplyChosenMicrophone(MicrophoneLease lease)
    {
        string? chosenId;
        try
        {
            chosenId = _liveVoiceConfig?.Invoke()?.MicrophoneId;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"[DirectorVoiceLoop] ApplyChosenMicrophone: could not read the settings - {ex.Message}");
            return;
        }

        var name = AudioDevices.NameOf(chosenId);
        if (name == null)
        {
            AutomatonDebug.Log("[DirectorVoiceLoop] ApplyChosenMicrophone: no microphone chosen (or it is gone); keeping the recogniser's own");
            return;
        }

        // WaveIn names are cut to 31 characters, so either may contain the other.
        var match = lease.AvailableDevices.FirstOrDefault(device =>
            !string.IsNullOrWhiteSpace(device.Name) &&
            (name.Contains(device.Name, StringComparison.OrdinalIgnoreCase) || device.Name.Contains(name, StringComparison.OrdinalIgnoreCase)));
        if (match == null)
        {
            AutomatonDebug.LogWarning($"[DirectorVoiceLoop] ApplyChosenMicrophone: '{name}' is not among the recogniser's {lease.AvailableDevices.Count} device(s); keeping its own");
            return;
        }

        lease.SelectedDeviceId = match.Id;
        AutomatonDebug.Log($"[DirectorVoiceLoop] ApplyChosenMicrophone: '{name}' -> recogniser device '{match.Name}' ({match.Id})");
    }

    private async Task StartLiveAsync(LiveVoiceConfig config, CancellationToken token)
    {
        AutomatonDebug.Log("[DirectorVoiceLoop] StartLiveAsync: Entry");
        var chat = new DirectorLiveChat(this);
        var live = SessionFactory?.Invoke(config, chat) ?? new LiveVoiceSession(config, chat);
        live.StateChanged += (state, detail) => OnLiveStateChanged(live, state, detail);
        live.Transcript += text => OnLiveTranscript(live, text);
        live.Failed += reason => _ = Task.Run(() => OnLiveFailedAsync(live, reason), CancellationToken.None);

        try
        {
            await live.StartAsync(token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await live.DisposeAsync().ConfigureAwait(false);
            if (token.IsCancellationRequested)
            {
                AutomatonDebug.Log("[DirectorVoiceLoop] StartLiveAsync: Exit - stopped while starting");
                return;
            }

            AutomatonDebug.LogWarning($"[DirectorVoiceLoop] StartLiveAsync: live voice could not start ({ex.GetType().Name}: {ex.Message}); falling back to half-duplex");
            StartHalfDuplex($"live voice could not start: {ex.Message}");
            if (!_remote)
            {
                StatusChanged?.Invoke($"Live voice could not start ({ex.Message}) - using the ordinary voice loop");
            }
            return;
        }

        bool keep;
        lock (_lock)
        {
            keep = _active && !token.IsCancellationRequested;
            if (keep)
            {
                _live = live;
                live.Muted = _isMuted;
            }
        }

        if (!keep)
        {
            AutomatonDebug.Log("[DirectorVoiceLoop] StartLiveAsync: Exit - stopped while starting; closing the session");
            await live.DisposeAsync().ConfigureAwait(false);
            return;
        }

        _director.ReplyStarted += OnLiveReplyStarted;
        _director.ReplyDelta += OnLiveReplyDelta;
        _director.ReplyEnded += OnLiveReplyEnded;
        _director.SaidMidTurn += OnLiveSaidMidTurn;
        _director.DirectorSaid += OnLiveDirectorSaid;
        if (!_remote)
        {
            _director.NotificationsEnabled = true;
        }

        AutomatonDebug.Log("[DirectorVoiceLoop] StartLiveAsync: Exit - live");
    }

    /// <summary>Detaches the live session from the Director. Returns it (to dispose), or null if none was running.</summary>
    private LiveVoiceSession? DetachLive()
    {
        LiveVoiceSession? live;
        lock (_lock)
        {
            live = _live;
            _live = null;
        }

        if (live == null)
        {
            return null;
        }

        _director.ReplyStarted -= OnLiveReplyStarted;
        _director.ReplyDelta -= OnLiveReplyDelta;
        _director.ReplyEnded -= OnLiveReplyEnded;
        _director.SaidMidTurn -= OnLiveSaidMidTurn;
        _director.DirectorSaid -= OnLiveDirectorSaid;
        Interlocked.Exchange(ref _directorRepliesRunning, 0);
        return live;
    }

    /// <summary>The microphone or speakers failed mid-session: carry on half-duplex rather than go deaf.</summary>
    private async Task OnLiveFailedAsync(LiveVoiceSession live, string reason)
    {
        AutomatonDebug.LogWarning($"[DirectorVoiceLoop] OnLiveFailedAsync: {reason}");
        lock (_lock)
        {
            if (!ReferenceEquals(_live, live))
            {
                AutomatonDebug.Log("[DirectorVoiceLoop] OnLiveFailedAsync: not the running session; ignored");
                return;
            }
        }

        DetachLive();
        await live.DisposeAsync().ConfigureAwait(false);
        StartHalfDuplex($"live voice failed: {reason}");
        if (!_remote)
        {
            StatusChanged?.Invoke($"Live voice stopped ({reason}) - using the ordinary voice loop");
        }
    }

    private void OnLiveStateChanged(LiveVoiceSession live, LiveVoiceState state, string detail)
    {
        if (state == LiveVoiceState.Off || state == LiveVoiceState.Starting)
        {
            // Starting is shown by Start; Off comes from disposal, after Stop has cleared the status.
            return;
        }

        StatusChanged?.Invoke(state == LiveVoiceState.Listening && IsMuted ? "Microphone muted" : detail);
    }

    private void OnLiveTranscript(LiveVoiceSession live, string text)
    {
        lock (_lock)
        {
            if (!ReferenceEquals(_live, live))
            {
                return;
            }

            // Kept in step with what is on screen, so an edit-and-send starts from it.
            _heard.Clear();
            _heard.Append(text);
        }

        RecognitionBufferChanged?.Invoke(text);
    }

    private void OnLiveReplyStarted(bool humanAsked)
    {
        Interlocked.Increment(ref _directorRepliesRunning);
        AutomatonDebug.Log($"[DirectorVoiceLoop] Live: the Director's reply started (human asked={humanAsked})");
        CurrentLive()?.ExpectReply();
    }

    private void OnLiveReplyDelta(string delta)
    {
        CurrentLive()?.OnReplyText(delta);
    }

    private void OnLiveReplyEnded()
    {
        Interlocked.Decrement(ref _directorRepliesRunning);
        AutomatonDebug.Log("[DirectorVoiceLoop] Live: the Director's reply ended");
        CurrentLive()?.OnReplyFinished();
    }

    /// <summary>
    /// A <c>say</c> call mid-turn. Its words are not in the streamed reply, so they are spoken
    /// here, set apart by paragraph breaks so the chunker never joins them to a half sentence.
    /// </summary>
    private void OnLiveSaidMidTurn(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        AutomatonDebug.Log($"[DirectorVoiceLoop] Live: say mid-turn ({text.Length} chars)");
        CurrentLive()?.OnReplyText($"\n\n{text.Trim()}\n\n");
    }

    /// <summary>Live voice already spoke it as it streamed: this only records it.</summary>
    private void OnLiveDirectorSaid(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || !IsActive)
        {
            return;
        }

        Said?.Invoke(text);
    }

    private LiveVoiceSession? CurrentLive()
    {
        lock (_lock)
        {
            return _live;
        }
    }

    /// <summary>
    /// Stops or resumes only microphone capture. The Director conversation,
    /// notifications, queued speech, and summary output remain active.
    /// </summary>
    public void ToggleMute()
    {
        MicrophoneLease? lease;
        LiveVoiceSession? live;
        bool halfDuplex;
        bool muted;
        string finalizedText;

        lock (_lock)
        {
            if (!_active)
            {
                AutomatonDebug.Log("DirectorVoiceLoop.ToggleMute: ignored - session is not active");
                return;
            }

            lease = _lease;
            live = _live;
            halfDuplex = _halfDuplexRunning;
            _isMuted = !_isMuted;
            muted = _isMuted;
            finalizedText = _heard.ToString().Trim();
            _heard.Clear();
        }

        if (live != null)
        {
            live.Muted = muted;
        }
        else if (halfDuplex && lease != null)
        {
            if (muted)
            {
                lease.Stop();
            }
            else
            {
                lease.Start();
            }
        }

        // While live voice is still starting neither applies yet; both read _isMuted when they begin.
        MutedChanged?.Invoke(muted);
        if (!string.IsNullOrWhiteSpace(finalizedText))
        {
            RecognitionFinalized?.Invoke(finalizedText);
        }
        RecognitionBufferChanged?.Invoke(string.Empty);
        StatusChanged?.Invoke(muted ? "Microphone muted" : "Listening…");
        AutomatonDebug.Log($"DirectorVoiceLoop.ToggleMute: muted={muted}, live={live != null}, halfDuplex={halfDuplex}");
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
        bool halfDuplex;

        bool wasMuted;
        lock (_lock)
        {
            if (!_active)
            {
                AutomatonDebug.Log("DirectorVoiceLoop.Stop: Exit - not active");
                return;
            }

            _active = false;
            lease = _lease;
            cts = _cts;
            _lease = null;
            _cts = null;
            finalizedText = _heard.ToString().Trim();
            _heard.Clear();
            wasMuted = _isMuted;
            _isMuted = false;
            halfDuplex = _halfDuplexRunning;
            _halfDuplexRunning = false;
        }

        if (!_remote)
        {
            _director.NotificationsEnabled = false;
        }

        if (halfDuplex && lease != null)
        {
            _director.DirectorSaid -= OnDirectorSaid;
            _speaker!.BargedIn -= OnBargedIn;
            lease.TextRecognized -= OnTextRecognized;
            lease.SpeechEndedAfterSilence -= OnSpeechEnded;

            // Cut off anything mid-sentence: the human has switched the Director off and
            // should not be talked at afterwards.
            _speaker.Stop();
        }

        // Live voice: closing the session silences it at once. A turn still generating is
        // stopped too - nobody is left to hear it.
        var live = DetachLive();
        if (live != null)
        {
            StopLiveTurns();
            _ = Task.Run(async () =>
            {
                try
                {
                    await live.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    AutomatonDebug.LogError($"DirectorVoiceLoop.Stop: closing live voice failed - {ex.Message}");
                }
            }, CancellationToken.None);
        }

        lease?.Stop();
        lease?.Release();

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

        AutomatonDebug.Log($"DirectorVoiceLoop.Stop: Exit - was {(live != null ? "live" : halfDuplex ? "half-duplex" : "still starting")}");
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
        LiveVoiceSession? live;

        lock (_lock)
        {
            if (!_active || _isMuted)
            {
                return;
            }

            utterance = _heard.ToString().Trim();
            _heard.Clear();
            token = _cts?.Token ?? CancellationToken.None;
            live = _live;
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
        _ = Task.Run(() => RunTurnAsync(utterance, directorUtterance, finalizedAt, live, token), CancellationToken.None);
    }

    /// <summary>
    /// A turn heard by live voice. Returns at once: the session's worker waits on this, and must
    /// go straight back to listening so the human can talk over the reply.
    /// </summary>
    private Task DispatchLiveTurn(string text, string? heardBeforeInterruption)
    {
        string utterance = text?.Trim() ?? string.Empty;
        CancellationToken token;
        CancellationToken turnsToken;
        LiveVoiceSession? live;

        lock (_lock)
        {
            if (!_active || _live == null)
            {
                AutomatonDebug.Log("[DirectorVoiceLoop] DispatchLiveTurn: live voice is no longer running; dropped");
                return Task.CompletedTask;
            }

            // The partial transcript mirrored into the buffer is superseded by this final text.
            _heard.Clear();
            token = _cts?.Token ?? CancellationToken.None;
            live = _live;
            turnsToken = _liveTurnsCts.Token;
        }

        RecognitionBufferChanged?.Invoke(string.Empty);
        RecognitionFinalized?.Invoke(utterance);
        if (string.IsNullOrWhiteSpace(utterance))
        {
            AutomatonDebug.Log("[DirectorVoiceLoop] DispatchLiveTurn: nothing said");
            live.OnReplyFinished();
            return Task.CompletedTask;
        }

        AutomatonDebug.Log($"[DirectorVoiceLoop] Live turn complete: {utterance} (interrupted after hearing '{heardBeforeInterruption ?? string.Empty}')");
        Heard?.Invoke(utterance);

        // The chat-scope wrapper first, then the note of what was heard before the interruption,
        // so the Director reads the note before anything else.
        var directorUtterance = LiveVoiceSession.WithInterruptionNote(
            UtteranceTransform?.Invoke(utterance) ?? utterance,
            heardBeforeInterruption);
        var finalizedAt = Stopwatch.GetTimestamp();
        _ = Task.Run(async () =>
        {
            using var turnCts = CancellationTokenSource.CreateLinkedTokenSource(token, turnsToken);
            await RunTurnAsync(utterance, directorUtterance, finalizedAt, live, turnCts.Token).ConfigureAwait(false);
        }, CancellationToken.None);
        return Task.CompletedTask;
    }

    /// <summary>The human talked over the Director: drop the live turns heard so far, and stop the one generating.</summary>
    private void StopLiveTurns()
    {
        CancellationTokenSource stale;
        lock (_lock)
        {
            stale = _liveTurnsCts;
            _liveTurnsCts = new CancellationTokenSource();
        }

        stale.Cancel();
        stale.Dispose();
        _director.CancelCurrentTurn();
        AutomatonDebug.Log("[DirectorVoiceLoop] StopLiveTurns: earlier live turns dropped, the running turn stopped");
    }

    private async Task RunTurnAsync(
        string utterance,
        string directorUtterance,
        long finalizedAt,
        LiveVoiceSession? live,
        CancellationToken cancellationToken)
    {
        var turnTimer = Stopwatch.StartNew();
        AutomatonDebug.Log($"[DirectorLatency] dispatch-after-transcript={Stopwatch.GetElapsedTime(finalizedAt).TotalMilliseconds:F0}ms, live={live != null}");

        // Live voice shows its own states (Thinking, Speaking) from what it sees.
        if (live == null)
        {
            StatusChanged?.Invoke("Thinking…");
        }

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
                        NoReplyComing(live, "the voice filter ignored it");
                        return;
                    }
                }
                else
                {
                    AutomatonDebug.Log("[DirectorLatency] voice-filter=bypassed");
                }

                // Half-duplex: the reply is spoken by OnDirectorSaid, which the conversation
                // raises for both mid-turn `say` calls and the closing reply - deliberately not
                // from the return value as well, which would say it twice. Live: the reply is
                // spoken as it streams, through the Reply* events.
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
            // Live voice: the human talked over it (the session has already moved on), or the loop stopped.
            AutomatonDebug.Log("[DirectorVoiceLoop] RunTurnAsync - cancelled");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[DirectorVoiceLoop] RunTurnAsync - failed: {ex.Message}");

            // Say something rather than going silent: from the human's side an
            // unspoken failure is indistinguishable from not being heard at all.
            const string apology = "Sorry, something went wrong at my end.";
            if (live != null)
            {
                NoReplyComing(live, "the turn failed");
                live.SpeakUnprompted(apology);
            }
            else
            {
                await SpeakAsync(apology, CancellationToken.None).ConfigureAwait(false);
            }
        }
        finally
        {
            if (live == null && IsActive)
            {
                StatusChanged?.Invoke(IsMuted ? "Microphone muted" : "Listening…");
            }
        }

        AutomatonDebug.Log($"[DirectorLatency] voice-turn-exit={turnTimer.ElapsedMilliseconds}ms");
    }

    /// <summary>
    /// Live voice is waiting for a reply to this turn that will never come. Unless one of the
    /// Director's replies (a notification) is streaming - that one ends the wait when it ends.
    /// </summary>
    private void NoReplyComing(LiveVoiceSession? live, string why)
    {
        if (live == null)
        {
            return;
        }

        if (Volatile.Read(ref _directorRepliesRunning) > 0)
        {
            AutomatonDebug.Log($"[DirectorVoiceLoop] NoReplyComing ({why}): a Director reply is streaming; it ends the wait");
            return;
        }

        AutomatonDebug.Log($"[DirectorVoiceLoop] NoReplyComing ({why}): live voice back to listening");
        live.OnReplyFinished();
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
            if (_speaker == null)
            {
                AutomatonDebug.LogWarning("[DirectorVoiceLoop] SpeakAsync: a phone's loop has no speaker here; not spoken");
                return;
            }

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

    /// <summary>
    /// The Director as live voice sees it (LIVEVOICE.md §5): a heard turn goes through the voice
    /// filter to the Director; a barge-in stops its turn - the cooperative stop, and a
    /// notification turn as much as the human's; it is replying while any turn generates.
    /// </summary>
    private sealed class DirectorLiveChat : ILiveVoiceChat
    {
        private readonly DirectorVoiceLoop _owner;

        public DirectorLiveChat(DirectorVoiceLoop owner)
        {
            _owner = owner ?? throw new ArgumentNullException(nameof(owner));
        }

        public bool IsReplying => _owner._director.IsTurnRunning;

        public Task SendUserTurnAsync(string text, string? heardBeforeInterruption) =>
            _owner.DispatchLiveTurn(text, heardBeforeInterruption);

        public void StopReply()
        {
            AutomatonDebug.Log("[DirectorVoiceLoop] Live: barge-in stops the Director's turn");
            _owner.StopLiveTurns();
        }
    }
}
