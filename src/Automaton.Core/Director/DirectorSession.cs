using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace Automaton.Core.Director;

/// <summary>
/// The Director conversation, as a client sees it.
///
/// Sits above <see cref="DirectorSlaveClient"/> (which is only a socket) and below the
/// views. It owns the two things that make a Director client work:
///
///  · <b>Which device answers.</b> Every message is addressed to the chosen device;
///    the master routes it. Nothing here assumes the master is the Director.
///  · <b>Dictation ordering.</b> A press reserves a slot; the words are appended when
///    that slot's transcript arrives, and slots are flushed in press order. Two quick
///    presses transcribing at different speeds still assemble in the order spoken.
///
/// The composed message itself lives in the client's text box, not here. Nothing is
/// ever sent until the human asks for it.
///
/// Platform-neutral by construction, like the transport below it: the BCL, the protocol
/// types, and the two seams <see cref="IDirectorClientSettings"/> and
/// <see cref="IDirectorAudioPlayer"/>.
/// </summary>
public sealed class DirectorSession : IDisposable
{
    private readonly IDirectorTransport _client;
    private readonly IDirectorClientSettings _settings;
    private readonly IDirectorAudioPlayer _audio;

    private readonly object _stateLock = new();
    private readonly List<PendingDictation> _pending = new();

    private bool _attached;

    /// <summary>The device we last sent an attach to, so topology updates do not re-attach every time.</summary>
    private string? _attachedTargetId;

    /// <summary>Connection state for the status line.</summary>
    public event Action<DirectorConnectionState, string>? ConnectionChanged;

    /// <summary>The devices that can host a Director, master first. Never includes this client.</summary>
    public event Action<IReadOnlyList<ConnectedDeviceInfo>>? DirectorDevicesChanged;

    /// <summary>Recognised words, ready to be appended to the composed message.</summary>
    public event Action<string>? DictationAppended;

    /// <summary>Transcription failed for one press; the words are lost, so say so.</summary>
    public event Action<string>? DictationFailed;

    /// <summary>How many presses are still being transcribed.</summary>
    public event Action<int>? DictationPendingChanged;

    /// <summary>
    /// The Director learned what to call somebody, and the client holds the roster.
    /// Raised off the UI thread, like every other event here.
    /// </summary>
    public event Action<string, string>? PersonNamed;

    /// <summary>What the Director said. Already queued for playback when this fires.</summary>
    public event Action<string>? DirectorSaid;

    /// <summary>A status or worker line from the host device.</summary>
    public event Action<string, string>? DirectorEvent;

    /// <summary>The host accepted or refused us, with its reason.</summary>
    public event Action<bool, string>? AttachResult;

    public DirectorSession(IDirectorTransport client, IDirectorClientSettings settings, IDirectorAudioPlayer audio)
    {
        AutomatonDebug.LogInfo("DirectorSession: Constructor entry");

        _client = client ?? throw new ArgumentNullException(nameof(client));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _audio = audio ?? throw new ArgumentNullException(nameof(audio));

        _client.StatusChanged += OnConnectionStatusChanged;
        _client.TopologyChanged += OnTopologyChanged;
        _client.EnvelopeReceived += OnEnvelopeReceived;
        _client.BinaryReceived += OnBinaryReceived;

        AutomatonDebug.LogInfo("DirectorSession: Constructor exit");
    }

    /// <summary>The device whose Director we are talking to. Empty means the master.</summary>
    public string TargetDeviceId
    {
        get => _settings.TargetDeviceId;
        set
        {
            var previous = _settings.TargetDeviceId;

            // Compared as resolved targets, because "" and the master's own id mean the
            // same device. Comparing the raw strings made the picker's initial selection
            // look like a change and fire a second director_attach at the host we had
            // just attached to.
            if (string.Equals(NormalizeTargetId(previous), NormalizeTargetId(value), StringComparison.Ordinal))
            {
                _settings.TargetDeviceId = value ?? string.Empty;
                return;
            }

            AutomatonDebug.LogInfo($"DirectorSession.TargetDeviceId: changing from '{previous}' to '{value}'");
            _settings.TargetDeviceId = value ?? string.Empty;

            lock (_stateLock)
            {
                _attachedTargetId = value;
            }

            // Detach from the old one before attaching to the new: two hosts both
            // believing they own this client would both speak to it.
            _ = SwitchTargetAsync(previous);
        }
    }

    /// <summary>The devices advertising that they can host a Director.</summary>
    public IReadOnlyList<ConnectedDeviceInfo> DirectorDevices => FilterDirectorDevices(_client.Devices);

    public bool IsAttached
    {
        get
        {
            lock (_stateLock)
            {
                return _attached;
            }
        }
    }

    /// <summary>How many presses are waiting on a transcript.</summary>
    public int PendingDictationCount
    {
        get
        {
            lock (_stateLock)
            {
                return _pending.Count(p => !p.IsComplete);
            }
        }
    }

    /// <summary>
    /// Sends a recorded clip to be transcribed. This does not create a Director turn -
    /// the words come back and go into the composed message.
    /// </summary>
    public async Task DictateAsync(byte[] wav, int durationMs)
    {
        AutomatonDebug.LogInfo($"DirectorSession.DictateAsync: Entry - bytes={wav?.Length ?? -1}, durationMs={durationMs}");

        if (wav == null || wav.Length == 0)
        {
            AutomatonDebug.LogWarning("DirectorSession.DictateAsync: Exit - no audio");
            return;
        }

        if (!_client.IsConnected)
        {
            AutomatonDebug.LogWarning("DirectorSession.DictateAsync: Exit - not connected");
            DictationFailed?.Invoke("Not connected.");
            return;
        }

        var body = new DirectorUtteranceBody { DurationMs = durationMs };
        var envelopeId = await _client.SendBinaryAsync(
            ConnectionMessageTypes.DirectorUtterance,
            body,
            wav,
            ResolveTarget());

        if (string.IsNullOrWhiteSpace(envelopeId))
        {
            AutomatonDebug.LogError("DirectorSession.DictateAsync: Exit - the frame was not sent");
            DictationFailed?.Invoke("Could not send the recording.");
            return;
        }

        // The slot is reserved now, in press order, and filled when the reply that
        // carries this id comes back.
        lock (_stateLock)
        {
            _pending.Add(new PendingDictation { EnvelopeId = envelopeId });
        }

        DictationPendingChanged?.Invoke(PendingDictationCount);
        AutomatonDebug.LogInfo($"DirectorSession.DictateAsync: Exit - awaiting transcript for {envelopeId}");
    }

    /// <summary>
    /// Sends the composed message. The only thing that starts a Director turn.
    /// </summary>
    public async Task<bool> SendAsync(string text)
    {
        AutomatonDebug.LogInfo($"DirectorSession.SendAsync: Entry - chars={text?.Length ?? -1}");

        if (string.IsNullOrWhiteSpace(text))
        {
            AutomatonDebug.LogWarning("DirectorSession.SendAsync: Exit - nothing to send");
            return false;
        }

        if (!_client.IsConnected)
        {
            AutomatonDebug.LogWarning("DirectorSession.SendAsync: Exit - not connected");
            return false;
        }

        var sent = await _client.SendAsync(
            ConnectionMessageTypes.DirectorText,
            new DirectorTextBody { Text = text.Trim() },
            ResolveTarget());

        AutomatonDebug.LogInfo($"DirectorSession.SendAsync: Exit - sent={sent != null}");
        return sent != null;
    }

    /// <summary>
    /// Sends one still from the client's room camera.
    ///
    /// Nothing is awaited beyond the write and nothing comes back through this method. A
    /// view is an observation, not a request: the host looks at it if it can, says
    /// something through <c>director_event</c> if it has something to say, and is silent
    /// otherwise. Treating it as a request would mean a client blocking on a host that
    /// has no vision model and never will.
    /// </summary>
    /// <param name="body">The header. Carries the client's own measurements of the frame.</param>
    /// <param name="jpeg">The encoded still.</param>
    public async Task<bool> SendViewAsync(DirectorViewBody body, byte[] jpeg)
    {
        AutomatonDebug.LogInfo(
            $"DirectorSession.SendViewAsync: Entry - bytes={jpeg?.Length ?? -1}, reason={body?.Reason ?? "(null)"}");

        if (body == null)
        {
            AutomatonDebug.LogError("DirectorSession.SendViewAsync: Exit - body is null");
            return false;
        }

        if (jpeg == null || jpeg.Length == 0)
        {
            AutomatonDebug.LogError("DirectorSession.SendViewAsync: Exit - there is no image to send");
            return false;
        }

        if (!_client.IsConnected)
        {
            AutomatonDebug.LogWarning("DirectorSession.SendViewAsync: Exit - not connected");
            return false;
        }

        var sent = await _client.SendBinaryAsync(
            ConnectionMessageTypes.DirectorView,
            body,
            jpeg,
            ResolveTarget());

        AutomatonDebug.LogInfo($"DirectorSession.SendViewAsync: Exit - sent={sent != null}");
        return sent != null;
    }

    /// <summary>Announces this client to the chosen device.</summary>
    public async Task AttachAsync()
    {
        AutomatonDebug.LogInfo($"DirectorSession.AttachAsync: Entry - target={ResolveTarget() ?? "(master)"}");

        if (!_client.IsConnected)
        {
            AutomatonDebug.LogWarning("DirectorSession.AttachAsync: Exit - not connected");
            return;
        }

        await _client.SendAsync(
            ConnectionMessageTypes.DirectorAttach,
            new DirectorAttachBody { ClientName = _settings.DeviceName },
            ResolveTarget());

        AutomatonDebug.LogInfo("DirectorSession.AttachAsync: Exit");
    }

    public async Task DetachAsync(string? targetDeviceId = null)
    {
        AutomatonDebug.LogInfo("DirectorSession.DetachAsync: Entry");

        if (!_client.IsConnected)
        {
            AutomatonDebug.LogWarning("DirectorSession.DetachAsync: Exit - not connected");
            return;
        }

        await _client.SendAsync(
            ConnectionMessageTypes.DirectorDetach,
            new DirectorDetachBody { Reason = "Client left." },
            string.IsNullOrWhiteSpace(targetDeviceId) ? ResolveTarget() : targetDeviceId);

        lock (_stateLock)
        {
            _attached = false;
        }

        AutomatonDebug.LogInfo("DirectorSession.DetachAsync: Exit");
    }

    private async Task SwitchTargetAsync(string previousTargetDeviceId)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(previousTargetDeviceId))
            {
                await DetachAsync(previousTargetDeviceId);
            }

            await AttachAsync();
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"DirectorSession.SwitchTargetAsync: {ex.Message}");
        }
    }

    /// <summary>
    /// Null means "the master", which is what the master itself understands as being
    /// for it. Anything else is routed on by the master.
    /// </summary>
    private string? ResolveTarget()
    {
        var target = NormalizeTargetId(_settings.TargetDeviceId);
        return string.IsNullOrWhiteSpace(target) ? null : target;
    }

    /// <summary>
    /// Collapses the two spellings of "the master" - unset, and the master's own device
    /// id - to one, so they compare equal and address the same host.
    /// </summary>
    private string NormalizeTargetId(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return string.Empty;
        }

        return string.Equals(deviceId, _client.MasterDeviceId, StringComparison.Ordinal)
            ? string.Empty
            : deviceId;
    }

    private void OnConnectionStatusChanged(DirectorConnectionState state, string message)
    {
        if (state != DirectorConnectionState.Connected)
        {
            lock (_stateLock)
            {
                _attached = false;
                _attachedTargetId = null;
            }
        }

        // Attaching is deliberately not done here. At this point the only thing we know
        // about the target is what was persisted from a previous run, which may name a
        // device that is not on this network at all - attaching to it addresses nobody.
        // The topology that arrives moments later is what settles who to attach to.
        ConnectionChanged?.Invoke(state, message);
    }

    private void OnTopologyChanged(IReadOnlyList<ConnectedDeviceInfo> devices)
    {
        var directorDevices = FilterDirectorDevices(devices);
        AutomatonDebug.LogInfo($"DirectorSession.OnTopologyChanged: {directorDevices.Count} device(s) can host a Director");

        ReconcileTarget(directorDevices);
        DirectorDevicesChanged?.Invoke(directorDevices);
    }

    /// <summary>
    /// Points us at a device that actually exists, and attaches to it.
    ///
    /// The stored target survives restarts and can name a device from another network
    /// entirely; a device can also drop off while we are connected. Either way the
    /// choice falls back to the first device that can host a Director, and if none can,
    /// we are attached to nothing and say so rather than talking into the void.
    /// </summary>
    private void ReconcileTarget(IReadOnlyList<ConnectedDeviceInfo> directorDevices)
    {
        if (directorDevices.Count == 0)
        {
            lock (_stateLock)
            {
                _attached = false;
                _attachedTargetId = null;
            }

            AutomatonDebug.LogWarning("DirectorSession.ReconcileTarget: no device here can host a Director");
            AttachResult?.Invoke(false, "No device on this network is running a Director.");
            return;
        }

        var stored = _settings.TargetDeviceId;
        var chosen = directorDevices.FirstOrDefault(d =>
            string.Equals(d.DeviceId, stored, StringComparison.Ordinal))
            ?? directorDevices[0];

        if (!string.Equals(chosen.DeviceId, stored, StringComparison.Ordinal))
        {
            AutomatonDebug.LogInfo($"DirectorSession.ReconcileTarget: stored target '{stored}' is not here; using {chosen.DeviceName}");
            _settings.TargetDeviceId = chosen.DeviceId;
        }

        bool alreadyAttached;
        lock (_stateLock)
        {
            alreadyAttached = string.Equals(_attachedTargetId, chosen.DeviceId, StringComparison.Ordinal);
            _attachedTargetId = chosen.DeviceId;
        }

        if (alreadyAttached)
        {
            return;
        }

        _ = AttachAsync();
    }

    /// <summary>
    /// Only devices that say they can host a Director, and never this client. A
    /// capability rather than a role: a headless box with no speech stack should not be
    /// offered even though it is a perfectly good Automaton device.
    /// </summary>
    private IReadOnlyList<ConnectedDeviceInfo> FilterDirectorDevices(IReadOnlyList<ConnectedDeviceInfo>? devices)
    {
        if (devices == null || devices.Count == 0)
        {
            return [];
        }

        var myDeviceId = _settings.DeviceId;
        return devices
            .Where(device => device != null)
            .Where(device => !string.Equals(device.DeviceId, myDeviceId, StringComparison.Ordinal))
            .Where(device => device.Capabilities != null &&
                             device.Capabilities.Contains(DirectorProtocol.Capability, StringComparer.OrdinalIgnoreCase))
            .ToList();
    }

    private void OnEnvelopeReceived(ConnectionEnvelope envelope)
    {
        if (envelope == null)
        {
            return;
        }

        switch (envelope.Type)
        {
            case ConnectionMessageTypes.DirectorAttached:
                HandleAttached(envelope);
                break;

            case ConnectionMessageTypes.DirectorTranscript:
                HandleTranscript(envelope);
                break;

            case ConnectionMessageTypes.DirectorSay:
                HandleSay(envelope, null);
                break;

            case ConnectionMessageTypes.DirectorNamePerson:
            {
                var naming = ConnectionMessageSerializer.DeserializeBody<DirectorNamePersonBody>(envelope);
                if (naming != null && !string.IsNullOrWhiteSpace(naming.Id) && !string.IsNullOrWhiteSpace(naming.Name))
                {
                    AutomatonDebug.LogInfo($"DirectorSession: '{naming.Id}' is named '{naming.Name}'");
                    PersonNamed?.Invoke(naming.Id, naming.Name);
                }
                else
                {
                    AutomatonDebug.LogWarning("DirectorSession: a naming arrived with no id or no name");
                }

                break;
            }

            case ConnectionMessageTypes.DirectorEvent:
                var eventBody = ConnectionMessageSerializer.DeserializeBody<DirectorEventBody>(envelope);
                if (eventBody != null)
                {
                    DirectorEvent?.Invoke(eventBody.Kind ?? string.Empty, eventBody.Text ?? string.Empty);
                }
                break;
        }
    }

    private void OnBinaryReceived(ConnectionEnvelope envelope, byte[] payload)
    {
        if (envelope == null)
        {
            return;
        }

        if (envelope.Type != ConnectionMessageTypes.DirectorSay)
        {
            AutomatonDebug.LogWarning($"DirectorSession.OnBinaryReceived: unexpected binary type {envelope.Type}");
            return;
        }

        HandleSay(envelope, payload);
    }

    private void HandleAttached(ConnectionEnvelope envelope)
    {
        var body = ConnectionMessageSerializer.DeserializeBody<DirectorAttachedBody>(envelope);
        if (body == null)
        {
            AutomatonDebug.LogWarning("DirectorSession.HandleAttached: empty body");
            return;
        }

        lock (_stateLock)
        {
            _attached = body.Accepted;
        }

        var message = body.Message ?? string.Empty;
        if (body.Accepted && !body.CanTranscribe)
        {
            message = "Attached, but that device has no speech recognition running - dictation will fail.";
        }

        AutomatonDebug.LogInfo($"DirectorSession.HandleAttached: accepted={body.Accepted}, canSpeak={body.CanSpeak}, canTranscribe={body.CanTranscribe}");
        AttachResult?.Invoke(body.Accepted, message);
    }

    /// <summary>
    /// Fills the slot this transcript belongs to, then releases every completed slot at
    /// the front of the queue. Words never appear out of the order they were spoken.
    /// </summary>
    private void HandleTranscript(ConnectionEnvelope envelope)
    {
        var body = ConnectionMessageSerializer.DeserializeBody<DirectorTranscriptBody>(envelope);
        if (body == null)
        {
            AutomatonDebug.LogWarning("DirectorSession.HandleTranscript: empty body");
            return;
        }

        var replyTo = envelope.ReplyTo;
        List<PendingDictation> ready = new();

        lock (_stateLock)
        {
            var slot = _pending.FirstOrDefault(p => string.Equals(p.EnvelopeId, replyTo, StringComparison.Ordinal));
            if (slot == null)
            {
                // No slot: either this is a stale reply from before a reconnect, or the
                // host answered something we did not ask. Appending it would put words
                // in the wrong place, so treat the text as unowned and drop it.
                AutomatonDebug.LogWarning($"DirectorSession.HandleTranscript: no pending press matches replyTo={replyTo}");
                return;
            }

            slot.Text = body.Text ?? string.Empty;
            slot.Error = body.Error;
            slot.IsComplete = true;

            while (_pending.Count > 0 && _pending[0].IsComplete)
            {
                ready.Add(_pending[0]);
                _pending.RemoveAt(0);
            }
        }

        foreach (var slot in ready)
        {
            if (!string.IsNullOrWhiteSpace(slot.Error))
            {
                AutomatonDebug.LogError($"DirectorSession.HandleTranscript: press failed - {slot.Error}");
                DictationFailed?.Invoke(slot.Error!);
                continue;
            }

            if (string.IsNullOrWhiteSpace(slot.Text))
            {
                AutomatonDebug.LogInfo("DirectorSession.HandleTranscript: press transcribed to nothing");
                DictationFailed?.Invoke("Nothing was heard in that recording.");
                continue;
            }

            DictationAppended?.Invoke(slot.Text!.Trim());
        }

        DictationPendingChanged?.Invoke(PendingDictationCount);
    }

    private void HandleSay(ConnectionEnvelope envelope, byte[]? payload)
    {
        var body = ConnectionMessageSerializer.DeserializeBody<DirectorSayBody>(envelope);
        if (body == null)
        {
            AutomatonDebug.LogWarning("DirectorSession.HandleSay: empty body");
            return;
        }

        AutomatonDebug.LogInfo($"DirectorSession.HandleSay: chars={body.Text?.Length ?? 0}, hasAudio={body.HasAudio}, audioBytes={payload?.Length ?? 0}");

        // The text is raised whether or not the audio arrived or plays: a reply that
        // was heard but not shown is as bad as one that was shown but not heard.
        DirectorSaid?.Invoke(body.Text ?? string.Empty);

        if (payload == null || payload.Length == 0)
        {
            return;
        }

        _ = _audio.PlayAsync(payload);
    }

    public void Dispose()
    {
        AutomatonDebug.LogInfo("DirectorSession.Dispose: Entry");

        _client.StatusChanged -= OnConnectionStatusChanged;
        _client.TopologyChanged -= OnTopologyChanged;
        _client.EnvelopeReceived -= OnEnvelopeReceived;
        _client.BinaryReceived -= OnBinaryReceived;

        AutomatonDebug.LogInfo("DirectorSession.Dispose: Exit");
    }

    /// <summary>One press of the button, waiting for its words to come back.</summary>
    private sealed class PendingDictation
    {
        public required string EnvelopeId { get; init; }
        public string? Text { get; set; }
        public string? Error { get; set; }
        public bool IsComplete { get; set; }
    }
}
