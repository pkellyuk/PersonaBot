using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using Automaton.Core.Models;

namespace Automaton.Core.Services.ComputerUse.VirtualBox;

/// <summary>
/// The VPS for Director clients - Operator's phone (XADVPS.md §3). Answers director_vps_* messages
/// on every Director transport this device has (master and slave), whether or not its Director is
/// running: pictures of the screen, its state, and - while the client has control - its mouse and
/// keyboard, all through the same pieces the desktop's Computer pane uses (VpsScreenWatcher,
/// VpsHandover, VpsOperatorConsole).
///
/// Pictures go as JPEG scaled to the client's width, only when the screen changed, and never
/// queued: a client still receiving the last one skips the next. A client is dropped after a
/// minute's silence, and one in control gives it back after two, so the model is never left locked
/// out by a phone in a pocket. A client whose watch asks for sound is sent the VPS's sound too, in
/// tenths of a second (VpsAudioStream), while it watches.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class VpsRemoteViewer : IDisposable
{
    /// <summary>The demand name this viewer uses on the shared screen watcher.</summary>
    private const string Demand = "director clients";

    // Four pictures a second to watch, ten while driving. Taking one costs about 10 ms now it is
    // raw pixels, and only a changed screen is sent, so a still one costs the phone nothing.
    private static readonly TimeSpan WatchingInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan ControllingInterval = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(10);
    private const long JpegQuality = 60;

    private sealed class Client
    {
        public required string DeviceId { get; init; }
        public required IDirectorRemoteTransport Transport { get; set; }
        public string Name { get; set; } = string.Empty;
        public int MaxWidth { get; set; } = VirtualBoxVps.ScreenWidth;
        public bool Watching { get; set; }
        public DateTime LastHeardUtc { get; set; } = DateTime.UtcNow;
        public string? LastSentHash { get; set; }
        public int Sending;
        public long Seq;
        public string Error { get; set; } = string.Empty;

        /// <summary>Its watch asks for sound (the speaker button is on).</summary>
        public bool Listening { get; set; }

        public int SendingAudio;
    }

    private readonly VirtualBoxVps _vps;
    private readonly VpsHandover _handover;
    private readonly VpsScreenWatcher _watcher;
    private readonly VpsAudioStream _audio;
    private readonly ComputerUseSession _session;
    private readonly object _gate = new();
    private readonly Dictionary<string, Client> _clients = new(StringComparer.Ordinal);
    private readonly List<IDirectorRemoteTransport> _transports = new();
    private readonly Timer _sweep;
    private VpsScreenFrame? _lastFrame;
    private string? _lastFrameHash;
    private string _busy = string.Empty;
    private bool _disposed;

    public VpsRemoteViewer(VirtualBoxVps vps, VpsHandover handover, VpsScreenWatcher watcher, VpsAudioStream audio, ComputerUseSession session)
    {
        _vps = vps ?? throw new ArgumentNullException(nameof(vps));
        _handover = handover ?? throw new ArgumentNullException(nameof(handover));
        _watcher = watcher ?? throw new ArgumentNullException(nameof(watcher));
        _audio = audio ?? throw new ArgumentNullException(nameof(audio));
        _session = session ?? throw new ArgumentNullException(nameof(session));

        _watcher.FrameCaptured += OnFrameCaptured;
        _audio.ChunkReady += OnAudioChunk;
        _watcher.StateChanged += (_, _) => BroadcastState("the VPS's state changed");
        _handover.HolderChanged += (_, _) =>
        {
            UpdateDemand();
            BroadcastState("control changed hands");
        };
        ComputerUseViewFeed.SessionStarted += OnSessionChanged;
        ComputerUseViewFeed.SessionEnded += OnSessionChanged;
        _sweep = new Timer(_ => Sweep(), null, SweepInterval, SweepInterval);

        AutomatonDebug.Log($"[VPSREMOTE] VpsRemoteViewer: ready for '{_vps.Name}'");
    }

    /// <summary>Listens on one more Director transport (the desktop has one as master, one as slave).</summary>
    public void AddTransport(IDirectorRemoteTransport transport)
    {
        if (transport == null)
        {
            throw new ArgumentNullException(nameof(transport));
        }

        lock (_gate)
        {
            if (_transports.Contains(transport))
            {
                return;
            }

            _transports.Add(transport);
        }

        transport.DirectorMessageReceived += (envelope, _) => OnMessage(transport, envelope);
        _watcher.Start();
        AutomatonDebug.Log($"[VPSREMOTE] VpsRemoteViewer.AddTransport: listening on {transport.GetType().Name}");
    }

    private void OnSessionChanged(object? sender, ComputerUseSessionEventArgs e)
    {
        if (e.OnVps)
        {
            BroadcastState(e.Reason.Length == 0 ? "the model's session changed" : $"the model's session: {e.Reason}");
        }
    }

    private void OnMessage(IDirectorRemoteTransport transport, ConnectionEnvelope envelope)
    {
        if (envelope == null || !envelope.Type.StartsWith(DirectorVpsMessageTypes.TypePrefix, StringComparison.Ordinal))
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(envelope.SourceDeviceId))
        {
            AutomatonDebug.LogWarning($"[VPSREMOTE] VpsRemoteViewer.OnMessage: {envelope.Type} with no source device; dropped");
            return;
        }

        // Input arrives many times a second and its order matters: handled here, on the socket's
        // thread, as the console only queues it. Everything else may wait on VirtualBox.
        if (envelope.Type == DirectorVpsMessageTypes.Input)
        {
            HandleInput(transport, envelope);
            return;
        }

        AutomatonDebug.Log($"[VPSREMOTE] VpsRemoteViewer.OnMessage: {envelope.Type} from {envelope.SourceDeviceId}");
        _ = Task.Run(() => HandleAsync(transport, envelope));
    }

    private async Task HandleAsync(IDirectorRemoteTransport transport, ConnectionEnvelope envelope)
    {
        try
        {
            switch (envelope.Type)
            {
                case DirectorVpsMessageTypes.Watch:
                    await HandleWatchAsync(transport, envelope);
                    break;
                case DirectorVpsMessageTypes.Unwatch:
                    HandleUnwatch(envelope.SourceDeviceId);
                    break;
                case DirectorVpsMessageTypes.Control:
                    await HandleControlAsync(transport, envelope);
                    break;
                default:
                    AutomatonDebug.LogWarning($"[VPSREMOTE] VpsRemoteViewer.HandleAsync: nothing handles {envelope.Type}");
                    break;
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[VPSREMOTE] VpsRemoteViewer.HandleAsync: {envelope.Type} from {envelope.SourceDeviceId} failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private async Task HandleWatchAsync(IDirectorRemoteTransport transport, ConnectionEnvelope envelope)
    {
        var body = Read<DirectorVpsWatchBody>(envelope) ?? new DirectorVpsWatchBody();
        bool isNew;
        Client client;
        lock (_gate)
        {
            isNew = !_clients.TryGetValue(envelope.SourceDeviceId, out var existing) || !existing.Watching;
            client = Touch(transport, envelope.SourceDeviceId);
            client.Watching = true;
            if (client.Listening != body.Sound)
            {
                AutomatonDebug.Log($"[VPSREMOTE] VpsRemoteViewer.HandleWatchAsync: '{client.Name}' turned its sound {(body.Sound ? "on" : "off")}");
            }

            client.Listening = body.Sound;
            client.MaxWidth = Math.Clamp(body.MaxWidth <= 0 ? VirtualBoxVps.ScreenWidth : body.MaxWidth, 160, VirtualBoxVps.ScreenWidth);
            if (!string.IsNullOrWhiteSpace(body.ClientName))
            {
                client.Name = body.ClientName.Trim();
            }

            if (isNew)
            {
                // A new watcher gets the next picture whatever it shows.
                client.LastSentHash = null;
            }
        }

        if (isNew)
        {
            AutomatonDebug.Log($"[VPSREMOTE] VpsRemoteViewer.HandleWatchAsync: '{client.Name}' ({client.DeviceId}) is watching, pictures up to {client.MaxWidth} wide");
        }

        UpdateDemand();
        await SendStateAsync(client, isNew ? "started watching" : "keepalive");

        // Something to look at straight away rather than after the next change.
        var frame = _lastFrame;
        if (isNew && frame != null)
        {
            await SendFrameAsync(client, frame, _lastFrameHash);
        }
    }

    private void HandleUnwatch(string deviceId)
    {
        lock (_gate)
        {
            if (_clients.TryGetValue(deviceId, out var client))
            {
                client.Watching = false;
                client.Listening = false;
                client.LastHeardUtc = DateTime.UtcNow;
            }
        }

        AutomatonDebug.Log($"[VPSREMOTE] VpsRemoteViewer.HandleUnwatch: {deviceId} stopped watching");
        UpdateDemand();
    }

    private async Task HandleControlAsync(IDirectorRemoteTransport transport, ConnectionEnvelope envelope)
    {
        var action = (Read<DirectorVpsControlBody>(envelope)?.Action ?? string.Empty).Trim().ToLowerInvariant();
        Client client;
        lock (_gate)
        {
            client = Touch(transport, envelope.SourceDeviceId);
        }

        AutomatonDebug.Log($"[VPSREMOTE] VpsRemoteViewer.HandleControlAsync: '{client.Name}' asks to {action}");
        if (!_vps.IsOffered)
        {
            await FailAsync(client, "The VPS is switched off in Automaton's settings on this computer.");
            return;
        }

        switch (action)
        {
            case DirectorVpsActions.Take:
                await RunAsync(client, "Taking control…", () => _handover.TakeControl(CancellationToken.None, client.DeviceId, client.Name.Length == 0 ? "a phone" : client.Name));
                break;
            case DirectorVpsActions.GiveBack:
                if (!_vps.OperatorHasControl)
                {
                    await SendStateAsync(client, "nothing to give back");
                    break;
                }

                await RunAsync(client, "Giving it back…", _handover.GiveBack);
                break;
            case DirectorVpsActions.Start:
                await RunAsync(client, "Starting the VPS…", () => _vps.EnsureRunning());
                break;
            case DirectorVpsActions.Stop:
                await RunAsync(client, "Shutting the VPS down…", () =>
                {
                    ReleaseForShutdown($"'{client.Name}' stopped the VPS");
                    _vps.Stop(force: false);
                });
                break;
            case DirectorVpsActions.Reset:
                await RunAsync(client, "Resetting the VPS to clean…", () =>
                {
                    ReleaseForShutdown($"'{client.Name}' reset the VPS");
                    _vps.RestoreSnapshot(VirtualBoxVps.CleanSnapshotName);
                });
                break;
            default:
                await FailAsync(client, $"Unknown action '{action}'.");
                break;
        }
    }

    /// <summary>As the pane does before Stop and Reset: Operator's control released quietly, the model's session ended.</summary>
    private void ReleaseForShutdown(string why)
    {
        _handover.ReleaseQuietly(why);
        if (_session.IsActive && _session.IsOnVps)
        {
            AutomatonDebug.Log($"[VPSREMOTE] VpsRemoteViewer.ReleaseForShutdown: ending the model's VPS session - {why}");
            _session.End(why);
        }
    }

    private async Task RunAsync(Client client, string busy, Action action)
    {
        lock (_gate)
        {
            if (_busy.Length > 0)
            {
                AutomatonDebug.Log($"[VPSREMOTE] VpsRemoteViewer.RunAsync: already busy with '{_busy}', '{busy}' refused");
                client.Error = $"Busy: {_busy}";
            }
            else
            {
                _busy = busy;
                client.Error = string.Empty;
            }
        }

        if (client.Error.Length > 0)
        {
            await SendStateAsync(client, "busy");
            return;
        }

        BroadcastState(busy);
        try
        {
            await Task.Run(action);
            AutomatonDebug.Log($"[VPSREMOTE] VpsRemoteViewer.RunAsync: '{busy}' done for '{client.Name}'");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[VPSREMOTE] VpsRemoteViewer.RunAsync: '{busy}' failed for '{client.Name}': {ex.Message}");
            client.Error = ex.Message;
        }
        finally
        {
            lock (_gate)
            {
                _busy = string.Empty;
            }

            UpdateDemand();
            BroadcastState("an action finished");
            client.Error = string.Empty;
        }
    }

    private async Task FailAsync(Client client, string error)
    {
        AutomatonDebug.Log($"[VPSREMOTE] VpsRemoteViewer.FailAsync: '{client.Name}': {error}");
        client.Error = error;
        await SendStateAsync(client, "refused");
        client.Error = string.Empty;
    }

    private void HandleInput(IDirectorRemoteTransport transport, ConnectionEnvelope envelope)
    {
        Client client;
        lock (_gate)
        {
            client = Touch(transport, envelope.SourceDeviceId);
        }

        var console = _vps.OperatorConsole;
        if (!string.Equals(_handover.HolderDeviceId, client.DeviceId, StringComparison.Ordinal) || console == null)
        {
            // Probably a gesture that crossed the desk taking control back; the state puts the phone right.
            AutomatonDebug.Log($"[VPSREMOTE] VpsRemoteViewer.HandleInput: '{client.Name}' does not have control; input dropped");
            _ = SendStateAsync(client, "input without control");
            return;
        }

        var input = Read<DirectorVpsInputBody>(envelope);
        if (input == null)
        {
            return;
        }

        var x = Math.Clamp(input.X, 0, VirtualBoxVps.ScreenWidth - 1);
        var y = Math.Clamp(input.Y, 0, VirtualBoxVps.ScreenHeight - 1);
        switch (input.Kind)
        {
            case DirectorVpsInputKinds.Pointer:
                console.Pointer(x, y, input.Buttons & 7);
                break;
            case DirectorVpsInputKinds.Wheel:
                console.Wheel(x, y, input.Buttons & 7, input.Notches);
                break;
            case DirectorVpsInputKinds.Text:
                foreach (var character in input.Text ?? string.Empty)
                {
                    if (!char.IsControl(character))
                    {
                        console.Type(character);
                    }
                }

                break;
            case DirectorVpsInputKinds.Keys:
                console.Keys(input.Keys ?? string.Empty);
                break;
            default:
                AutomatonDebug.LogWarning($"[VPSREMOTE] VpsRemoteViewer.HandleInput: unknown kind '{input.Kind}' from '{client.Name}'");
                break;
        }
    }

    /// <summary>The client for a device, made on first contact, and marked as just heard from. Call holding the gate.</summary>
    private Client Touch(IDirectorRemoteTransport transport, string deviceId)
    {
        if (!_clients.TryGetValue(deviceId, out var client))
        {
            client = new Client { DeviceId = deviceId, Transport = transport };
            _clients[deviceId] = client;
        }

        client.Transport = transport;
        client.LastHeardUtc = DateTime.UtcNow;
        return client;
    }

    /// <summary>
    /// Asks the shared watcher for pictures while any client watches - often while one of them
    /// drives - and the sound stream for sound while any watching client wants it.
    /// </summary>
    private void UpdateDemand()
    {
        bool anyWatching;
        bool watcherInControl;
        bool anyListening;
        lock (_gate)
        {
            anyWatching = _clients.Values.Any(c => c.Watching);
            anyListening = _clients.Values.Any(c => c.Watching && c.Listening);
            var holder = _handover.HolderDeviceId;
            watcherInControl = holder != null && _clients.TryGetValue(holder, out var c) && c.Watching;
        }

        _watcher.SetDemand(Demand, anyWatching ? watcherInControl ? ControllingInterval : WatchingInterval : null);
        _audio.SetListening(Demand, anyListening);
    }

    private void OnAudioChunk(object? sender, VpsAudioChunk chunk)
    {
        List<Client> due;
        lock (_gate)
        {
            due = _clients.Values.Where(c => c.Watching && c.Listening).ToList();
        }

        foreach (var client in due)
        {
            _ = SendAudioAsync(client, chunk);
        }
    }

    private async Task SendAudioAsync(Client client, VpsAudioChunk chunk)
    {
        // Never queue: a client still taking the last tenth of a second misses this one. A click
        // in the sound beats a delay that only grows.
        if (Interlocked.Exchange(ref client.SendingAudio, 1) == 1)
        {
            return;
        }

        try
        {
            var body = new DirectorVpsAudioBody { Seq = chunk.Seq, SampleRate = chunk.SampleRate, Channels = chunk.Channels };
            await client.Transport.SendBinaryAsync(DirectorVpsMessageTypes.Audio, body, chunk.Pcm, client.DeviceId);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"[VPSREMOTE] VpsRemoteViewer.SendAudioAsync: to '{client.Name}' failed: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref client.SendingAudio, 0);
        }
    }

    /// <summary>Drops silent watchers, and gives control back from a client that has gone quiet.</summary>
    private void Sweep()
    {
        if (_disposed)
        {
            return;
        }

        var now = DateTime.UtcNow;
        var dropped = new List<string>();
        Client? silentHolder = null;
        lock (_gate)
        {
            foreach (var client in _clients.Values)
            {
                var quiet = now - client.LastHeardUtc;
                if (client.Watching && quiet > TimeSpan.FromSeconds(DirectorVpsTimings.WatchTimeoutSeconds))
                {
                    client.Watching = false;
                    client.Listening = false;
                    dropped.Add($"'{client.Name}' ({client.DeviceId}), quiet {quiet.TotalSeconds:0}s");
                }

                if (string.Equals(_handover.HolderDeviceId, client.DeviceId, StringComparison.Ordinal) &&
                    quiet > TimeSpan.FromSeconds(DirectorVpsTimings.ControlTimeoutSeconds))
                {
                    silentHolder = client;
                }
            }
        }

        foreach (var line in dropped)
        {
            AutomatonDebug.Log($"[VPSREMOTE] VpsRemoteViewer.Sweep: stopped sending to {line}");
        }

        if (dropped.Count > 0)
        {
            UpdateDemand();
        }

        if (silentHolder != null)
        {
            AutomatonDebug.LogWarning($"[VPSREMOTE] VpsRemoteViewer.Sweep: '{silentHolder.Name}' has had control and been silent for over {DirectorVpsTimings.ControlTimeoutSeconds}s; giving the VPS back to the model");
            try
            {
                _handover.GiveBack();
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"[VPSREMOTE] VpsRemoteViewer.Sweep: giving back failed: {ex.Message}");
            }
        }
    }

    private void OnFrameCaptured(object? sender, VpsScreenFrame frame)
    {
        // The same screen hashes the same; only a changed one is sent.
        var hash = frame.Hash;
        _lastFrame = frame;
        _lastFrameHash = hash;

        List<Client> due;
        lock (_gate)
        {
            due = _clients.Values.Where(c => c.Watching && c.LastSentHash != hash).ToList();
        }

        foreach (var client in due)
        {
            _ = SendFrameAsync(client, frame, hash);
        }
    }

    private async Task SendFrameAsync(Client client, VpsScreenFrame frame, string? hash)
    {
        // Never queue: a client still taking the last picture misses this one.
        if (Interlocked.Exchange(ref client.Sending, 1) == 1)
        {
            return;
        }

        try
        {
            var (jpeg, width, height) = Encode(frame, client.MaxWidth);
            var body = new DirectorVpsFrameBody
            {
                Seq = Interlocked.Increment(ref client.Seq),
                Width = width,
                Height = height,
                ScreenWidth = frame.Width,
                ScreenHeight = frame.Height
            };

            await client.Transport.SendBinaryAsync(DirectorVpsMessageTypes.Frame, body, jpeg, client.DeviceId);
            client.LastSentHash = hash;
            if (body.Seq == 1 || body.Seq % 100 == 0)
            {
                AutomatonDebug.Log($"[VPSREMOTE] VpsRemoteViewer.SendFrameAsync: frame {body.Seq} to '{client.Name}', {width}x{height}, {jpeg.Length / 1024} KB");
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"[VPSREMOTE] VpsRemoteViewer.SendFrameAsync: to '{client.Name}' failed: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref client.Sending, 0);
        }
    }

    /// <summary>The raw pixels as a JPEG no wider than <paramref name="maxWidth"/>.</summary>
    internal static (byte[] Jpeg, int Width, int Height) Encode(VpsScreenFrame frame, int maxWidth)
    {
        // 32bppRgb: the fourth byte is ignored, as it is not alpha.
        using var source = new Bitmap(frame.Width, frame.Height, PixelFormat.Format32bppRgb);
        var area = new Rectangle(0, 0, frame.Width, frame.Height);
        var data = source.LockBits(area, ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
        try
        {
            var rowBytes = frame.Width * 4;
            for (var row = 0; row < frame.Height; row++)
            {
                System.Runtime.InteropServices.Marshal.Copy(frame.Bgra, row * rowBytes, data.Scan0 + row * data.Stride, rowBytes);
            }
        }
        finally
        {
            source.UnlockBits(data);
        }

        var scale = source.Width > maxWidth ? (double)maxWidth / source.Width : 1;
        var width = Math.Max(1, (int)Math.Round(source.Width * scale));
        var height = Math.Max(1, (int)Math.Round(source.Height * scale));

        using var target = scale < 1 ? new Bitmap(width, height, PixelFormat.Format24bppRgb) : null;
        if (target != null)
        {
            using var graphics = Graphics.FromImage(target);
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
            graphics.DrawImage(source, new Rectangle(0, 0, width, height));
        }

        var codec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
        using var parameters = new EncoderParameters(1);
        parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, JpegQuality);
        using var output = new MemoryStream();
        (target ?? source).Save(output, codec, parameters);
        return (output.ToArray(), width, height);
    }

    private void BroadcastState(string why)
    {
        List<Client> watching;
        lock (_gate)
        {
            watching = _clients.Values.Where(c => c.Watching).ToList();
        }

        if (watching.Count == 0)
        {
            return;
        }

        AutomatonDebug.Log($"[VPSREMOTE] VpsRemoteViewer.BroadcastState: to {watching.Count} client(s) - {why}");
        foreach (var client in watching)
        {
            _ = SendStateAsync(client, why);
        }
    }

    private async Task SendStateAsync(Client client, string why)
    {
        try
        {
            await client.Transport.SendAsync(DirectorVpsMessageTypes.State, BuildState(client), client.DeviceId);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"[VPSREMOTE] VpsRemoteViewer.SendStateAsync: to '{client.Name}' ({why}) failed: {ex.Message}");
        }
    }

    private DirectorVpsStateBody BuildState(Client client)
    {
        var state = _watcher.State;
        var holder = _handover.HolderDeviceId;
        var operatorHas = _vps.OperatorHasControl;
        var frame = _lastFrame;
        string busy;
        lock (_gate)
        {
            busy = _busy;
        }

        return new DirectorVpsStateBody
        {
            Available = state != null && _vps.IsOffered,
            State = state ?? string.Empty,
            Running = string.Equals(state, "running", StringComparison.OrdinalIgnoreCase),
            ModelHasScreen = _session.IsActive && _session.IsOnVps,
            Controller = !operatorHas ? DirectorVpsController.None : holder == null ? DirectorVpsController.Desktop : DirectorVpsController.Client,
            ControllerName = operatorHas && holder != null ? _handover.HolderName : string.Empty,
            YouHaveControl = operatorHas && string.Equals(holder, client.DeviceId, StringComparison.Ordinal),
            Busy = busy,
            ScreenWidth = frame?.Width ?? VirtualBoxVps.ScreenWidth,
            ScreenHeight = frame?.Height ?? VirtualBoxVps.ScreenHeight,
            Error = client.Error
        };
    }

    private static T? Read<T>(ConnectionEnvelope envelope) where T : class
    {
        try
        {
            return envelope.Body.ValueKind == JsonValueKind.Object ? envelope.Body.Deserialize<T>() : null;
        }
        catch (JsonException ex)
        {
            AutomatonDebug.LogWarning($"[VPSREMOTE] VpsRemoteViewer.Read: {envelope.Type} body unreadable: {ex.Message}");
            return null;
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _sweep.Dispose();
        _watcher.SetDemand(Demand, null);
        _audio.SetListening(Demand, false);
        _audio.ChunkReady -= OnAudioChunk;
        ComputerUseViewFeed.SessionStarted -= OnSessionChanged;
        ComputerUseViewFeed.SessionEnded -= OnSessionChanged;
        AutomatonDebug.Log("[VPSREMOTE] VpsRemoteViewer: disposed");
    }
}
