using System;
using System.Threading;
using System.Threading.Tasks;
using Automaton.AI.Director;
using Automaton.Core.Models;
using Automaton.Core.Services;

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
    private bool _subscribedToDirector;

    /// <summary>Raised when a client attaches or detaches, so a view can show it.</summary>
    public event Action<string?>? AttachedClientChanged;

    public RemoteDirectorHost(
        IDirectorRemoteTransport transport,
        DirectorConversationService director,
        VoiceDirectorService voiceDirector,
        Func<ISpeechRenderer?> speechRenderer,
        Func<IAudioTranscriber?> transcriber)
    {
        AutomatonDebug.Log("RemoteDirectorHost: Constructor entry");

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

        string? displaced;
        lock (_stateLock)
        {
            displaced = _attachedDeviceId;
            _attachedDeviceId = envelope.SourceDeviceId;
        }

        // One client at a time. A second one takes over rather than being refused: the
        // human is holding the newer device, and the older one may simply be a phone
        // left on a desk with the app still open.
        if (!string.IsNullOrWhiteSpace(displaced) &&
            !string.Equals(displaced, envelope.SourceDeviceId, StringComparison.Ordinal))
        {
            AutomatonDebug.Log($"RemoteDirectorHost.HandleAttachAsync: displacing {displaced}");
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

        _ = Task.Run(() => SpeakToClientAsync(text));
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

    private async Task SpeakToClientAsync(string text)
    {
        var target = AttachedDeviceId;
        if (string.IsNullOrWhiteSpace(target))
        {
            AutomatonDebug.Log("RemoteDirectorHost.SpeakToClientAsync: nobody attached, nothing to send");
            return;
        }

        AutomatonDebug.Log($"RemoteDirectorHost.SpeakToClientAsync: Entry - chars={text.Length}");

        var renderer = _speechRenderer();
        RenderedSpeech? rendered = null;

        if (renderer == null)
        {
            AutomatonDebug.LogWarning("RemoteDirectorHost.SpeakToClientAsync: no speech renderer, sending text only");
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
                AutomatonDebug.LogError($"RemoteDirectorHost.SpeakToClientAsync: render failed: {ex.Message}");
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
                await _transport.SendAsync(ConnectionMessageTypes.DirectorSay, body, target);
            }
            else
            {
                await _transport.SendBinaryAsync(ConnectionMessageTypes.DirectorSay, body, rendered.Wav, target);
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"RemoteDirectorHost.SpeakToClientAsync: send failed: {ex.Message}");
        }

        AutomatonDebug.Log("RemoteDirectorHost.SpeakToClientAsync: Exiting");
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
        UnsubscribeFromDirector();

        AutomatonDebug.Log("RemoteDirectorHost.Dispose: Exit");
    }
}
