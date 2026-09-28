using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Automaton.Core.Faces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Tools.Tools;
using Automaton.UI.Services;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Automaton.UI.ViewModels;

/// <summary>A registered person on the Faces tab, with its own Remove (no reaching up to the page from a template).</summary>
public sealed partial class FacePersonItem : ObservableObject
{
    public FacePersonItem(string name, string? registered)
    {
        Name = string.IsNullOrWhiteSpace(name) ? throw new ArgumentException("name is required", nameof(name)) : name;
        Registered = string.IsNullOrWhiteSpace(registered) ? string.Empty : $"registered {registered}";
    }

    public string Name { get; }

    public string Registered { get; }

    [ObservableProperty]
    private bool _isConfirmingRemove;

    public event Action<FacePersonItem>? RemoveRequested;

    [RelayCommand]
    private void AskRemove() => IsConfirmingRemove = true;

    [RelayCommand]
    private void CancelRemove() => IsConfirmingRemove = false;

    [RelayCommand]
    private void ConfirmRemove()
    {
        IsConfirmingRemove = false;
        RemoveRequested?.Invoke(this);
    }
}

/// <summary>
/// The Models page's Faces tab: the local face server (the FaceDetect pipeline - YOLO26 people,
/// InsightFace faces), its camera with a live view, what it sees, and the registered people.
/// Status is polled once a second and the picture about eight times a second, only while the
/// tab is on screen; nothing here runs while it is hidden.
/// </summary>
public sealed partial class FaceDetectViewModel : ObservableObject, IDisposable
{
    private static readonly TimeSpan StatusInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan FrameInterval = TimeSpan.FromMilliseconds(125);

    private readonly IConfigService? _configService;
    private readonly FaceServerLauncher _launcher = new();
    private readonly DispatcherTimer _statusTimer;
    private readonly DispatcherTimer _frameTimer;
    private bool _loading;
    private bool _visible;
    private bool _disposed;
    private int _statusBusy;
    private int _frameBusy;

    public FaceDetectViewModel(IConfigService? configService)
    {
        AutomatonDebug.Log($"FaceDetectViewModel: Constructor entry - config {(configService == null ? "missing" : "supplied")}");
        _configService = configService;
        _statusTimer = new DispatcherTimer { Interval = StatusInterval };
        _statusTimer.Tick += (_, _) => RefreshStatusAsync().FireAndForget();
        _frameTimer = new DispatcherTimer { Interval = FrameInterval };
        _frameTimer.Tick += (_, _) => RefreshFrameAsync().FireAndForget();
        LoadSettings();
        AutomatonDebug.Log("FaceDetectViewModel: Constructor exit");
    }

    public ObservableCollection<FacePersonItem> People { get; } = new();

    public bool CanChangeSettings => _configService != null;

    // ---------------------------------------------------------------- settings

    [ObservableProperty] private bool _offerToChats;
    [ObservableProperty] private bool _offerCameraLook;
    [ObservableProperty] private bool _autoStart;
    [ObservableProperty] private string _folder = string.Empty;
    [ObservableProperty] private string _pythonPath = string.Empty;
    [ObservableProperty] private string _serverUrl = FaceDetectConfig.DefaultServerUrl;
    [ObservableProperty] private string _cameraIndexText = "0";
    [ObservableProperty] private string _yoloDevice = "cuda:1";
    [ObservableProperty] private string _faceGpuText = "1";
    [ObservableProperty] private string _thresholdText = "0.35";

    [ObservableProperty] private string _resolvedFolder = string.Empty;
    [ObservableProperty] private string _resolvedPython = string.Empty;
    [ObservableProperty] private string _resolvedDatabase = string.Empty;

    // ---------------------------------------------------------------- state

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartServerCommand))]
    [NotifyCanExecuteChangedFor(nameof(StopServerCommand))]
    [NotifyCanExecuteChangedFor(nameof(StartCameraCommand))]
    [NotifyCanExecuteChangedFor(nameof(StopCameraCommand))]
    [NotifyCanExecuteChangedFor(nameof(LookCommand))]
    [NotifyCanExecuteChangedFor(nameof(RegisterCommand))]
    [NotifyCanExecuteChangedFor(nameof(SnapshotCommand))]
    private bool _isBusy;

    [ObservableProperty] private bool _isServerUp;
    [ObservableProperty] private bool _isReady;
    [ObservableProperty] private bool _isCameraRunning;
    [ObservableProperty] private bool _isStartedHere;
    [ObservableProperty] private string _serverStatus = "Checking...";
    [ObservableProperty] private string _cameraStatus = string.Empty;
    [ObservableProperty] private string _detectionText = "Start the server, then the camera (or Look once).";
    [ObservableProperty] private string _actionStatus = string.Empty;
    [ObservableProperty] private string _logTail = string.Empty;
    [ObservableProperty] private Bitmap? _cameraFrame;
    [ObservableProperty] private bool _hasFrame;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RegisterCommand))]
    private string _registerName = string.Empty;

    // ---------------------------------------------------------------- visibility

    /// <summary>Called as the tab is shown and hidden. Polling runs only while it is on screen.</summary>
    public void SetVisible(bool visible)
    {
        AutomatonDebug.Log($"FaceDetectViewModel.SetVisible: {visible}");
        _visible = visible;
        if (_disposed)
        {
            return;
        }

        if (!visible)
        {
            _statusTimer.Stop();
            _frameTimer.Stop();
            return;
        }

        LoadSettings();
        RefreshStatusAsync().FireAndForget();
        RefreshPeopleAsync().FireAndForget();
        _statusTimer.Start();
    }

    // ---------------------------------------------------------------- settings load/save

    private FaceDetectConfig ReadConfig()
    {
        try
        {
            return _configService?.LoadOrCreateConfig().FaceDetect ?? new FaceDetectConfig();
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"FaceDetectViewModel.ReadConfig: {ex.GetType().Name}: {ex.Message}");
            return new FaceDetectConfig();
        }
    }

    private void LoadSettings()
    {
        var config = ReadConfig();
        _loading = true;
        try
        {
            OfferToChats = config.Enabled;
            OfferCameraLook = config.CameraLookEnabled;
            AutoStart = config.AutoStart;
            Folder = config.Folder;
            PythonPath = config.PythonPath;
            ServerUrl = config.ServerUrl;
            CameraIndexText = config.CameraIndex.ToString(CultureInfo.InvariantCulture);
            YoloDevice = config.YoloDevice;
            FaceGpuText = config.FaceGpu.ToString(CultureInfo.InvariantCulture);
            ThresholdText = config.MatchThreshold.ToString("0.###", CultureInfo.InvariantCulture);
        }
        finally
        {
            _loading = false;
        }

        UpdateResolved(config);
    }

    private void UpdateResolved(FaceDetectConfig config)
    {
        ResolvedFolder = config.ResolveFolder() ?? "(not found - set the FaceDetect folder)";
        ResolvedPython = config.ResolvePython() ?? "(not found - set python.exe)";
        ResolvedDatabase = config.ResolveDatabasePath() ?? "(no folder)";
    }

    private void Save(Action<FaceDetectConfig> apply, string what)
    {
        if (_loading || _configService == null)
        {
            return;
        }

        try
        {
            var config = _configService.LoadOrCreateConfig();
            config.FaceDetect ??= new FaceDetectConfig();
            apply(config.FaceDetect);
            _configService.SaveConfig(config);
            UpdateResolved(config.FaceDetect);
            AutomatonDebug.Log($"FaceDetectViewModel.Save: {what}");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"FaceDetectViewModel.Save: {what} failed - {ex.Message}");
            ActionStatus = $"Could not save: {ex.Message}";
        }
    }

    partial void OnOfferToChatsChanged(bool value) => Save(c => c.Enabled = value, $"offer to chats {value}");

    partial void OnOfferCameraLookChanged(bool value) => Save(c => c.CameraLookEnabled = value, $"offer camera snapshots {value}");

    partial void OnAutoStartChanged(bool value) => Save(c => c.AutoStart = value, $"auto start {value}");

    partial void OnFolderChanged(string value) => Save(c => c.Folder = value?.Trim() ?? string.Empty, $"folder '{value}'");

    partial void OnPythonPathChanged(string value) => Save(c => c.PythonPath = value?.Trim() ?? string.Empty, $"python '{value}'");

    partial void OnServerUrlChanged(string value) => Save(c => c.ServerUrl = string.IsNullOrWhiteSpace(value) ? FaceDetectConfig.DefaultServerUrl : value.Trim(), $"server url '{value}'");

    partial void OnYoloDeviceChanged(string value) => Save(c => c.YoloDevice = string.IsNullOrWhiteSpace(value) ? "cuda:1" : value.Trim(), $"yolo device '{value}'");

    partial void OnCameraIndexTextChanged(string value)
    {
        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var index) && index >= 0)
        {
            Save(c => c.CameraIndex = index, $"camera {index}");
        }
    }

    partial void OnFaceGpuTextChanged(string value)
    {
        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var gpu) && gpu >= -1)
        {
            Save(c => c.FaceGpu = gpu, $"face gpu {gpu}");
        }
    }

    partial void OnThresholdTextChanged(string value)
    {
        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var threshold) && threshold > 0 && threshold < 1)
        {
            Save(c => c.MatchThreshold = threshold, $"threshold {threshold}");
        }
    }

    [RelayCommand]
    private async Task BrowseFolder()
    {
        var folder = await StoragePickers.PickFolderAsync("Choose the FaceDetect folder (with yolo26s.pt)", string.IsNullOrWhiteSpace(Folder) ? ResolvedFolder : Folder);
        if (folder != null)
        {
            Folder = folder;
        }
    }

    [RelayCommand]
    private void OpenLog()
    {
        try
        {
            if (File.Exists(_launcher.LogFile))
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(_launcher.LogFile) { UseShellExecute = true });
            }
        }
        catch (Exception ex)
        {
            ActionStatus = $"Could not open the log: {ex.Message}";
        }
    }

    // ---------------------------------------------------------------- server

    private bool CanStartServer() => !IsBusy && !IsServerUp;

    private bool CanStopServer() => !IsBusy && IsServerUp;

    [RelayCommand(CanExecute = nameof(CanStartServer))]
    public async Task StartServer()
    {
        AutomatonDebug.Log("FaceDetectViewModel.StartServer: Entry");
        var config = ReadConfig();
        IsBusy = true;
        ActionStatus = "Starting the face server (the models take about ten seconds to load)...";
        try
        {
            var start = await Task.Run(() => _launcher.Start(config, "desktop", tieToThisProcess: true)).ConfigureAwait(true);
            if (start.Outcome == FaceServerStartOutcome.NotConfigured)
            {
                ActionStatus = start.Message;
                AutomatonDebug.LogWarning($"FaceDetectViewModel.StartServer: Exit - {start.Message}");
                return;
            }

            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            FaceServerHealth? health = null;
            try
            {
                health = await Task.Run(() => _launcher.WaitUntilReadyAsync(config, timeout.Token)).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                AutomatonDebug.LogWarning("FaceDetectViewModel.StartServer: not ready after two minutes");
            }

            ActionStatus = health == null
                ? "The face server did not come up - see its log."
                : !string.IsNullOrWhiteSpace(health.Error)
                    ? $"The face server is up but its models failed: {health.Error}"
                    : start.Outcome == FaceServerStartOutcome.AlreadyRunning ? "The face server was already running." : "The face server is up with its models loaded.";
            AutomatonDebug.Log($"FaceDetectViewModel.StartServer: Exit - {start.Outcome}, ready={health?.Ready}");
        }
        catch (Exception ex)
        {
            ActionStatus = $"Could not start the face server: {ex.Message}";
            AutomatonDebug.LogError($"FaceDetectViewModel.StartServer: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            IsBusy = false;
            await RefreshStatusAsync().ConfigureAwait(true);
            await RefreshPeopleAsync().ConfigureAwait(true);
        }
    }

    [RelayCommand(CanExecute = nameof(CanStopServer))]
    public async Task StopServer()
    {
        AutomatonDebug.Log("FaceDetectViewModel.StopServer: Entry");
        IsBusy = true;
        try
        {
            var stopped = await Task.Run(() => _launcher.Stop()).ConfigureAwait(true);
            ActionStatus = stopped
                ? "Stopped the face server."
                : "No face server started by Automaton was running; one started by hand is left alone.";
            CameraFrame = null;
            HasFrame = false;
        }
        finally
        {
            IsBusy = false;
            await RefreshStatusAsync().ConfigureAwait(true);
        }

        AutomatonDebug.Log("FaceDetectViewModel.StopServer: Exit");
    }

    /// <summary>The server's state without the UI - for the Control tab.</summary>
    public bool IsStartedByAutomaton => _launcher.ReadLiveState() != null;

    public int ServerPort => ReadConfig().ResolveServerUri().Port;

    // ---------------------------------------------------------------- camera

    private bool CanUseCamera() => !IsBusy && IsReady;

    private bool CanStartCamera() => CanUseCamera() && !IsCameraRunning;

    private bool CanStopCamera() => !IsBusy && IsCameraRunning;

    [RelayCommand(CanExecute = nameof(CanStartCamera))]
    private Task StartCamera() => RunOnServerAsync("start the camera", async client =>
    {
        var index = ReadConfig().CameraIndex;
        await client.StartCameraAsync(index).ConfigureAwait(false);
        return $"Camera {index} is on.";
    });

    [RelayCommand(CanExecute = nameof(CanStopCamera))]
    private Task StopCamera() => RunOnServerAsync("stop the camera", async client =>
    {
        await client.StopCameraAsync().ConfigureAwait(false);
        return "The camera is off.";
    });

    [RelayCommand(CanExecute = nameof(CanUseCamera))]
    private Task Look() => RunOnServerAsync("look", async client =>
    {
        var detections = await client.LookAsync().ConfigureAwait(false);
        var frame = await client.GetFrameAsync().ConfigureAwait(false);
        Dispatcher.UIThread.Post(() =>
        {
            DetectionText = FaceDetectTool.DescribeDetections(detections);
            ShowFrame(frame);
        });
        return detections.Identified.Count > 0 ? $"Sees {string.Join(", ", detections.Identified)}." : $"Sees {detections.PeopleSeen} people.";
    });

    /// <summary>
    /// The plain picture a chat's camera_look gets - from the face server when it is running,
    /// otherwise one frame from the helper. Needs no models, so it works with the server off.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanSnapshot))]
    private async Task Snapshot()
    {
        AutomatonDebug.Log("FaceDetectViewModel.Snapshot: Entry");
        IsBusy = true;
        ActionStatus = "Taking a snapshot...";
        try
        {
            var config = ReadConfig();
            var snapshot = await Task.Run(() => new CameraSnapshotService().TakeAsync(config)).ConfigureAwait(true);
            ShowFrame(snapshot.Jpeg);
            ActionStatus = $"Snapshot {snapshot.TakenAt:HH:mm:ss}, {snapshot.Jpeg.Length / 1024}KB ({snapshot.Source}) - what a chat's camera_look sees.";
            AutomatonDebug.Log($"FaceDetectViewModel.Snapshot: Exit - {snapshot.Jpeg.Length / 1024}KB from {snapshot.Source}");
        }
        catch (Exception ex)
        {
            ActionStatus = $"Could not take a snapshot: {ex.Message}";
            AutomatonDebug.LogWarning($"FaceDetectViewModel.Snapshot: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool CanSnapshot() => !IsBusy;

    // ---------------------------------------------------------------- people

    private bool CanRegister() => CanUseCamera() && !string.IsNullOrWhiteSpace(RegisterName);

    [RelayCommand(CanExecute = nameof(CanRegister))]
    private async Task Register()
    {
        var name = RegisterName.Trim();
        await RunOnServerAsync($"register {name}", async client =>
        {
            var registration = await client.RegisterAsync(name).ConfigureAwait(false);
            var note = registration.FacesVisible > 1 ? $" ({registration.FacesVisible} faces in view; the largest was used)" : string.Empty;
            var small = registration.FaceWidth < 110 ? " The face was small - register closer to the camera for better recognition." : string.Empty;
            return $"Registered {registration.Name} from a face {registration.FaceWidth}px wide{note}.{small}";
        }).ConfigureAwait(true);
        RegisterName = string.Empty;
        await RefreshPeopleAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private Task RefreshPeople() => RefreshPeopleAsync();

    private async Task RemovePersonAsync(FacePersonItem person)
    {
        await RunOnServerAsync($"remove {person.Name}", async client =>
        {
            await client.RemoveAsync(person.Name).ConfigureAwait(false);
            return $"{person.Name} is no longer registered.";
        }).ConfigureAwait(true);
        await RefreshPeopleAsync().ConfigureAwait(true);
    }

    private async Task RefreshPeopleAsync()
    {
        if (!IsServerUp)
        {
            People.Clear();
            return;
        }

        try
        {
            using var client = NewClient();
            var people = await client.GetPeopleAsync().ConfigureAwait(true);
            People.Clear();
            foreach (var person in people.People)
            {
                var item = new FacePersonItem(person.Name, person.Registered);
                item.RemoveRequested += p => RemovePersonAsync(p).FireAndForget();
                People.Add(item);
            }

            AutomatonDebug.Log($"FaceDetectViewModel.RefreshPeopleAsync: {People.Count} registered in {people.Database}");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"FaceDetectViewModel.RefreshPeopleAsync: {ex.Message}");
        }
    }

    // ---------------------------------------------------------------- polling

    private FaceDetectClient NewClient() => new(ReadConfig().ResolveServerUri());

    private async Task RunOnServerAsync(string what, Func<FaceDetectClient, Task<string>> action)
    {
        AutomatonDebug.Log($"FaceDetectViewModel.RunOnServerAsync: Entry - {what}");
        IsBusy = true;
        try
        {
            using var client = NewClient();
            ActionStatus = await Task.Run(() => action(client)).ConfigureAwait(true);
            AutomatonDebug.Log($"FaceDetectViewModel.RunOnServerAsync: Exit - {what}: {ActionStatus}");
        }
        catch (Exception ex)
        {
            ActionStatus = $"Could not {what}: {ex.Message}";
            AutomatonDebug.LogWarning($"FaceDetectViewModel.RunOnServerAsync: {what} failed - {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            IsBusy = false;
            await RefreshStatusAsync().ConfigureAwait(true);
        }
    }

    public async Task RefreshStatusAsync()
    {
        if (Interlocked.Exchange(ref _statusBusy, 1) == 1)
        {
            return;
        }

        try
        {
            using var client = NewClient();
            var health = await client.GetHealthAsync().ConfigureAwait(true);
            IsStartedHere = _launcher.ReadLiveState() != null;
            if (health == null)
            {
                IsServerUp = false;
                IsReady = false;
                IsCameraRunning = false;
                ServerStatus = IsStartedHere ? "Starting..." : "Stopped";
                CameraStatus = string.Empty;
            }
            else
            {
                var status = await client.GetStatusAsync().ConfigureAwait(true);
                IsServerUp = true;
                IsReady = status.Ready;
                IsCameraRunning = status.CameraRunning;
                ServerStatus = status.Ready
                    ? $"Running{(IsStartedHere ? string.Empty : " (not started by Automaton)")} - people on {status.YoloDevice}, faces on {status.FaceDevice}, {status.Registered} registered"
                    : status.Loading ? "Running - loading the models..." : $"Running - models failed: {status.Error}";
                CameraStatus = status.CameraRunning
                    ? $"Camera {status.CameraIndex} on, {status.Fps:0.#} fps"
                    : string.IsNullOrWhiteSpace(status.Error) ? "Camera off" : $"Camera off - {status.Error}";

                if (status.CameraRunning && _visible)
                {
                    var detections = await client.GetDetectionsAsync().ConfigureAwait(true);
                    DetectionText = FaceDetectTool.DescribeDetections(detections);
                }
            }

            LogTail = TailLines(_launcher.ReadLogTail(4000), 12);
        }
        catch (Exception ex)
        {
            ServerStatus = $"Could not check: {ex.Message}";
            AutomatonDebug.LogWarning($"FaceDetectViewModel.RefreshStatusAsync: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _statusBusy, 0);
            UpdateFrameTimer();
            NotifyCommands();
        }
    }

    private void UpdateFrameTimer()
    {
        if (_visible && IsCameraRunning && !_disposed)
        {
            _frameTimer.Start();
        }
        else
        {
            _frameTimer.Stop();
        }
    }

    private void NotifyCommands()
    {
        StartServerCommand.NotifyCanExecuteChanged();
        StopServerCommand.NotifyCanExecuteChanged();
        StartCameraCommand.NotifyCanExecuteChanged();
        StopCameraCommand.NotifyCanExecuteChanged();
        LookCommand.NotifyCanExecuteChanged();
        RegisterCommand.NotifyCanExecuteChanged();
    }

    private async Task RefreshFrameAsync()
    {
        if (!_visible || !IsCameraRunning || Interlocked.Exchange(ref _frameBusy, 1) == 1)
        {
            return;
        }

        try
        {
            using var client = NewClient();
            var frame = await Task.Run(() => client.GetFrameAsync()).ConfigureAwait(true);
            ShowFrame(frame);
        }
        catch (Exception ex)
        {
            AutomatonDebug.Log($"FaceDetectViewModel.RefreshFrameAsync: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _frameBusy, 0);
        }
    }

    private void ShowFrame(byte[]? jpeg)
    {
        if (jpeg == null || jpeg.Length == 0)
        {
            return;
        }

        try
        {
            using var stream = new MemoryStream(jpeg);
            var previous = CameraFrame;
            CameraFrame = new Bitmap(stream);
            HasFrame = true;
            previous?.Dispose();
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"FaceDetectViewModel.ShowFrame: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static string TailLines(string text, int lines)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var all = text.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        return string.Join(Environment.NewLine, all.Skip(Math.Max(0, all.Length - lines)));
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _statusTimer.Stop();
        _frameTimer.Stop();
        CameraFrame?.Dispose();
        AutomatonDebug.Log("FaceDetectViewModel.Dispose: timers stopped (the server is stopped by ModelStudioViewModel's shutdown)");
    }
}
