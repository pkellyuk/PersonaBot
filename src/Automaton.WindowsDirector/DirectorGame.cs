using System.Collections.Concurrent;
using Automaton.Core.Director;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Voice;
using Automaton.WindowsDirector.Rendering;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Automaton.WindowsDirector;

/// <summary>
/// The Windows Director client: one MonoGame window over the shared Director session.
///
/// The render loop draws state and turns input into calls, and that is all it does. Every
/// rule about what the conversation means - which device answers, what order dictated
/// words go in, when a message may send itself - lives in <c>Automaton.Core.Director</c>
/// and is the same code the Android Helper runs.
///
/// Two things here are genuinely this client's own, and both are commented where they
/// happen: marshalling session events onto the loop (MonoGame has no equivalent of
/// <c>RunOnUiThread</c>, and the socket raises on its own threads), and the microphone
/// ownership rule (the wake recognizer and the capture path want the same device).
/// </summary>
public sealed partial class DirectorGame : Game
{
    private const int InitialWindowWidth = 1100;
    private const int InitialWindowHeight = 780;

    /// <summary>Body text size, in points, before the atlas is rasterised.</summary>
    private const float BodyPointSize = 14f;
    private const float HeadingPointSize = 16f;

    /// <summary>
    /// How long after a reply finishes before wake listening rearms. Long enough that the
    /// tail of the speaker's output is not heard as a wake phrase by the microphone.
    /// </summary>
    private const int WakeRearmDelayMs = 600;

    private readonly WindowsDirectorSettings _settings;
    private readonly GraphicsDeviceManager _graphics;

    /// <summary>
    /// Work handed over from a socket thread to the game loop.
    ///
    /// <see cref="DirectorSession"/> raises its events on whatever thread the WebSocket
    /// receive loop happens to be on. Touching the transcript, the composer or any
    /// graphics resource from there is a data race, and MonoGame offers no dispatcher, so
    /// everything crosses here and is drained once per frame in <see cref="Update"/>.
    /// </summary>
    private readonly ConcurrentQueue<Action> _pending = new();

    private readonly List<TranscriptEntry> _transcript = [];
    private readonly TextComposer _composer = new();
    private readonly DirectorAutoSend _autoSend = new();

    private DirectorSlaveClient? _client;
    private DirectorSession? _session;
    private WindowsDirectorAudio? _audio;
    private WindowsWakePhraseActivation? _wake;

    // Live voice (LIVEVOICE.md §10i): talk hands-free and talk over the Director.
    private WindowsDirectorLive? _live;
    private string _liveLine = string.Empty;
    private TextRenderer? _renderer;
    private SpatialSceneRenderer? _spatialScene;
    private RenderTarget2D? _panelSurface;
    private RenderTarget2D? _roomSurface;

    private DirectorConnectionState _connectionState = DirectorConnectionState.Idle;
    private string _connectionMessage = "Starting…";
    private string _attachMessage = string.Empty;
    private bool _attached;
    private IReadOnlyList<ConnectedDeviceInfo> _hosts = [];

    /// <summary>The last attach outcome that was written to the transcript, so a repeat is not.</summary>
    private bool? _lastAttachAccepted;
    private string _lastAttachMessage = string.Empty;

    private VoiceActivationState _wakeState = VoiceActivationState.Stopped;
    private string _wakeDetail = string.Empty;

    private bool _isRecording;

    /// <summary>Set while the recording was started by the wake phrase rather than a press.</summary>
    private bool _recordingFromWake;

    private string _autoSendLine = string.Empty;
    private string _dictationHint = string.Empty;
    private int _pendingDictations;

    /// <summary>
    /// Monotonic milliseconds since the window opened, accumulated from frame deltas.
    /// The auto-send countdown is driven from this rather than from wall-clock time,
    /// which a clock correction could move backwards mid-countdown.
    /// </summary>
    private double _elapsedMs;

    private double _lastAutoSendTickMs;

    public DirectorGame(WindowsDirectorSettings settings)
    {
        AutomatonDebug.LogInfo("DirectorGame: Constructor entry");

        _settings = settings ?? throw new ArgumentNullException(nameof(settings));

        _graphics = new GraphicsDeviceManager(this)
        {
            PreferredBackBufferWidth = InitialWindowWidth,
            PreferredBackBufferHeight = InitialWindowHeight,
            SynchronizeWithVerticalRetrace = true
        };

        // A conversation client is idle almost all of the time. Drawing as fast as the
        // GPU allows would spin a core for no reason.
        IsFixedTimeStep = true;
        TargetElapsedTime = TimeSpan.FromMilliseconds(16);
        IsMouseVisible = true;

        Window.AllowUserResizing = true;
        Window.Title = "Automaton Director";

        AutomatonDebug.LogInfo("DirectorGame: Constructor exit");
    }

    protected override void Initialize()
    {
        AutomatonDebug.LogInfo("DirectorGame.Initialize: Entry");

        Window.TextInput += OnTextInput;

        _audio = new WindowsDirectorAudio(() => _settings.InputDeviceIndex);
        _audio.PlaybackProblem += reason => Post(() => AddProblem(reason));
        _audio.CaptureProblem += reason => Post(() => AddProblem(reason));

        InitializeRoomWatch();

        _client = new DirectorSlaveClient(_settings);
        _session = new DirectorSession(_client, _settings, _audio);

        SubscribeToSession(_session);
        _live = new WindowsDirectorLive(_session, InputDeviceName);
        _live.Changed += (on, message) => Post(() => OnLiveChanged(on, message));
        _live.StatusChanged += (state, line) => Post(() => _liveLine = line);
        _live.Heard += text => Post(() => Add(TranscriptEntry.Create(TranscriptSpeaker.You, text)));

        if (!_settings.IsComplete)
        {
            // Nothing to connect to yet. Saying so beats a status line that sits on
            // "Connecting…" for ever against an address nobody entered - and opening the
            // settings puts the cursor where the missing values go, rather than leaving a
            // first-run user to find a JSON file.
            AddSystem("Not configured yet. Fill in the master address, port and shared key.");
            ToggleSettings();
        }

        _client.Start();
        StartWakeIfEligible();

        base.Initialize();

        AutomatonDebug.LogInfo("DirectorGame.Initialize: Exit");
    }

    protected override void LoadContent()
    {
        AutomatonDebug.LogInfo("DirectorGame.LoadContent: Entry");

        // Rasterised here rather than baked by the content pipeline. See GlyphAtlas.
        var body = GlyphAtlas.Build(GraphicsDevice, "Segoe UI", BodyPointSize);
        var heading = GlyphAtlas.Build(GraphicsDevice, "Segoe UI Semibold", HeadingPointSize, bold: true);
        _renderer = new TextRenderer(GraphicsDevice, body, heading);
        _spatialScene = new SpatialSceneRenderer(GraphicsDevice);
        _panelSurface = new RenderTarget2D(
            GraphicsDevice,
            SpatialSceneRenderer.PanelPixelWidth,
            SpatialSceneRenderer.PanelPixelHeight,
            mipMap: false,
            SurfaceFormat.Color,
            DepthFormat.None);

        // The room panel gets a surface of its own rather than a corner of the
        // conversation's, so the two can be moved, turned and looked at independently.
        _roomSurface = new RenderTarget2D(
            GraphicsDevice,
            SpatialSceneRenderer.RoomPixelWidth,
            SpatialSceneRenderer.RoomPixelHeight,
            mipMap: false,
            SurfaceFormat.Color,
            DepthFormat.None);

        AutomatonDebug.LogInfo("DirectorGame.LoadContent: Exit");
    }

    protected override void Update(GameTime gameTime)
    {
        if (gameTime == null)
        {
            AutomatonDebug.LogError("DirectorGame.Update: gameTime is null");
            return;
        }

        _elapsedMs += gameTime.ElapsedGameTime.TotalMilliseconds;

        // Kept as its own field because walking speed is expressed per second and the
        // input pass, which is where walking happens, is not handed the GameTime.
        _frameSeconds = (float)gameTime.ElapsedGameTime.TotalSeconds;

        DrainPending();
        UpdateInput();
        UpdateAutoSend();
        UpdateRoomWatch();

        // Retiring the ripple keeps the draw pass from computing a fraction above one
        // forever, and makes "is a ripple running" a single comparison.
        if (_rippleStartMs >= 0 && _elapsedMs - _rippleStartMs > RippleDurationMs)
        {
            _rippleStartMs = -1;
        }

        base.Update(gameTime);
    }

    /// <summary>Runs the work the socket threads handed over, on the loop, once per frame.</summary>
    private void DrainPending()
    {
        while (_pending.TryDequeue(out var work))
        {
            try
            {
                work();
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"DirectorGame.DrainPending: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    /// <summary>Hands work from any thread to the game loop.</summary>
    private void Post(Action work)
    {
        if (work == null)
        {
            AutomatonDebug.LogError("DirectorGame.Post: work is null");
            return;
        }

        _pending.Enqueue(work);
    }

    private void UpdateAutoSend()
    {
        if (!_autoSend.IsCountingDown)
        {
            return;
        }

        if (_elapsedMs - _lastAutoSendTickMs < DirectorAutoSend.TickIntervalMs)
        {
            return;
        }

        _lastAutoSendTickMs = _elapsedMs;

        var state = _autoSend.Tick((long)_elapsedMs);
        _autoSendLine = state.Text;

        if (state.ShouldSend)
        {
            Send("the auto-send pause");
        }
    }

    /// <summary>
    /// Restarts the silence the auto-send is waiting for, from everything that means "the
    /// user is not finished". The decision itself belongs to the shared
    /// <see cref="DirectorAutoSend"/>; this only gathers what it needs.
    /// </summary>
    private void TouchAutoSend()
    {
        var state = _autoSend.Touch(
            new DirectorAutoSendConditions
            {
                Enabled = _settings.AutoSendEnabled,
                PauseMs = _settings.AutoSendPauseMs,
                IsRecording = _isRecording,
                PendingDictationCount = _session?.PendingDictationCount ?? 0,
                HasComposedText = !_composer.IsEmpty,
                IsAttached = _attached
            },
            (long)_elapsedMs);

        _autoSendLine = state.Text;
        _lastAutoSendTickMs = _elapsedMs;
    }

    // ----------------------------------------------------------------- session wiring

    private void SubscribeToSession(DirectorSession session)
    {
        session.ConnectionChanged += (state, message) => Post(() =>
        {
            _connectionState = state;
            _connectionMessage = message;

            if (state != DirectorConnectionState.Connected)
            {
                _attached = false;
            }
        });

        session.DirectorDevicesChanged += devices => Post(() => _hosts = devices);

        session.AttachResult += (accepted, message) => Post(() =>
        {
            _attached = accepted;
            _attachMessage = message;

            // The master re-sends the topology regularly, and the session re-evaluates the
            // attach every time it does. Only a change is news: without this, "No device on
            // this network is running a Director." is added to the transcript every few
            // seconds and buries everything else.
            var changed = accepted != _lastAttachAccepted ||
                          !string.Equals(message, _lastAttachMessage, StringComparison.Ordinal);

            _lastAttachAccepted = accepted;
            _lastAttachMessage = message;

            if (changed && !string.IsNullOrWhiteSpace(message))
            {
                AddSystem(message);
            }

            TouchAutoSend();
        });

        session.DirectorSaid += text => Post(() =>
        {
            Add(TranscriptEntry.Create(TranscriptSpeaker.Director, text));

            // Playback has already been queued by the session. Wake listening must not
            // rearm until it has finished, or the reply is heard as a wake phrase.
            _ = RearmWakeAfterPlaybackAsync();
        });

        session.DirectorEvent += (kind, text) => Post(() =>
        {
            if (string.Equals(kind, DirectorEventKinds.SceneCaption, StringComparison.OrdinalIgnoreCase))
            {
                AddSceneCaption(text);
                return;
            }

            // The host sends status events with no text - a turn beginning, a phase
            // changing - and they were drawing as blank rows with a timestamp and nothing
            // beside it. There is nothing to read in one, so there is nothing to show.
            if (string.IsNullOrWhiteSpace(text))
            {
                AutomatonDebug.Log($"DirectorGame: an empty '{kind}' event was not shown");
                return;
            }

            var speaker = string.Equals(kind, DirectorEventKinds.Worker, StringComparison.OrdinalIgnoreCase)
                ? TranscriptSpeaker.Worker
                : TranscriptSpeaker.System;

            Add(TranscriptEntry.Create(speaker, text));
        });

        session.DictationAppended += words => Post(() =>
        {
            _composer.AppendDictation(words);
            _dictationHint = string.Empty;
            TouchAutoSend();
        });

        session.DictationFailed += reason => Post(() =>
        {
            AddProblem(reason);
            _dictationHint = string.Empty;
            TouchAutoSend();
        });

        session.PersonNamed += (id, name) => Post(() => NamePerson(id, name));

        session.DictationPendingChanged += pending => Post(() =>
        {
            _pendingDictations = pending;
            _dictationHint = pending > 0
                ? $"Transcribing {pending} recording{(pending == 1 ? string.Empty : "s")}…"
                : string.Empty;

            TouchAutoSend();
        });
    }

    // ------------------------------------------------------------------- transcript

    private void Add(TranscriptEntry entry)
    {
        _transcript.Add(entry);

        // A long session would otherwise grow without limit. The window shows a few
        // dozen lines; a couple of thousand is far more scrollback than anyone reads.
        const int MaximumEntries = 2000;
        if (_transcript.Count > MaximumEntries)
        {
            _transcript.RemoveRange(0, _transcript.Count - MaximumEntries);
        }

        _stickToBottom = true;
    }

    private void AddSystem(string? text) => Add(TranscriptEntry.Create(TranscriptSpeaker.System, text));

    private void AddProblem(string? text) => Add(TranscriptEntry.Create(TranscriptSpeaker.Problem, text));

    // --------------------------------------------------------------------- shutdown

    protected override void OnExiting(object sender, ExitingEventArgs args)
    {
        AutomatonDebug.LogInfo("DirectorGame.OnExiting: Entry");

        Window.TextInput -= OnTextInput;

        // Detaching tells the host to stop speaking to a client that has gone, rather
        // than leaving it to notice when the socket eventually drops.
        try
        {
            _session?.DetachAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"DirectorGame.OnExiting: detach failed: {ex.Message}");
        }

        _live?.Dispose();
        DisposeRoomWatch();
        _wake?.Dispose();
        _session?.Dispose();
        _client?.Dispose();
        _audio?.Dispose();

        base.OnExiting(sender, args);

        AutomatonDebug.LogInfo("DirectorGame.OnExiting: Exit");
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _panelSurface?.Dispose();
            _panelSurface = null;
            _roomSurface?.Dispose();
            _roomSurface = null;
            _spatialScene?.Dispose();
            _spatialScene = null;
            _renderer?.Dispose();
            _renderer = null;
        }

        base.Dispose(disposing);
    }
}
