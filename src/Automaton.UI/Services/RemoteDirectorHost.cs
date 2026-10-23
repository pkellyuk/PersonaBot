using System;
using System.Threading;
using System.Threading.Tasks;
using Automaton.AI.Director;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Voice;
using Automaton.UI.Services.LiveVoice;
using System.Text.Json;

namespace Automaton.UI.Services;

/// <summary>
/// Serves this device's Director to a remote client that has no speech stack of its own.
///
/// A sibling of <see cref="DirectorVoiceLoop"/> with a socket where the microphone and
/// the speaker were. The Director, its goal queue and its workers are the same ones the
/// desktop uses - a phone is another ear and mouth on the same Director, not a second
/// one.
///
/// Two paths, kept apart on purpose:
///
///  · <b>Dictation.</b> director_utterance is transcribed and handed straight back as
///    director_transcript. The Director is never involved, so a press of the button has
///    no side effects and cannot half-start a turn.
///  · <b>Sending.</b> director_text is the only thing that creates a turn. What the
///    client sends is what the human read on screen and chose to send.
/// </summary>
public sealed class RemoteDirectorHost : IDisposable
{
    private readonly IDirectorRemoteTransport _transport;
    private readonly DirectorConversationService _director;
    private readonly VoiceDirectorService _voiceDirector;
    private readonly Func<ISpeechRenderer?> _speechRenderer;
    private readonly Func<IAudioTranscriber?> _transcriber;

    private readonly object _stateLock = new();

    /// <summary>
    /// How long a remote turn may run before the client is told it is not coming.
    /// Generous, because a local model on a busy machine can be slow, but finite.
    /// </summary>
    private static readonly TimeSpan TurnTimeout = TimeSpan.FromMinutes(3);

    /// <summary>Serialises turns, mirroring DirectorVoiceLoop: a second send queues rather than interleaves.</summary>
    private readonly SemaphoreSlim _turnGate = new(1, 1);

    private string? _attachedDeviceId;
    private string _attachedClientName = string.Empty;
    private bool _subscribedToDirector;

    // Live voice on the attached client (LIVEVOICE.md §10i): a remote-mode voice loop whose
    // session's sound is the client's socket. Null when the client is not live.
    private readonly Func<LiveVoiceConfig?>? _liveVoiceConfig;
    private IRemoteLiveConversation? _liveLoop;
    private RemoteLiveVoiceAudio? _liveAudio;
    private string? _liveDeviceId;
    private string _liveDetail = string.Empty;
    private string _liveState = string.Empty;

    /// <summary>Raised when a client attaches or detaches, so a view can show it.</summary>
    public event Action<string?>? AttachedClientChanged;

    /// <summary>
    /// A client is starting live voice. One live conversation at a time: the desktop ends its
    /// own Director voice and the chat Live button when this fires.
    /// </summary>
    public event Action? LiveVoiceStarting;

    /// <param name="liveVoiceConfig">
    /// The live voice settings (servers, voice, speed) a client's live voice runs with; null
    /// means clients cannot go live here.
    /// </param>
    /// <summary>
    /// Sends one spoken turn to a chat on this device (XADVPS.md §0f): the chat, the words, where the
    /// reply's text goes as it streams, and its stop; true when the turn ran. Set by the app; null,
    /// a phone's live voice can talk only to the Director.
    /// </summary>
    public Func<string, string, Action<string>, CancellationToken, Task<bool>>? SendSpokenTurn { get; set; }

    public RemoteDirectorHost(
        IDirectorRemoteTransport transport,
        DirectorConversationService director,
        VoiceDirectorService voiceDirector,
        Func<ISpeechRenderer?> speechRenderer,
        Func<IAudioTranscriber?> transcriber,
        Func<LiveVoiceConfig?>? liveVoiceConfig = null)
    {
        AutomatonDebug.Log($"RemoteDirectorHost: Constructor entry - live voice {(liveVoiceConfig == null ? "not offered" : "offered")}");
        _liveVoiceConfig = liveVoiceConfig;

        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _director = director ?? throw new ArgumentNullException(nameof(director));
        _voiceDirector = voiceDirector ?? throw new ArgumentNullException(nameof(voiceDirector));
        _speechRenderer = speechRenderer ?? throw new ArgumentNullException(nameof(speechRenderer));
        _transcriber = transcriber ?? throw new ArgumentNullException(nameof(transcriber));

        _transport.DirectorMessageReceived += OnDirectorMessageReceived;

        AutomatonDebug.Log("RemoteDirectorHost: Constructor exit");
    }

    /// <summary>The device currently driving this Director remotely, or null.</summary>
    public string? AttachedDeviceId
    {
        get
        {
            lock (_stateLock)
            {
                return _attachedDeviceId;
            }
        }
    }

    private void OnDirectorMessageReceived(ConnectionEnvelope envelope, byte[]? payload)
    {
        if (envelope == null)
        {
            AutomatonDebug.LogWarning("RemoteDirectorHost.OnDirectorMessageReceived: envelope is null");
            return;
        }

        // Live audio and playback reports are handled here, on the socket's own thread: they
        // arrive 25 and 10 times a second, their order matters, and handling one is only a
        // conversion and a hand-off. A Task.Run each would let them overtake one another.
        if (envelope.Type == ConnectionMessageTypes.DirectorLiveAudio)
        {
            HandleLiveAudio(envelope, payload);
            return;
        }

        if (envelope.Type == ConnectionMessageTypes.DirectorLivePlayed)
        {
            HandleLivePlayed(envelope);
            return;
        }


        // The VPS's and Chat mode's messages share this transport but not this host:
        // VpsRemoteViewer and DirectorChatTreeHost answer them.
        if (envelope.Type.StartsWith(DirectorVpsMessageTypes.TypePrefix, StringComparison.Ordinal) ||
            envelope.Type.StartsWith(DirectorChatMessageTypes.TypePrefix, StringComparison.Ordinal))
        {
            return;
        }

        AutomatonDebug.Log($"RemoteDirectorHost.OnDirectorMessageReceived: type={envelope.Type}, from={envelope.SourceDeviceId}");

        // The socket's receive loop must not wait on Whisper or a model call.
        _ = Task.Run(() => HandleAsync(envelope, payload));
    }

    private async Task HandleAsync(ConnectionEnvelope envelope, byte[]? payload)
    {
        try
        {
            switch (envelope.Type)
            {
                case ConnectionMessageTypes.DirectorAttach:
                    await HandleAttachAsync(envelope);
                    break;

                case ConnectionMessageTypes.DirectorDetach:
                    HandleDetach(envelope);
                    break;

                case ConnectionMessageTypes.DirectorUtterance:
                    await HandleUtteranceAsync(envelope, payload);
                    break;

                case ConnectionMessageTypes.DirectorText:
                    await HandleTextAsync(envelope);
                    break;

                case ConnectionMessageTypes.DirectorView:
                    await HandleViewAsync(envelope, payload);
                    break;

                case ConnectionMessageTypes.DirectorLiveStart:
                    await HandleLiveStartAsync(envelope);
                    break;

                case ConnectionMessageTypes.DirectorLiveStop:
                    StopLive(envelope.SourceDeviceId, "the phone stopped live voice", tellClient: false);
                    break;

                default:
                    AutomatonDebug.LogWarning($"RemoteDirectorHost.HandleAsync: nothing handles {envelope.Type} on this side");
                    break;
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"RemoteDirectorHost.HandleAsync: {envelope.Type} failed: {ex.Message}");
        }
    }

    private async Task HandleAttachAsync(ConnectionEnvelope envelope)
    {
        AutomatonDebug.Log($"RemoteDirectorHost.HandleAttachAsync: Entry - device={envelope.SourceDeviceId}");

        if (string.IsNullOrWhiteSpace(envelope.SourceDeviceId))
        {
            AutomatonDebug.LogError("RemoteDirectorHost.HandleAttachAsync: source device id is empty");
            return;
        }

        // What the client calls itself ("Automaton Director" on a phone, the Windows Director...),
        // for live voice's status line.
        var clientName = envelope.Body.ValueKind == JsonValueKind.Object &&
                         envelope.Body.TryGetProperty("clientName", out var nameValue) &&
                         nameValue.ValueKind == JsonValueKind.String
            ? nameValue.GetString() ?? string.Empty
            : string.Empty;

        string? displaced;
        lock (_stateLock)
        {
            displaced = _attachedDeviceId;
            _attachedDeviceId = envelope.SourceDeviceId;
            _attachedClientName = clientName.Trim();
        }

        // One client at a time. A second one takes over rather than being refused: the
        // human is holding the newer device, and the older one may simply be a phone
        // left on a desk with the app still open.
        if (!string.IsNullOrWhiteSpace(displaced) &&
            !string.Equals(displaced, envelope.SourceDeviceId, StringComparison.Ordinal))
        {
            AutomatonDebug.Log($"RemoteDirectorHost.HandleAttachAsync: displacing {displaced}");
            StopLive(displaced, "another device took over the Director", tellClient: true);
            await SafeSendAsync(
                ConnectionMessageTypes.DirectorAttached,
                new DirectorAttachedBody
                {
                    Accepted = false,
                    Message = "Another device took over the Director."
                },
                displaced);
        }

        SubscribeToDirector();

        // The roster of faces lives on the client, because that is where the camera and
        // the faces are. When the Director learns a name it has to travel back down this
        // socket, so the watch is given a way to reach whoever is currently attached.
        _director.RoomWatch.NamePersonAsync = async (id, name) =>
        {
            var target = AttachedDeviceId;
            if (string.IsNullOrWhiteSpace(target))
            {
                AutomatonDebug.LogWarning("RemoteDirectorHost: a name was learned but no client is attached to hold it");
                return false;
            }

            return await SafeSendAsync(
                ConnectionMessageTypes.DirectorNamePerson,
                new DirectorNamePersonBody { Id = id, Name = name },
                target);
        };

        // The Director volunteers news while someone is listening, exactly as it does
        // for the local voice loop.
        _director.NotificationsEnabled = true;

        var renderer = _speechRenderer();
        var transcriber = _transcriber();

        await SafeSendAsync(
            ConnectionMessageTypes.DirectorAttached,
            new DirectorAttachedBody
            {
                Accepted = true,
                Message = renderer == null
                    ? "Attached. This device cannot render speech, so replies arrive as text only."
                    : "Attached.",
                DirectorActive = true,
                CanSpeak = renderer != null,
                CanTranscribe = transcriber != null
            },
            envelope.SourceDeviceId);

        AttachedClientChanged?.Invoke(envelope.SourceDeviceId);
        AutomatonDebug.Log("RemoteDirectorHost.HandleAttachAsync: Exiting - attached");
    }

    private void HandleDetach(ConnectionEnvelope envelope)
    {
        AutomatonDebug.Log($"RemoteDirectorHost.HandleDetach: Entry - device={envelope.SourceDeviceId}");

        // What the Director remembers of the room came from a camera that has just gone.
        // Keeping it would leave the Director confidently describing a room it can no
        // longer see, with nothing to correct it.
        if (string.Equals(AttachedDeviceId, envelope.SourceDeviceId, StringComparison.Ordinal))
        {
            _director.RoomWatch.Forget();
        }

        lock (_stateLock)
        {
            if (!string.Equals(_attachedDeviceId, envelope.SourceDeviceId, StringComparison.Ordinal))
            {
                AutomatonDebug.Log("RemoteDirectorHost.HandleDetach: Exiting - not the attached device");
                return;
            }

            _attachedDeviceId = null;
        }

        StopLive(envelope.SourceDeviceId, "the phone detached", tellClient: false);
        UnsubscribeFromDirector();
        _director.NotificationsEnabled = false;

        AttachedClientChanged?.Invoke(null);
        AutomatonDebug.Log("RemoteDirectorHost.HandleDetach: Exiting - detached");
    }

    /// <summary>
    /// Transcribes a clip and hands the words straight back. Deliberately does not
    /// touch the Director: dictation is not sending.
    /// </summary>
    private async Task HandleUtteranceAsync(ConnectionEnvelope envelope, byte[]? payload)
    {
        AutomatonDebug.Log($"RemoteDirectorHost.HandleUtteranceAsync: Entry - device={envelope.SourceDeviceId}, bytes={payload?.Length ?? -1}");

        if (payload == null || payload.Length == 0)
        {
            AutomatonDebug.LogWarning("RemoteDirectorHost.HandleUtteranceAsync: no audio in the frame");
            await SendTranscriptAsync(envelope, string.Empty, "The clip arrived empty.");
            return;
        }

        var transcriber = _transcriber();
        if (transcriber == null)
        {
            AutomatonDebug.LogError("RemoteDirectorHost.HandleUtteranceAsync: no transcription service on this device");
            await SendTranscriptAsync(envelope, string.Empty, "This device has no speech recognition running.");
            return;
        }

        var started = DateTime.UtcNow;
        var text = await transcriber.TranscribeWavAsync(payload, "director-utterance.wav");
        var elapsedMs = (DateTime.UtcNow - started).TotalMilliseconds;
        AutomatonDebug.Log($"[DirectorLatency] remote-transcribe={elapsedMs:F0}ms, chars={text?.Length ?? 0}");

        if (text == null)
        {
            await SendTranscriptAsync(envelope, string.Empty, "Transcription failed. Is whisper-server running?");
            return;
        }

        await SendTranscriptAsync(envelope, text, null);
        AutomatonDebug.Log("RemoteDirectorHost.HandleUtteranceAsync: Exiting");
    }

    private async Task SendTranscriptAsync(ConnectionEnvelope envelope, string text, string? error)
    {
        // replyTo carries the utterance's id so the client can drop the words into the
        // slot that press reserved, whatever order the replies come back in.
        await SafeSendAsync(
            ConnectionMessageTypes.DirectorTranscript,
            new DirectorTranscriptBody { Text = text ?? string.Empty, Error = error },
            envelope.SourceDeviceId,
            envelope.Id);
    }

    /// <summary>
    /// The composed message. This is the only path that starts a Director turn.
    /// </summary>
    private async Task HandleTextAsync(ConnectionEnvelope envelope)
    {
        AutomatonDebug.Log($"RemoteDirectorHost.HandleTextAsync: Entry - device={envelope.SourceDeviceId}");

        var body = ConnectionMessageSerializer.DeserializeBody<DirectorTextBody>(envelope);
        var text = body?.Text?.Trim();
        if (string.IsNullOrWhiteSpace(text))
        {
            AutomatonDebug.LogWarning("RemoteDirectorHost.HandleTextAsync: Exiting - empty message");
            return;
        }

        if (!string.IsNullOrWhiteSpace(body!.ChatId))
        {
            await HandleChatDirectorTextAsync(envelope, body.ChatId, text);
            return;
        }

        // Attaching normally happens first, but a client that reconnected mid-session
        // and sends straight away should be answered, not ignored.
        lock (_stateLock)
        {
            _attachedDeviceId = envelope.SourceDeviceId;
        }

        SubscribeToDirector();

        var turnTimer = System.Diagnostics.Stopwatch.StartNew();
        await _turnGate.WaitAsync();
        try
        {
            await SafeSendAsync(
                ConnectionMessageTypes.DirectorEvent,
                new DirectorEventBody { Kind = DirectorEventKinds.Status, Text = "Thinking…" },
                envelope.SourceDeviceId);

            using var humanTurn = _director.ReserveHumanTurn();

            // Bounded, because a turn that never returns is the one failure the client
            // cannot recover from on its own: with the model endpoint unreachable the
            // call does not throw, it simply never completes, and the phone sits on
            // "Thinking…" for as long as it is left open. The Director's own turns are
            // short by construction - it has nine tools and no code access, and the
            // long-running work belongs to workers - so a turn still running after
            // this has not merely been slow.
            using var deadline = new CancellationTokenSource(TurnTimeout);
            await _director.SendAsync(text, deadline.Token);
            AutomatonDebug.Log($"[DirectorLatency] remote-turn-complete={turnTimer.ElapsedMilliseconds}ms");
        }
        catch (OperationCanceledException)
        {
            AutomatonDebug.LogError($"RemoteDirectorHost.HandleTextAsync: turn timed out after {turnTimer.ElapsedMilliseconds}ms");

            // Named precisely, because "something went wrong" would send the user
            // hunting through the phone and the network for a fault that is neither.
            await SpeakToClientAsync("The Director isn't answering. Its model may be offline.");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"RemoteDirectorHost.HandleTextAsync: turn failed: {ex.Message}");

            // Say something rather than going silent: from the client's side an
            // unanswered turn is indistinguishable from a dropped connection.
            await SpeakToClientAsync("Sorry, something went wrong at my end.");
        }
        finally
        {
            _turnGate.Release();
            await SafeSendAsync(
                ConnectionMessageTypes.DirectorEvent,
                new DirectorEventBody { Kind = DirectorEventKinds.Status, Text = string.Empty },
                envelope.SourceDeviceId);
        }

        AutomatonDebug.Log("RemoteDirectorHost.HandleTextAsync: Exiting");
    }

    /// <summary>
    /// Looks at a still from the client's room camera.
    ///
    /// Deliberately outside <c>_turnGate</c>. The gate serialises conversation turns
    /// because the Director is one conversation and two overlapping turns would interleave
    /// in its history - but a view is not a turn. It never touches the Director's
    /// conversation, and holding the gate for it would mean a person waiting behind a
    /// photograph of their own living room before they could be answered.
    ///
    /// Silence is a normal outcome. A host with no vision model, an endpoint that did not
    /// answer, a room where nothing happened - all of them end here with nothing sent, and
    /// none of them are worth putting in front of the person.
    /// </summary>
    private async Task HandleViewAsync(ConnectionEnvelope envelope, byte[]? payload)
    {
        AutomatonDebug.Log(
            $"RemoteDirectorHost.HandleViewAsync: Entry - device={envelope.SourceDeviceId}, bytes={payload?.Length ?? -1}");

        if (payload == null || payload.Length == 0)
        {
            AutomatonDebug.LogWarning("RemoteDirectorHost.HandleViewAsync: Exiting - the frame arrived empty");
            return;
        }

        var body = ConnectionMessageSerializer.DeserializeBody<DirectorViewBody>(envelope);
        if (body == null)
        {
            AutomatonDebug.LogWarning("RemoteDirectorHost.HandleViewAsync: Exiting - the header could not be read");
            return;
        }

        // A view does not attach a client the way a message does. Someone else's camera
        // must not be able to take over a Director a person is talking to, and unlike
        // director_text there is no human on the other end of this to be surprised by
        // being ignored.
        var attached = AttachedDeviceId;
        if (!string.Equals(attached, envelope.SourceDeviceId, StringComparison.Ordinal))
        {
            AutomatonDebug.LogWarning(
                $"RemoteDirectorHost.HandleViewAsync: Exiting - {envelope.SourceDeviceId} is not the attached client ({attached})");
            return;
        }

        var observation = await _director.RoomWatch.ObserveAsync(payload, body);
        if (observation == null)
        {
            AutomatonDebug.Log("RemoteDirectorHost.HandleViewAsync: Exiting - the frame could not be looked at");
            return;
        }

        // Every frame the model actually saw gets a short visual echo in the spatial
        // client. It is not a room remark: it must neither fill the transcript nor
        // interrupt the person through speech.
        if (!string.IsNullOrWhiteSpace(observation.SceneCaption))
        {
            await SafeSendAsync(
                ConnectionMessageTypes.DirectorEvent,
                new DirectorEventBody { Kind = DirectorEventKinds.SceneCaption, Text = observation.SceneCaption },
                envelope.SourceDeviceId);
        }

        if (!observation.Noteworthy || string.IsNullOrWhiteSpace(observation.Comment))
        {
            // Seen, remembered, and not worth mentioning. This is the common case and it
            // is meant to be: a room watch that remarked on every frame would be unusable
            // within an hour.
            AutomatonDebug.Log(
                $"RemoteDirectorHost.HandleViewAsync: Exiting - nothing worth saying (changed={observation.Changed})");
            return;
        }

        // The transcript line always goes; the speech is the client's choice, carried on
        // the frame so the switch on its settings screen takes effect on the next snapshot.
        await SafeSendAsync(
            ConnectionMessageTypes.DirectorEvent,
            new DirectorEventBody { Kind = DirectorEventKinds.Room, Text = observation.Comment },
            envelope.SourceDeviceId);

        if (body.SpeakComments)
        {
            await SpeakToClientAsync(observation.Comment);
        }

        AutomatonDebug.Log(
            $"RemoteDirectorHost.HandleViewAsync: Exiting - remarked '{observation.Comment}', spoken={body.SpeakComments}");
    }

    private void SubscribeToDirector()
    {
        lock (_stateLock)
        {
            if (_subscribedToDirector)
            {
                return;
            }

            _subscribedToDirector = true;
        }

        AutomatonDebug.Log("RemoteDirectorHost.SubscribeToDirector: subscribing");
        _director.DirectorSaid += OnDirectorSaid;
        _voiceDirector.WorkerStatusChanged += OnWorkerStatusChanged;
    }

    private void UnsubscribeFromDirector()
    {
        lock (_stateLock)
        {
            if (!_subscribedToDirector)
            {
                return;
            }

            _subscribedToDirector = false;
        }

        AutomatonDebug.Log("RemoteDirectorHost.UnsubscribeFromDirector: unsubscribing");
        _director.DirectorSaid -= OnDirectorSaid;
        _voiceDirector.WorkerStatusChanged -= OnWorkerStatusChanged;
    }

    /// <summary>
    /// Everything the Director says goes to the attached client, both mid-turn `say`
    /// calls and the closing reply - the same event the local voice loop speaks from.
    /// </summary>
    private void OnDirectorSaid(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        if (IsLive)
        {
            // Live voice streamed it already, sentence by sentence; the loop's Said sends the
            // text for the transcript.
            AutomatonDebug.Log("RemoteDirectorHost.OnDirectorSaid: the client is live; not sending a whole clip");
            return;
        }

        _ = Task.Run(() => SpeakToClientAsync(text));
    }

    private bool IsLive
    {
        get
        {
            lock (_stateLock)
            {
                return _liveLoop != null;
            }
        }
    }

    /// <summary>
    /// The attached client starts live voice: a remote-mode voice loop over its socket. The
    /// servers can take a while; the client hears "starting" at once and the state as it goes.
    /// </summary>
    private async Task HandleLiveStartAsync(ConnectionEnvelope envelope)
    {
        var device = envelope.SourceDeviceId;
        AutomatonDebug.Log($"RemoteDirectorHost.HandleLiveStartAsync: Entry - device={device}");
        if (string.IsNullOrWhiteSpace(device))
        {
            AutomatonDebug.LogError("RemoteDirectorHost.HandleLiveStartAsync: source device id is empty");
            return;
        }

        if (_liveVoiceConfig == null)
        {
            await SafeSendAsync(ConnectionMessageTypes.DirectorLiveStarted,
                new DirectorLiveStartedBody { Accepted = false, Message = "This device does not offer live voice." }, device);
            return;
        }

        if (!string.Equals(AttachedDeviceId, device, StringComparison.Ordinal))
        {
            AutomatonDebug.LogWarning($"RemoteDirectorHost.HandleLiveStartAsync: {device} is not the attached client ({AttachedDeviceId ?? "none"})");
            await SafeSendAsync(ConnectionMessageTypes.DirectorLiveStarted,
                new DirectorLiveStartedBody { Accepted = false, Message = "Attach to the Director before going live." }, device);
            return;
        }

        var body = envelope.Body.ValueKind == System.Text.Json.JsonValueKind.Object
            ? envelope.Body.Deserialize<DirectorLiveStartBody>() ?? new DirectorLiveStartBody()
            : new DirectorLiveStartBody();
        if (body.SampleRate != DirectorLiveAudioFormats.CaptureSampleRate)
        {
            await SafeSendAsync(ConnectionMessageTypes.DirectorLiveStarted,
                new DirectorLiveStartedBody { Accepted = false, Message = $"Live audio must be {DirectorLiveAudioFormats.CaptureSampleRate} Hz, not {body.SampleRate}." }, device);
            return;
        }

        StopLive(device, "live voice restarted", tellClient: false);
        LiveVoiceStarting?.Invoke();

        var mode = string.Equals(body.Echo, DirectorLiveEcho.Platform, StringComparison.OrdinalIgnoreCase)
            ? EchoCancellationMode.Device
            : EchoCancellationMode.Off;
        string client;
        lock (_stateLock)
        {
            client = string.IsNullOrWhiteSpace(_attachedClientName) ? "the remote client" : _attachedClientName;
        }

        var name = string.IsNullOrWhiteSpace(body.Route) ? client : $"{client}, {body.Route}";
        var audio = new RemoteLiveVoiceAudio(_transport, device, name, mode);
        IRemoteLiveConversation loop;
        string? refusal = null;
        if (string.IsNullOrWhiteSpace(body.ChatId))
        {
            // The main Director, as before.
            loop = new DirectorLiveConversation(DirectorVoiceLoop.ForRemote(
                _director,
                _liveVoiceConfig,
                (config, chat) => new LiveVoiceSession(config, chat, audio: () => audio)));
        }
        else if (body.Director)
        {
            // That chat's Director: the loop, scoped to the chat while it runs.
            var scope = ChatScope.Find(body.ChatId);
            if (scope == null)
            {
                refusal = "That chat is not on this device.";
                loop = null!;
            }
            else
            {
                var directorLoop = DirectorVoiceLoop.ForRemote(
                    _director,
                    _liveVoiceConfig,
                    (config, chat) => new LiveVoiceSession(config, chat, audio: () => audio));
                directorLoop.UtteranceTransform = scope.Prefix;
                _director.SetScope(scope.Scope);
                AutomatonDebug.Log($"RemoteDirectorHost.HandleLiveStartAsync: the Director is scoped to '{scope.Name}'");
                loop = new DirectorLiveConversation(directorLoop, () => _director.SetScope(null));
            }
        }
        else
        {
            // The chat's own model.
            var send = SendSpokenTurn;
            var config = _liveVoiceConfig();
            if (send == null || config == null)
            {
                refusal = "This device cannot hold a live conversation with a chat.";
                loop = null!;
            }
            else
            {
                var chat = new RemoteChatLiveVoiceChat(body.ChatId, send);
                loop = new ChatLiveConversation(new LiveVoiceSession(config, chat, audio: () => audio), chat);
                AutomatonDebug.Log($"RemoteDirectorHost.HandleLiveStartAsync: live voice talks to chat {body.ChatId}");
            }
        }

        if (refusal != null)
        {
            AutomatonDebug.LogWarning($"RemoteDirectorHost.HandleLiveStartAsync: Exit - {refusal}");
            audio.Dispose();
            await SafeSendAsync(ConnectionMessageTypes.DirectorLiveStarted,
                new DirectorLiveStartedBody { Accepted = false, Message = refusal }, device);
            return;
        }

        lock (_stateLock)
        {
            _liveLoop = loop;
            _liveAudio = audio;
            _liveDeviceId = device;
            _liveDetail = "Starting live voice…";
        }

        loop.StatusChanged += (state, status) => OnLiveStatus(loop, state, status);
        loop.Partial += partial => OnLivePartial(loop, partial);
        loop.Heard += text => OnLiveHeard(loop, text);
        loop.Said += text => OnLiveSaid(loop, text);
        loop.Ended += reason => OnLiveEnded(loop, reason);

        await SafeSendAsync(ConnectionMessageTypes.DirectorLiveStarted,
            new DirectorLiveStartedBody { Accepted = true, Message = "Starting live voice…" }, device);
        loop.Start();
        AutomatonDebug.Log($"RemoteDirectorHost.HandleLiveStartAsync: Exit - live voice starting for {device} (echo {mode}, {name})");
    }

    /// <summary>Ends the client's live voice, if <paramref name="device"/> is the live one. Safe to call when not live.</summary>
    private void StopLive(string? device, string reason, bool tellClient)
    {
        IRemoteLiveConversation? loop;
        RemoteLiveVoiceAudio? audio;
        string? liveDevice;
        lock (_stateLock)
        {
            if (_liveLoop == null || (device != null && !string.Equals(_liveDeviceId, device, StringComparison.Ordinal)))
            {
                return;
            }

            loop = _liveLoop;
            audio = _liveAudio;
            liveDevice = _liveDeviceId;
            _liveLoop = null;
            _liveAudio = null;
            _liveDeviceId = null;
        }

        AutomatonDebug.Log($"RemoteDirectorHost.StopLive: {liveDevice} - {reason}");
        loop.Stop();
        audio?.Dispose();
        if (tellClient)
        {
            _ = SafeSendAsync(ConnectionMessageTypes.DirectorLiveStop, new DirectorLiveStopBody { Reason = reason }, liveDevice);
        }
    }

    private void HandleLiveAudio(ConnectionEnvelope envelope, byte[]? payload)
    {
        RemoteLiveVoiceAudio? audio;
        lock (_stateLock)
        {
            audio = string.Equals(_liveDeviceId, envelope.SourceDeviceId, StringComparison.Ordinal) ? _liveAudio : null;
        }

        if (audio == null)
        {
            return;
        }

        var seq = envelope.Body.ValueKind == System.Text.Json.JsonValueKind.Object &&
                  envelope.Body.TryGetProperty("seq", out var value) && value.TryGetInt64(out var number)
            ? number
            : -1;
        audio.OnAudioFrame(seq, payload);
    }

    private void HandleLivePlayed(ConnectionEnvelope envelope)
    {
        RemoteLiveVoiceAudio? audio;
        lock (_stateLock)
        {
            audio = string.Equals(_liveDeviceId, envelope.SourceDeviceId, StringComparison.Ordinal) ? _liveAudio : null;
        }

        if (audio == null || envelope.Body.ValueKind != System.Text.Json.JsonValueKind.Object)
        {
            return;
        }

        var body = envelope.Body.Deserialize<DirectorLivePlayedBody>();
        if (body != null)
        {
            audio.OnPlayed(body.Generation, body.Played);
        }
    }

    private string? LiveTarget(IRemoteLiveConversation loop)
    {
        lock (_stateLock)
        {
            return ReferenceEquals(_liveLoop, loop) ? _liveDeviceId : null;
        }
    }

    private void OnLiveStatus(IRemoteLiveConversation loop, string state, string status)
    {
        var target = LiveTarget(loop);
        if (target == null || string.IsNullOrWhiteSpace(status))
        {
            return;
        }

        lock (_stateLock)
        {
            _liveDetail = status;
            _liveState = state;
        }

        _ = SafeSendAsync(ConnectionMessageTypes.DirectorLiveState, new DirectorLiveStateBody { State = state, Detail = status }, target);
    }

    private void OnLivePartial(IRemoteLiveConversation loop, string partial)
    {
        var target = LiveTarget(loop);
        if (target == null)
        {
            return;
        }

        string detail;
        string state;
        lock (_stateLock)
        {
            detail = _liveDetail;
            state = _liveState;
        }

        _ = SafeSendAsync(ConnectionMessageTypes.DirectorLiveState,
            new DirectorLiveStateBody { State = string.IsNullOrEmpty(partial) ? state : "hearing", Detail = detail, Partial = partial }, target);
    }

    private void OnLiveHeard(IRemoteLiveConversation loop, string text)
    {
        var target = LiveTarget(loop);
        if (target != null)
        {
            _ = SafeSendAsync(ConnectionMessageTypes.DirectorLiveHeard, new DirectorLiveHeardBody { Text = text }, target);
        }
    }

    /// <summary>A reply, or a mid-turn say, already spoken over the stream: sent as text for the transcript.</summary>
    private void OnLiveSaid(IRemoteLiveConversation loop, string text)
    {
        var target = LiveTarget(loop);
        if (target != null && !string.IsNullOrWhiteSpace(text))
        {
            _ = SafeSendAsync(ConnectionMessageTypes.DirectorSay, new DirectorSayBody { Text = text, HasAudio = false }, target);
        }
    }

    private void OnLiveEnded(IRemoteLiveConversation loop, string reason)
    {
        var target = LiveTarget(loop);
        if (target == null)
        {
            return;
        }

        AutomatonDebug.LogWarning($"RemoteDirectorHost.OnLiveEnded: {reason}");
        StopLive(target, reason, tellClient: true);
    }


    private void OnWorkerStatusChanged(string goalId, string status)
    {
        if (string.IsNullOrWhiteSpace(status))
        {
            return;
        }

        _ = SafeSendAsync(
            ConnectionMessageTypes.DirectorEvent,
            new DirectorEventBody { Kind = DirectorEventKinds.Worker, Text = status },
            AttachedDeviceId);
    }

    /// <summary>
    /// A typed message for a chat's Director (XADVPS.md §0f), as the desktop composer's Director
    /// toggle sends one: the Director scoped to that chat for the turn, its reply sent back as text
    /// only - a typed message's reply is not spoken.
    /// </summary>
    private async Task HandleChatDirectorTextAsync(ConnectionEnvelope envelope, string chatId, string text)
    {
        AutomatonDebug.Log($"RemoteDirectorHost.HandleChatDirectorTextAsync: Entry - chat={chatId}, {text.Length} chars");
        var device = envelope.SourceDeviceId;
        var scope = ChatScope.Find(chatId);
        if (scope == null)
        {
            AutomatonDebug.LogWarning($"RemoteDirectorHost.HandleChatDirectorTextAsync: Exit - chat {chatId} is not on this device");
            await SafeSendAsync(ConnectionMessageTypes.DirectorSay, new DirectorSayBody { Text = "That chat is not on this device.", HasAudio = false }, device);
            return;
        }

        var turnTimer = System.Diagnostics.Stopwatch.StartNew();
        await _turnGate.WaitAsync();
        try
        {
            await SafeSendAsync(ConnectionMessageTypes.DirectorEvent, new DirectorEventBody { Kind = DirectorEventKinds.Status, Text = "Thinking…" }, device);
            using var deadline = new CancellationTokenSource(TurnTimeout);
            var reply = await _director.SendScopedAsync(scope.Prefix(text), scope.Scope, announceReply: false, deadline.Token);
            AutomatonDebug.Log($"RemoteDirectorHost.HandleChatDirectorTextAsync: replied in {turnTimer.ElapsedMilliseconds}ms, {reply?.Length ?? 0} chars");
            await SafeSendAsync(ConnectionMessageTypes.DirectorSay, new DirectorSayBody { Text = string.IsNullOrWhiteSpace(reply) ? "(no reply)" : reply, HasAudio = false }, device);
        }
        catch (OperationCanceledException)
        {
            AutomatonDebug.LogError($"RemoteDirectorHost.HandleChatDirectorTextAsync: timed out after {turnTimer.ElapsedMilliseconds}ms");
            await SafeSendAsync(ConnectionMessageTypes.DirectorSay, new DirectorSayBody { Text = "The Director isn't answering. Its model may be offline.", HasAudio = false }, device);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"RemoteDirectorHost.HandleChatDirectorTextAsync: failed: {ex.Message}");
            await SafeSendAsync(ConnectionMessageTypes.DirectorSay, new DirectorSayBody { Text = $"The Director could not answer: {ex.Message}", HasAudio = false }, device);
        }
        finally
        {
            _turnGate.Release();
            await SafeSendAsync(ConnectionMessageTypes.DirectorEvent, new DirectorEventBody { Kind = DirectorEventKinds.Status, Text = string.Empty }, device);
        }

        AutomatonDebug.Log("RemoteDirectorHost.HandleChatDirectorTextAsync: Exit");
    }

    /// <summary>
    /// A chat on this device as its Director sees it: the scope the desktop composer's Director toggle
    /// uses (the chat's session key, thread, project and folder), and the line put before what is said.
    /// </summary>
    private sealed class ChatScope
    {
        public required DirectorConversationScope Scope { get; init; }

        public required string Name { get; init; }

        public required string ProjectName { get; init; }

        /// <summary>What is said, with the chat it is about put first - as the desktop's chat Director does.</summary>
        public string Prefix(string utterance) =>
            $"[Chat scope: {Name}; project: {ProjectName}; working folder: {Scope.WorkingDirectory}]\n\n{utterance}";

        public static ChatScope? Find(string chatId)
        {
            if (string.IsNullOrWhiteSpace(chatId))
            {
                return null;
            }

            try
            {
                var row = ConfigDatabase.Instance.Query(@"
                        SELECT t.Id, t.Name, t.ProjectId, p.Name AS ProjectName, p.Path
                        FROM Threads t
                        LEFT JOIN Projects p ON p.Id = t.ProjectId
                        WHERE t.Id = @Id OR t.StateFilePath = @Id
                        LIMIT 1",
                        new Microsoft.Data.Sqlite.SqliteParameter("@Id", chatId))
                    .FirstOrDefault();
                if (row?["Id"] is not string threadId)
                {
                    AutomatonDebug.LogWarning($"RemoteDirectorHost.ChatScope.Find: no chat {chatId}");
                    return null;
                }

                var projectId = row["ProjectId"] as string;
                return new ChatScope
                {
                    Scope = new DirectorConversationScope(
                        $"project:{projectId}:thread:{threadId}",
                        threadId,
                        projectId,
                        row["Path"] as string ?? string.Empty),
                    Name = row["Name"] as string ?? "a chat",
                    ProjectName = row["ProjectName"] as string ?? "(none)"
                };
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"RemoteDirectorHost.ChatScope.Find: {chatId} could not be looked up: {ex.Message}");
                return null;
            }
        }
    }

    private async Task SpeakToClientAsync(string text)
    {
        var target = AttachedDeviceId;
        if (string.IsNullOrWhiteSpace(target))
        {
            AutomatonDebug.Log("RemoteDirectorHost.SpeakToClientAsync: nobody attached, nothing to send");
            return;
        }

        await SpeakAsync(text, target, ConnectionMessageTypes.DirectorSay, null);
    }


    /// <summary>Renders <paramref name="text"/> in the Director's voice and sends it to <paramref name="target"/> as <paramref name="type"/>.</summary>
    private async Task SpeakAsync(string text, string target, string type, string? replyTo)
    {
        AutomatonDebug.Log($"RemoteDirectorHost.SpeakAsync: Entry - {type} to {target}, chars={text.Length}");

        var renderer = _speechRenderer();
        RenderedSpeech? rendered = null;

        if (renderer == null)
        {
            AutomatonDebug.LogWarning("RemoteDirectorHost.SpeakAsync: no speech renderer, sending text only");
        }
        else
        {
            try
            {
                var renderTimer = System.Diagnostics.Stopwatch.StartNew();
                rendered = await renderer.RenderAsync(text);
                AutomatonDebug.Log($"[DirectorLatency] remote-render={renderTimer.ElapsedMilliseconds}ms, wavBytes={rendered?.Wav.Length ?? 0}");
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"RemoteDirectorHost.SpeakAsync: render failed: {ex.Message}");
            }
        }

        // The text rides along either way, so a client that cannot play the audio - or
        // never received any - still shows what was said.
        var body = new DirectorSayBody
        {
            Text = text,
            HasAudio = rendered != null,
            SampleRate = rendered?.SampleRate ?? DirectorAudioFormats.SampleRate,
            Channels = rendered?.Channels ?? DirectorAudioFormats.Channels,
            Bits = rendered?.BitsPerSample ?? DirectorAudioFormats.BitsPerSample
        };

        try
        {
            if (rendered == null)
            {
                await _transport.SendAsync(type, body, target, replyTo);
            }
            else
            {
                await _transport.SendBinaryAsync(type, body, rendered.Wav, target, replyTo);
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"RemoteDirectorHost.SpeakAsync: send failed: {ex.Message}");
        }

        AutomatonDebug.Log("RemoteDirectorHost.SpeakAsync: Exiting");
    }

    /// <summary>
    /// Sends, swallowing failure. Returns whether it actually went.
    ///
    /// Most callers here are fire-and-forget - a status event nobody waits on - and for
    /// those the result is rightly ignored. It is returned because naming a person is not
    /// one of those: the human is told "I will remember that", and saying so when the
    /// message never left would be a small lie.
    /// </summary>
    private async Task<bool> SafeSendAsync(string type, object body, string? targetDeviceId, string? replyTo = null)
    {
        if (string.IsNullOrWhiteSpace(targetDeviceId))
        {
            AutomatonDebug.Log($"RemoteDirectorHost.SafeSendAsync: no target for {type}, skipping");
            return false;
        }

        try
        {
            await _transport.SendAsync(type, body, targetDeviceId, replyTo);
            return true;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"RemoteDirectorHost.SafeSendAsync: {type} to {targetDeviceId} failed: {ex.Message}");
            return false;
        }
    }

    public void Dispose()
    {
        AutomatonDebug.Log("RemoteDirectorHost.Dispose: Entry");

        _transport.DirectorMessageReceived -= OnDirectorMessageReceived;
        StopLive(null, "the Director host is closing", tellClient: true);
        UnsubscribeFromDirector();

        AutomatonDebug.Log("RemoteDirectorHost.Dispose: Exit");
    }
}
