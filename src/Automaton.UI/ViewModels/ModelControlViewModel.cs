using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Automaton.Core.ModelStudio;
using Automaton.Core.Models;
using Automaton.Core.Music;
using Automaton.Core.Services;
using Automaton.Core.Voice;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Automaton.UI.ViewModels;

/// <summary>Where one model server stands, as the Control tab shows it.</summary>
public enum ServerRunState
{
    Stopped,
    RunningHere,
    RunningElsewhere,
    SharesMain
}

/// <summary>One model server on the Control tab: its name, where it stands, and Start/Stop.</summary>
public sealed partial class ServerControlRow : ObservableObject
{
    private readonly Func<Task> _start;
    private readonly Func<Task> _stop;
    private readonly Func<(ServerRunState State, string Where)> _probe;

    public ServerControlRow(string name, string what, Func<Task> start, Func<Task> stop, Func<(ServerRunState State, string Where)> probe)
    {
        Name = string.IsNullOrWhiteSpace(name) ? throw new ArgumentException("name is required", nameof(name)) : name;
        What = what ?? string.Empty;
        _start = start ?? throw new ArgumentNullException(nameof(start));
        _stop = stop ?? throw new ArgumentNullException(nameof(stop));
        _probe = probe ?? throw new ArgumentNullException(nameof(probe));
    }

    public string Name { get; }

    /// <summary>What the server is for, under its name.</summary>
    public string What { get; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartCommand))]
    [NotifyCanExecuteChangedFor(nameof(StopCommand))]
    private bool _isBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRunning))]
    private ServerRunState _state;

    [ObservableProperty]
    private string _status = "Checking...";

    public bool IsRunning => State != ServerRunState.Stopped;

    /// <summary>Re-reads where the server stands. Cheap: a process check and a port probe.</summary>
    public void Refresh()
    {
        if (IsBusy)
        {
            return;
        }

        try
        {
            var (state, where) = _probe();
            State = state;
            Status = state switch
            {
                ServerRunState.RunningHere => $"Running - started by Automaton{where}",
                ServerRunState.RunningElsewhere => $"Running - not started by Automaton, so Stop leaves it{where}",
                ServerRunState.SharesMain => $"Served by the main model server{where}",
                _ => $"Stopped{where}"
            };
        }
        catch (Exception ex)
        {
            Status = $"Could not check: {ex.Message}";
            AutomatonDebug.LogWarning($"ServerControlRow.Refresh: {Name} - {ex.GetType().Name}: {ex.Message}");
        }
    }

    private bool CanAct() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanAct))]
    public Task Start() => RunAsync("Starting...", _start, "start");

    [RelayCommand(CanExecute = nameof(CanAct))]
    public Task Stop() => RunAsync("Stopping...", _stop, "stop");

    private async Task RunAsync(string busyText, Func<Task> action, string verb)
    {
        AutomatonDebug.Log($"ServerControlRow.{verb}: Entry - {Name}");
        IsBusy = true;
        Status = busyText;
        try
        {
            await action().ConfigureAwait(true);
            AutomatonDebug.Log($"ServerControlRow.{verb}: {Name} done");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"ServerControlRow.{verb}: {Name} failed - {ex.GetType().Name}: {ex.Message}");
            IsBusy = false;
            Status = $"Could not {verb}: {ex.Message}";
            return;
        }

        IsBusy = false;
        Refresh();
        AutomatonDebug.Log($"ServerControlRow.{verb}: Exit - {Name} is {State}");
    }
}

/// <summary>
/// The Models page's Control tab: Start and Stop for every local model server, and Start All /
/// Stop All. The llama-based servers go through the Launch tab (which owns their processes);
/// speech-to-text, text-to-speech and music use their own launchers, whose state is on disk,
/// so any instance can start or stop them. Stop only ever ends a server Automaton started.
/// </summary>
public sealed partial class ModelControlViewModel : ObservableObject, IDisposable
{
    private readonly ModelLaunchViewModel _launch;
    private readonly IConfigService? _appConfigService;
    private readonly SpeechToTextServer _stt = new();
    private readonly TextToSpeechServer _tts = new();
    private readonly MusicServerLauncher _music = new();
    private readonly FaceDetectViewModel? _faces;
    private readonly DispatcherTimer _refreshTimer;
    private bool _disposed;

    public ObservableCollection<ServerControlRow> Servers { get; } = new();

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartAllCommand))]
    [NotifyCanExecuteChangedFor(nameof(StopAllCommand))]
    private bool _isBusy;

    [ObservableProperty]
    private string _statusText = "Start or stop each model server, or all of them at once.";

    public ModelControlViewModel(ModelLaunchViewModel launch, IConfigService? appConfigService, FaceDetectViewModel? faces = null)
    {
        AutomatonDebug.Log($"ModelControlViewModel: Constructor entry - app config {(appConfigService == null ? "missing" : "supplied")}, faces {(faces == null ? "missing" : "supplied")}");
        _launch = launch ?? throw new ArgumentNullException(nameof(launch));
        _appConfigService = appConfigService;
        _faces = faces;

        Servers.Add(new ServerControlRow("Main model", "llama-server with the model ticked Infer",
            () => _launch.StartMainServerAsync(),
            () => { _launch.StopMainServer(); return Task.CompletedTask; },
            () => (LlamaState(_launch.IsMainRunningHere, _launch.MainPort), $" · port {_launch.MainPort}")));

        Servers.Add(new ServerControlRow("Director voice model", "llama-server with the model ticked Voice",
            () => _launch.StartDirectorServerAsync(),
            () => { _launch.StopDirectorServer(); return Task.CompletedTask; },
            ProbeDirector));

        Servers.Add(new ServerControlRow("Whisper", "whisper-server, speech to text for the Director",
            () => { _launch.StartWhisperServer(); return Task.CompletedTask; },
            () => { _launch.StopWhisperServer(); return Task.CompletedTask; },
            () => (LlamaState(_launch.IsWhisperRunningHere, _launch.WhisperPort), $" · port {_launch.WhisperPort}")));

        Servers.Add(new ServerControlRow("Embeddings", "llama-server for semantic search",
            () => { _launch.StartEmbeddingServerNow(); return Task.CompletedTask; },
            () => { _launch.StopEmbeddingServerNow(); return Task.CompletedTask; },
            () => (LlamaState(_launch.IsEmbeddingRunningHere, _launch.EmbeddingServerPort), $" · port {_launch.EmbeddingServerPort}")));

        Servers.Add(new ServerControlRow("Live speech to text", "NeMo streaming speech recognition",
            StartSpeechToTextAsync,
            () => { StopDetached("speech to text", _stt.Stop); return Task.CompletedTask; },
            () => DetachedState(_stt.Process.ReadLiveState() != null, LiveVoice().SttPort)));

        Servers.Add(new ServerControlRow("Live text to speech", "Kokoro voice",
            StartTextToSpeechAsync,
            () => { StopDetached("text to speech", _tts.Stop); return Task.CompletedTask; },
            () => DetachedState(_tts.Process.ReadLiveState() != null, LiveVoice().TtsPort)));

        Servers.Add(new ServerControlRow("Music", "ACE-Step song generation",
            StartMusicAsync,
            () => { StopDetached("music", _music.Stop); return Task.CompletedTask; },
            () => DetachedState(_music.ReadLiveState() != null, MusicPort())));

        if (_faces != null)
        {
            var faceTab = _faces;
            Servers.Add(new ServerControlRow("Face detection", "YOLO26 people + InsightFace faces (FaceDetect)",
                () => faceTab.StartServer(),
                () => faceTab.StopServer(),
                () => DetachedState(faceTab.IsStartedByAutomaton, faceTab.ServerPort)));
        }

        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _refreshTimer.Tick += (_, _) => RefreshAll();
        AutomatonDebug.Log($"ModelControlViewModel: Constructor exit - {Servers.Count} server(s)");
    }

    /// <summary>
    /// Called as the tab is shown and hidden: status is checked every few seconds only while
    /// someone is looking, and at once when they arrive.
    /// </summary>
    public void SetVisible(bool visible)
    {
        AutomatonDebug.Log($"ModelControlViewModel.SetVisible: {visible}");
        if (_disposed)
        {
            return;
        }

        if (!visible)
        {
            _refreshTimer.Stop();
            return;
        }

        RefreshAll();
        _refreshTimer.Start();
    }

    [RelayCommand]
    private void RefreshAll()
    {
        foreach (var row in Servers)
        {
            row.Refresh();
        }
    }

    private bool CanActOnAll() => !IsBusy;

    /// <summary>Starts every server that is not already running, one at a time, and carries on past a failure.</summary>
    [RelayCommand(CanExecute = nameof(CanActOnAll))]
    private async Task StartAll()
    {
        AutomatonDebug.Log("ModelControlViewModel.StartAll: Entry");
        IsBusy = true;
        var started = 0;
        try
        {
            foreach (var row in Servers.ToList())
            {
                row.Refresh();
                if (row.IsRunning)
                {
                    AutomatonDebug.Log($"ModelControlViewModel.StartAll: {row.Name} already running ({row.State})");
                    continue;
                }

                StatusText = $"Starting {row.Name}...";
                await row.Start().ConfigureAwait(true);
                if (row.IsRunning)
                {
                    started++;
                }
            }

            var running = Servers.Count(row => row.IsRunning);
            StatusText = $"Start all: {started} started; {running} of {Servers.Count} running. Any that did not start say why in their row.";
        }
        finally
        {
            IsBusy = false;
        }

        AutomatonDebug.Log($"ModelControlViewModel.StartAll: Exit - started {started}");
    }

    /// <summary>Stops every server Automaton started. Ones it did not start are left running and say so.</summary>
    [RelayCommand(CanExecute = nameof(CanActOnAll))]
    private async Task StopAll()
    {
        AutomatonDebug.Log("ModelControlViewModel.StopAll: Entry");
        IsBusy = true;
        try
        {
            // Last started first: music and voice before the models they sit beside.
            foreach (var row in Servers.Reverse().ToList())
            {
                row.Refresh();
                if (row.State != ServerRunState.RunningHere)
                {
                    AutomatonDebug.Log($"ModelControlViewModel.StopAll: {row.Name} left as {row.State}");
                    continue;
                }

                StatusText = $"Stopping {row.Name}...";
                await row.Stop().ConfigureAwait(true);
            }

            var elsewhere = Servers.Count(row => row.State == ServerRunState.RunningElsewhere);
            StatusText = elsewhere == 0
                ? "Stop all: every server Automaton started is stopped."
                : $"Stop all: done. {elsewhere} server(s) were not started by Automaton and are still running.";
        }
        finally
        {
            IsBusy = false;
        }

        AutomatonDebug.Log("ModelControlViewModel.StopAll: Exit");
    }

    private static ServerRunState LlamaState(bool runningHere, int port) =>
        runningHere ? ServerRunState.RunningHere
        : LlamaServerLauncher.IsPortInUse(port) ? ServerRunState.RunningElsewhere
        : ServerRunState.Stopped;

    private static (ServerRunState State, string Where) DetachedState(bool startedByAutomaton, int port)
    {
        var listening = port > 0 && LlamaServerLauncher.IsPortInUse(port);
        var state = startedByAutomaton && listening ? ServerRunState.RunningHere
            : listening ? ServerRunState.RunningElsewhere
            : startedByAutomaton ? ServerRunState.RunningHere
            : ServerRunState.Stopped;
        return (state, port > 0 ? $" · port {port}" : string.Empty);
    }

    private (ServerRunState State, string Where) ProbeDirector()
    {
        if (_launch.DirectorSharesMainServer)
        {
            return (ServerRunState.SharesMain, $" (its model is the main model) · port {_launch.MainPort}");
        }

        return (LlamaState(_launch.IsDirectorRunningHere, _launch.DirectorPort), $" · port {_launch.DirectorPort}");
    }

    private AppConfig CurrentConfig()
    {
        return _appConfigService?.LoadOrCreateConfig() ?? new AppConfig();
    }

    private LiveVoiceConfig LiveVoice() => CurrentConfig().LiveVoice ?? new LiveVoiceConfig();

    private int MusicPort()
    {
        try
        {
            return (CurrentConfig().Music ?? new MusicConfig()).ResolveServerUri().Port;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"ModelControlViewModel.MusicPort: {ex.Message}");
            return 0;
        }
    }

    private async Task StartSpeechToTextAsync()
    {
        var config = LiveVoice();
        AutomatonDebug.Log($"ModelControlViewModel.StartSpeechToTextAsync: Entry - port {config.SttPort}");
        var (ready, message) = await Task.Run(() => _stt.StartAsync(config, "desktop", tieToThisProcess: true, CancellationToken.None)).ConfigureAwait(true);
        AutomatonDebug.Log($"ModelControlViewModel.StartSpeechToTextAsync: Exit - ready={ready}: {message}");
        if (!ready)
        {
            throw new InvalidOperationException(message);
        }
    }

    private async Task StartTextToSpeechAsync()
    {
        var config = LiveVoice();
        AutomatonDebug.Log($"ModelControlViewModel.StartTextToSpeechAsync: Entry - port {config.TtsPort}");
        var (ready, message) = await Task.Run(() => _tts.StartAsync(config, "desktop", tieToThisProcess: true, CancellationToken.None)).ConfigureAwait(true);
        AutomatonDebug.Log($"ModelControlViewModel.StartTextToSpeechAsync: Exit - ready={ready}: {message}");
        if (!ready)
        {
            throw new InvalidOperationException(message);
        }
    }

    private async Task StartMusicAsync()
    {
        var config = CurrentConfig().Music ?? new MusicConfig();
        AutomatonDebug.Log($"ModelControlViewModel.StartMusicAsync: Entry - {config.ServerUrl}");
        var result = await Task.Run(() => _music.Start(config, "desktop", tieToThisProcess: true)).ConfigureAwait(true);
        AutomatonDebug.Log($"ModelControlViewModel.StartMusicAsync: {result.Outcome} - {result.Message}");
        if (result.Outcome == MusicServerStartOutcome.NotConfigured)
        {
            throw new InvalidOperationException(result.Message);
        }

        // ACE-Step takes a while to come up; the row stays "Starting..." until it answers.
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        try
        {
            var health = await _music.WaitUntilReadyAsync(config, timeout.Token).ConfigureAwait(true);
            AutomatonDebug.Log($"ModelControlViewModel.StartMusicAsync: Exit - {(health == null ? "no answer yet" : "answering")}");
        }
        catch (OperationCanceledException)
        {
            // Still loading after five minutes is not a failure to start; the row shows it running.
            AutomatonDebug.LogWarning("ModelControlViewModel.StartMusicAsync: Exit - not answering after 5 minutes, left starting");
        }
    }

    private void StopDetached(string what, Func<bool> stop)
    {
        var stopped = stop();
        AutomatonDebug.Log($"ModelControlViewModel.StopDetached: {what} - {(stopped ? "stopped" : "nothing Automaton started was running")}");
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _refreshTimer.Stop();
        AutomatonDebug.Log("ModelControlViewModel.Dispose: timer stopped (servers are left to ModelStudioViewModel's own shutdown)");
    }
}
