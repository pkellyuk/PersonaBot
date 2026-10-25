using Automaton.Core.Models;
using Automaton.Core.Services;

namespace Automaton.Core.Director;

/// <summary>
/// A Director client's side of the VPS (XADVPS.md §3): asks the Director's host for pictures of the
/// model's own computer and its state, keeps asking while the screen is open (the host stops sending
/// after a minute's silence), and sends control actions and input. The host is the device the
/// client's Director picker points at - the one that has the VPS - never the master: with RELAY as
/// master, the master has no VPS.
///
/// Shared like DirectorSession: linked into AndroidHelper as source, so it closes over the
/// protocol files and the BCL only. Its events are raised off the UI thread.
/// </summary>
public sealed class DirectorVpsClient : IDisposable
{
    private readonly IDirectorTransport _client;
    private readonly Func<string> _targetDeviceId;
    private readonly Func<string> _clientName;
    private readonly object _gate = new();
    private Timer? _keepalive;
    private int _maxWidth;
    private bool _watching;
    private bool _sound;
    private string _watchingTarget = string.Empty;

    /// <param name="client">The connection to the master.</param>
    /// <param name="targetDeviceId">The device to ask: the Director picker's choice.</param>
    /// <param name="clientName">What this client calls itself, shown on the desk while it has control.</param>
    public DirectorVpsClient(IDirectorTransport client, Func<string> targetDeviceId, Func<string> clientName)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _targetDeviceId = targetDeviceId ?? throw new ArgumentNullException(nameof(targetDeviceId));
        _clientName = clientName ?? throw new ArgumentNullException(nameof(clientName));

        _client.EnvelopeReceived += OnEnvelopeReceived;
        _client.BinaryReceived += OnBinaryReceived;
        _client.StatusChanged += OnStatusChanged;
    }

    /// <summary>The VPS's state, on watching and on every change.</summary>
    public event Action<DirectorVpsStateBody>? StateReceived;

    /// <summary>A picture of the screen (the payload is a JPEG).</summary>
    public event Action<DirectorVpsFrameBody, byte[]>? FrameReceived;

    /// <summary>A tenth of a second of the VPS's sound (the payload is 16-bit PCM), while <see cref="Sound"/> is on.</summary>
    public event Action<DirectorVpsAudioBody, byte[]>? AudioReceived;

    /// <summary>Whether the VPS's sound is wanted with the pictures (the speaker button). Carried on every watch.</summary>
    public bool Sound
    {
        get
        {
            lock (_gate)
            {
                return _sound;
            }
        }
    }

    /// <summary>Turns the VPS's sound on or off, telling the host at once (a watch carrying the choice).</summary>
    public async Task SetSoundAsync(bool on)
    {
        AutomatonDebug.LogInfo($"DirectorVpsClient.SetSoundAsync: {on}");
        lock (_gate)
        {
            if (_sound == on)
            {
                return;
            }

            _sound = on;
        }

        await SendWatchAsync(on ? "sound on" : "sound off");
    }

    /// <summary>The state last received; null before the first.</summary>
    public DirectorVpsStateBody? State { get; private set; }

    public bool IsWatching
    {
        get
        {
            lock (_gate)
            {
                return _watching;
            }
        }
    }

    /// <summary>Starts watching (or keeps watching), with pictures no wider than <paramref name="maxWidth"/>.</summary>
    public async Task StartWatchingAsync(int maxWidth)
    {
        AutomatonDebug.LogInfo($"DirectorVpsClient.StartWatchingAsync: Entry - maxWidth={maxWidth}, target='{_targetDeviceId()}'");
        lock (_gate)
        {
            _maxWidth = Math.Max(160, maxWidth);
            _watching = true;
            _keepalive ??= new Timer(_ => _ = SendWatchAsync("keepalive"), null,
                TimeSpan.FromSeconds(DirectorVpsTimings.WatchKeepaliveSeconds),
                TimeSpan.FromSeconds(DirectorVpsTimings.WatchKeepaliveSeconds));
        }

        await SendWatchAsync("started");
        AutomatonDebug.LogInfo("DirectorVpsClient.StartWatchingAsync: Exit");
    }

    /// <summary>Stops watching - the screen closed, or the app went to the background.</summary>
    public async Task StopWatchingAsync()
    {
        AutomatonDebug.LogInfo("DirectorVpsClient.StopWatchingAsync: Entry");
        string target;
        lock (_gate)
        {
            if (!_watching)
            {
                return;
            }

            _watching = false;

            // Off until tapped each time the screen opens.
            _sound = false;
            _keepalive?.Dispose();
            _keepalive = null;
            target = _watchingTarget;
        }

        await SendSafelyAsync(DirectorVpsMessageTypes.Unwatch, new { }, target, "stop watching");
        AutomatonDebug.LogInfo("DirectorVpsClient.StopWatchingAsync: Exit");
    }

    /// <summary>take / give_back / start / stop / reset (<see cref="DirectorVpsActions"/>).</summary>
    public Task ControlAsync(string action)
    {
        AutomatonDebug.LogInfo($"DirectorVpsClient.ControlAsync: '{action}'");
        return SendSafelyAsync(DirectorVpsMessageTypes.Control, new DirectorVpsControlBody { Action = action }, Target(), action);
    }

    /// <summary>Input while this client has control; the host drops it otherwise.</summary>
    public Task SendInputAsync(DirectorVpsInputBody input)
    {
        if (input == null)
        {
            throw new ArgumentNullException(nameof(input));
        }

        return SendSafelyAsync(DirectorVpsMessageTypes.Input, input, Target(), input.Kind, quiet: true);
    }

    private string Target() => _targetDeviceId() ?? string.Empty;

    private async Task SendWatchAsync(string why)
    {
        int maxWidth;
        string target;
        bool sound;
        lock (_gate)
        {
            if (!_watching)
            {
                return;
            }

            maxWidth = _maxWidth;
            sound = _sound;
            target = Target();
            _watchingTarget = target;
        }

        if (target.Length == 0)
        {
            AutomatonDebug.LogWarning($"DirectorVpsClient.SendWatchAsync: no Director device chosen, so no VPS to watch ({why})");
            return;
        }

        var body = new DirectorVpsWatchBody { MaxWidth = maxWidth, ClientName = _clientName() ?? string.Empty, Sound = sound };
        await SendSafelyAsync(DirectorVpsMessageTypes.Watch, body, target, why, quiet: why == "keepalive");
    }

    private async Task SendSafelyAsync(string type, object body, string target, string what, bool quiet = false)
    {
        if (string.IsNullOrWhiteSpace(target))
        {
            AutomatonDebug.LogWarning($"DirectorVpsClient.SendSafelyAsync: {type} ({what}) not sent - no device to send it to");
            return;
        }

        if (!_client.IsConnected)
        {
            AutomatonDebug.LogWarning($"DirectorVpsClient.SendSafelyAsync: {type} ({what}) not sent - not connected");
            return;
        }

        try
        {
            await _client.SendAsync(type, body, target);
            if (!quiet)
            {
                AutomatonDebug.LogInfo($"DirectorVpsClient.SendSafelyAsync: {type} ({what}) sent to {target}");
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"DirectorVpsClient.SendSafelyAsync: {type} ({what}) to {target} failed: {ex.Message}");
        }
    }

    private void OnStatusChanged(DirectorConnectionState state, string message)
    {
        // A dropped and remade connection: the host forgot this client, so ask again.
        if (state == DirectorConnectionState.Connected && IsWatching)
        {
            AutomatonDebug.LogInfo("DirectorVpsClient.OnStatusChanged: reconnected while watching; asking for the VPS again");
            _ = SendWatchAsync("reconnected");
        }
    }

    private void OnEnvelopeReceived(ConnectionEnvelope envelope)
    {
        if (envelope?.Type != DirectorVpsMessageTypes.State)
        {
            return;
        }

        var state = ConnectionMessageSerializer.DeserializeBody<DirectorVpsStateBody>(envelope);
        if (state == null)
        {
            AutomatonDebug.LogWarning("DirectorVpsClient.OnEnvelopeReceived: a VPS state with no body");
            return;
        }

        var previous = State;
        State = state;
        if (previous == null || previous.State != state.State || previous.Controller != state.Controller || previous.YouHaveControl != state.YouHaveControl || state.Error.Length > 0)
        {
            AutomatonDebug.LogInfo($"DirectorVpsClient.OnEnvelopeReceived: VPS {state.State}, controller={state.Controller} '{state.ControllerName}', you={state.YouHaveControl}, model={state.ModelHasScreen}, busy='{state.Busy}', error='{state.Error}'");
        }

        StateReceived?.Invoke(state);
    }

    private void OnBinaryReceived(ConnectionEnvelope envelope, byte[] payload)
    {
        if (envelope?.Type == DirectorVpsMessageTypes.Audio)
        {
            var audio = ConnectionMessageSerializer.DeserializeBody<DirectorVpsAudioBody>(envelope);
            if (audio == null || payload == null || payload.Length == 0 || !IsWatching || !Sound)
            {
                return;
            }

            AudioReceived?.Invoke(audio, payload);
            return;
        }

        if (envelope?.Type != DirectorVpsMessageTypes.Frame)
        {
            return;
        }

        var frame = ConnectionMessageSerializer.DeserializeBody<DirectorVpsFrameBody>(envelope);
        if (frame == null || payload == null || payload.Length == 0)
        {
            AutomatonDebug.LogWarning("DirectorVpsClient.OnBinaryReceived: a VPS frame with no header or picture");
            return;
        }

        if (!IsWatching)
        {
            return;
        }

        FrameReceived?.Invoke(frame, payload);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _watching = false;
            _keepalive?.Dispose();
            _keepalive = null;
        }

        _client.EnvelopeReceived -= OnEnvelopeReceived;
        _client.BinaryReceived -= OnBinaryReceived;
        _client.StatusChanged -= OnStatusChanged;
    }
}
