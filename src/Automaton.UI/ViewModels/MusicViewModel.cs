using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Automaton.Core.Models;
using Automaton.Core.Music;
using Automaton.Core.Services;
using Automaton.UI.Models;
using Automaton.UI.Services;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Automaton.UI.ViewModels;

/// <summary>
/// The Music page (MUSIC.md §7): the ACE-Step server's settings and Start/Stop, a form that makes
/// songs by hand, and the library of every song made - here or by a chat's generate_music.
///
/// Settings save the moment they change, into a freshly loaded AppConfig with only the music
/// section touched, so this page never overwrites what Settings or another process just saved.
/// </summary>
public partial class MusicViewModel : ObservableObject, IDisposable
{
    private const int MaxLogChars = 100_000;

    private readonly IConfigService _configService;
    private readonly MusicServerLauncher _launcher = new();
    private readonly StringBuilder _log = new();
    private readonly object _logLock = new();

    private FileSystemWatcher? _watcher;
    private DispatcherTimer? _refreshDebounce;
    private CancellationTokenSource? _generateCts;
    private CancellationTokenSource? _readyCts;
    private bool _loading;
    private bool _disposed;

    // ----- Server settings -----

    [ObservableProperty]
    private bool _offerToChats;

    [ObservableProperty]
    private string _repoFolder = string.Empty;

    [ObservableProperty]
    private string _gpu = string.Empty;

    [ObservableProperty]
    private string _serverUrl = MusicConfig.DefaultServerUrl;

    [ObservableProperty]
    private bool _autoStart;

    [ObservableProperty]
    private bool _loadModelsAtStart;

    [ObservableProperty]
    private string _outputFolder = string.Empty;

    [ObservableProperty]
    private bool _thinking = true;

    [ObservableProperty]
    private string _audioFormat = MusicConfig.DefaultAudioFormat;

    // ----- Server state -----

    [ObservableProperty]
    private string _serverStatus = "Not checked yet";

    [ObservableProperty]
    private bool _isServerStartedHere;

    [ObservableProperty]
    private bool _isServerStarting;

    [ObservableProperty]
    private string _serverLog = string.Empty;

    // ----- Create -----

    [ObservableProperty]
    private string _title = string.Empty;

    [ObservableProperty]
    private string _prompt = string.Empty;

    [ObservableProperty]
    private string _lyrics = string.Empty;

    [ObservableProperty]
    private bool _instrumental;

    [ObservableProperty]
    private string _durationText = string.Empty;

    [ObservableProperty]
    private string _bpmText = string.Empty;

    [ObservableProperty]
    private string _key = string.Empty;

    [ObservableProperty]
    private string _timeSignature = string.Empty;

    [ObservableProperty]
    private string _seedText = string.Empty;

    [ObservableProperty]
    private int _variations = 1;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(GenerateCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelGenerateCommand))]
    private bool _isGenerating;

    [ObservableProperty]
    private double _progressValue;

    [ObservableProperty]
    private bool _isProgressIndeterminate;

    [ObservableProperty]
    private string _generateStatus = string.Empty;

    // ----- Library -----

    [ObservableProperty]
    private string _libraryStatus = string.Empty;

    public MusicViewModel(IConfigService configService)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        AutomatonDebug.Log("MusicViewModel: Entry - building the Music page");
        _launcher.OutputReceived += OnServerOutput;
        _launcher.Exited += OnServerExited;
        LoadSettings();
        AutomatonDebug.Log("MusicViewModel: Exit");
    }

    public ObservableCollection<SongViewModel> Songs { get; } = [];

    public IReadOnlyList<int> VariationChoices { get; } = [1, 2, 3, 4];

    public IReadOnlyList<string> TimeSignatureChoices { get; } = ["", "4/4", "3/4", "2/4", "6/8"];

    public IReadOnlyList<string> AudioFormatChoices => MusicConfig.AudioFormats;

    public string ResolvedOutputFolder => CurrentMusicConfig().ResolveOutputFolder();

    public string ResolvedRepoFolder => CurrentMusicConfig().ResolveRepoFolder() ?? "(not found)";

    /// <summary>Loads the page's data: server health and the library. Safe to call again.</summary>
    public async Task LoadAsync()
    {
        AutomatonDebug.Log("MusicViewModel.LoadAsync: Entry");
        RefreshLibrary();
        WatchOutputFolder();
        await RefreshServerStatusAsync();
        AutomatonDebug.Log("MusicViewModel.LoadAsync: Exit");
    }

    /// <summary>Starts the server at app launch when Auto start is ticked.</summary>
    public async Task AutoStartAsync()
    {
        var config = CurrentMusicConfig();
        AutomatonDebug.Log($"MusicViewModel.AutoStartAsync: Entry - autoStart={config.AutoStart}");
        if (!config.AutoStart)
        {
            AutomatonDebug.Log("MusicViewModel.AutoStartAsync: Exit - auto start is off");
            return;
        }

        await StartServerCoreAsync(config);
        AutomatonDebug.Log("MusicViewModel.AutoStartAsync: Exit");
    }

    // =====================================================================
    // Settings
    // =====================================================================

    private void LoadSettings()
    {
        var music = CurrentMusicConfig();
        _loading = true;
        try
        {
            OfferToChats = music.Enabled;
            RepoFolder = music.RepoFolder;
            Gpu = music.Gpu;
            ServerUrl = string.IsNullOrWhiteSpace(music.ServerUrl) ? MusicConfig.DefaultServerUrl : music.ServerUrl;
            AutoStart = music.AutoStart;
            LoadModelsAtStart = music.LoadModelsAtStart;
            OutputFolder = music.OutputFolder;
            Thinking = music.Thinking;
            AudioFormat = music.ResolveAudioFormat();
        }
        finally
        {
            _loading = false;
        }

        AutomatonDebug.Log($"MusicViewModel.LoadSettings: enabled={music.Enabled}, url={music.ServerUrl}, repo='{music.RepoFolder}' -> '{music.ResolveRepoFolder()}', gpu='{music.Gpu}', autoStart={music.AutoStart}, lazy={!music.LoadModelsAtStart}, output='{music.ResolveOutputFolder()}'");
    }

    private MusicConfig CurrentMusicConfig()
    {
        try
        {
            return _configService.LoadOrCreateConfig().Music ?? new MusicConfig();
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"MusicViewModel.CurrentMusicConfig: could not read the config - {ex.GetType().Name}: {ex.Message}");
            return new MusicConfig();
        }
    }

    /// <summary>Applies one change to a fresh copy of the config and saves it at once.</summary>
    private void SaveMusic(string what, Action<MusicConfig> apply)
    {
        if (_loading)
        {
            return;
        }

        try
        {
            var config = _configService.LoadOrCreateConfig();
            config.Music ??= new MusicConfig();
            apply(config.Music);
            _configService.SaveConfig(config);
            AutomatonDebug.Log($"MusicViewModel.SaveMusic: saved {what}");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"MusicViewModel.SaveMusic: could not save {what} - {ex.GetType().Name}: {ex.Message}");
            AppErrorReporter.Report("Save music settings", ex);
        }
    }

    partial void OnOfferToChatsChanged(bool value) => SaveMusic($"enabled={value}", m => m.Enabled = value);

    partial void OnRepoFolderChanged(string value)
    {
        SaveMusic("repoFolder", m => m.RepoFolder = value?.Trim() ?? string.Empty);
        OnPropertyChanged(nameof(ResolvedRepoFolder));
    }

    partial void OnGpuChanged(string value) => SaveMusic($"gpu='{value}'", m => m.Gpu = value?.Trim() ?? string.Empty);

    partial void OnServerUrlChanged(string value) => SaveMusic($"serverUrl='{value}'", m => m.ServerUrl = value?.Trim() ?? string.Empty);

    partial void OnAutoStartChanged(bool value) => SaveMusic($"autoStart={value}", m => m.AutoStart = value);

    partial void OnLoadModelsAtStartChanged(bool value) => SaveMusic($"loadModelsAtStart={value}", m => m.LoadModelsAtStart = value);

    partial void OnThinkingChanged(bool value) => SaveMusic($"thinking={value}", m => m.Thinking = value);

    partial void OnAudioFormatChanged(string value) =>
        SaveMusic($"audioFormat={value}", m => m.AudioFormat = MusicConfig.NormaliseAudioFormat(value));

    partial void OnOutputFolderChanged(string value)
    {
        SaveMusic("outputFolder", m => m.OutputFolder = value?.Trim() ?? string.Empty);
        OnPropertyChanged(nameof(ResolvedOutputFolder));
        if (!_loading)
        {
            WatchOutputFolder();
            RefreshLibrary();
        }
    }

    // =====================================================================
    // Server
    // =====================================================================

    [RelayCommand]
    private async Task StartServer()
    {
        await StartServerCoreAsync(CurrentMusicConfig());
    }

    private async Task StartServerCoreAsync(MusicConfig config)
    {
        AutomatonDebug.Log("MusicViewModel.StartServerCoreAsync: Entry");
        if (IsServerStarting)
        {
            AutomatonDebug.Log("MusicViewModel.StartServerCoreAsync: Exit - already starting");
            return;
        }

        MusicServerStartResult result;
        try
        {
            result = _launcher.Start(config);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"MusicViewModel.StartServerCoreAsync: Exit - start failed {ex.GetType().Name}: {ex.Message}");
            ServerStatus = $"Could not start: {ex.Message}";
            AppendLog($"[Automaton] Could not start the music server: {ex.Message}");
            return;
        }

        AppendLog($"[Automaton] {result.Message}");
        if (result.Outcome == MusicServerStartOutcome.NotConfigured)
        {
            ServerStatus = result.Message;
            AutomatonDebug.Log("MusicViewModel.StartServerCoreAsync: Exit - not configured");
            return;
        }

        IsServerStartedHere = result.Outcome == MusicServerStartOutcome.Started;
        IsServerStarting = true;
        ServerStatus = result.Outcome == MusicServerStartOutcome.Started
            ? "Starting…"
            : "Already running (started elsewhere); checking…";

        _readyCts?.Cancel();
        _readyCts?.Dispose();
        _readyCts = new CancellationTokenSource();
        try
        {
            var health = await _launcher.WaitUntilReadyAsync(config, _readyCts.Token);
            ServerStatus = DescribeHealth(health, startedHere: IsServerStartedHere);
        }
        catch (OperationCanceledException)
        {
            AutomatonDebug.Log("MusicViewModel.StartServerCoreAsync: readiness wait cancelled (Stop pressed)");
        }
        finally
        {
            IsServerStarting = false;
        }

        AutomatonDebug.Log($"MusicViewModel.StartServerCoreAsync: Exit - {ServerStatus}");
    }

    [RelayCommand]
    private void StopServer()
    {
        AutomatonDebug.Log($"MusicViewModel.StopServer: startedHere={IsServerStartedHere}");
        _readyCts?.Cancel();
        if (!_launcher.IsRunning)
        {
            ServerStatus = "Automaton did not start the server that is running, so it cannot stop it.";
            _ = RefreshServerStatusAsync();
            return;
        }

        _launcher.Stop();
        IsServerStartedHere = false;
        ServerStatus = "Stopped";
        AppendLog("[Automaton] Stopped the music server.");
    }

    [RelayCommand]
    private async Task RefreshServerStatusAsync()
    {
        var config = CurrentMusicConfig();
        AutomatonDebug.Log($"MusicViewModel.RefreshServerStatusAsync: Entry - {config.ResolveServerUri()}");
        MusicServerHealth? health;
        using (var client = new AceStepClient(config.ResolveServerUri(), config.ApiKey))
        {
            health = await client.GetHealthAsync(CancellationToken.None);
        }

        if (health == null)
        {
            _ = MusicServerLauncher.Plan(config, out var problem);
            ServerStatus = problem.Length > 0
                ? $"Not running. {problem}"
                : "Not running. Press Start.";
        }
        else
        {
            ServerStatus = DescribeHealth(health, startedHere: _launcher.IsRunning);
        }

        AutomatonDebug.Log($"MusicViewModel.RefreshServerStatusAsync: Exit - {ServerStatus}");
    }

    [RelayCommand]
    private void ClearLog()
    {
        lock (_logLock)
        {
            _log.Clear();
        }

        ServerLog = string.Empty;
    }

    private static string DescribeHealth(MusicServerHealth? health, bool startedHere)
    {
        if (health == null)
        {
            return "The server did not come up - see the log below.";
        }

        var owner = startedHere ? string.Empty : " (started outside this window)";
        return health.ModelsInitialized
            ? $"Ready{owner} - {health.LoadedModel} loaded"
            : $"Ready{owner} - models load with the first song";
    }

    private void OnServerOutput(string line)
    {
        AppendLog(line);
    }

    private void OnServerExited(int code)
    {
        AutomatonDebug.Log($"MusicViewModel.OnServerExited: code={code}");
        AppendLog($"[Automaton] The music server exited (code {code}).");
        Dispatcher.UIThread.Post(() =>
        {
            IsServerStartedHere = false;
            if (!IsServerStarting)
            {
                ServerStatus = $"Stopped (exit code {code})";
            }
        });
    }

    private void AppendLog(string line)
    {
        string text;
        lock (_logLock)
        {
            _log.AppendLine(line);
            if (_log.Length > MaxLogChars)
            {
                _log.Remove(0, _log.Length - MaxLogChars);
            }

            text = _log.ToString();
        }

        Dispatcher.UIThread.Post(() => ServerLog = text);
    }

    // =====================================================================
    // Create
    // =====================================================================

    private bool CanGenerate() => !IsGenerating;

    [RelayCommand(CanExecute = nameof(CanGenerate))]
    private async Task Generate()
    {
        AutomatonDebug.Log($"MusicViewModel.Generate: Entry - title='{Title}', prompt={Prompt.Length} chars, lyrics={Lyrics.Length} chars, instrumental={Instrumental}");
        if (string.IsNullOrWhiteSpace(Prompt))
        {
            GenerateStatus = "Describe the style first (genre, instruments, mood, voice).";
            AutomatonDebug.Log("MusicViewModel.Generate: Exit - no prompt");
            return;
        }

        if (!TryReadNumber(DurationText, "Length", MusicRequest.MinDurationSeconds, MusicRequest.MaxDurationSeconds, out var duration) ||
            !TryReadNumber(BpmText, "BPM", 30, 300, out var bpm) ||
            !TryReadSeed(out var seed))
        {
            AutomatonDebug.Log($"MusicViewModel.Generate: Exit - invalid input: {GenerateStatus}");
            return;
        }

        var config = CurrentMusicConfig();
        var request = new MusicRequest
        {
            Prompt = Prompt.Trim(),
            Lyrics = Instrumental ? string.Empty : Lyrics.Trim(),
            Title = Title.Trim(),
            DurationSeconds = duration,
            Bpm = bpm == null ? null : (int)Math.Round(bpm.Value),
            Key = Key.Trim(),
            TimeSignature = TimeSignature ?? string.Empty,
            Seed = seed,
            Variations = Math.Clamp(Variations, 1, MusicRequest.MaxVariations),
            Thinking = config.Thinking,
            InferenceSteps = config.InferenceSteps > 0 ? config.InferenceSteps : MusicConfig.DefaultInferenceSteps,
            Model = config.Model ?? string.Empty,
            AudioFormat = config.ResolveAudioFormat()
        };

        IsGenerating = true;
        ProgressValue = 0;
        IsProgressIndeterminate = true;
        GenerateStatus = "Starting…";
        _generateCts?.Dispose();
        _generateCts = new CancellationTokenSource();
        var service = MusicGenerationService.Create(config, out var client);
        try
        {
            using (client)
            {
                var result = await service.GenerateAsync(request, OnGenerateProgress, _generateCts.Token);
                GenerateStatus = result.Songs.Count == 1
                    ? $"Made \"{result.Songs[0].DisplayTitle}\" in {result.Elapsed:m\\:ss}."
                    : $"Made {result.Songs.Count} songs in {result.Elapsed:m\\:ss}.";
                RefreshLibrary();
                if (result.Songs.Count > 0)
                {
                    SongPlayer.Shared.Play(result.Songs[0].FilePath);
                }
            }
        }
        catch (OperationCanceledException) when (_generateCts.IsCancellationRequested)
        {
            GenerateStatus = "Cancelled. (The server finishes the song it was making, but it is not saved.)";
            AutomatonDebug.Log("MusicViewModel.Generate: cancelled");
        }
        catch (Exception ex)
        {
            GenerateStatus = ex.Message;
            AutomatonDebug.LogError($"MusicViewModel.Generate: failed {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            IsGenerating = false;
            IsProgressIndeterminate = false;
            ProgressValue = 0;
            _ = RefreshServerStatusAsync();
        }

        AutomatonDebug.Log($"MusicViewModel.Generate: Exit - {GenerateStatus}");
    }

    private bool CanCancelGenerate() => IsGenerating;

    [RelayCommand(CanExecute = nameof(CanCancelGenerate))]
    private void CancelGenerate()
    {
        AutomatonDebug.Log("MusicViewModel.CancelGenerate");
        _generateCts?.Cancel();
    }

    private void OnGenerateProgress(MusicProgress progress)
    {
        Dispatcher.UIThread.Post(() =>
        {
            GenerateStatus = progress.Text;
            if (progress.Fraction is { } fraction && fraction > 0)
            {
                IsProgressIndeterminate = false;
                ProgressValue = Math.Clamp(fraction * 100, 0, 100);
            }
            else
            {
                IsProgressIndeterminate = true;
            }
        });
    }

    private bool TryReadNumber(string text, string label, double min, double max, out double? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        if (!double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.CurrentCulture, out var parsed) &&
            !double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out parsed))
        {
            GenerateStatus = $"{label} must be a number.";
            return false;
        }

        if (parsed < min || parsed > max)
        {
            GenerateStatus = $"{label} must be between {min} and {max}.";
            return false;
        }

        value = parsed;
        return true;
    }

    private bool TryReadSeed(out long? seed)
    {
        seed = null;
        if (string.IsNullOrWhiteSpace(SeedText))
        {
            return true;
        }

        if (!long.TryParse(SeedText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) || parsed < 0)
        {
            GenerateStatus = "Seed must be a whole number, 0 or more (or empty for a random one).";
            return false;
        }

        seed = parsed;
        return true;
    }

    // =====================================================================
    // Library
    // =====================================================================

    [RelayCommand]
    private void RefreshLibrary()
    {
        var folder = CurrentMusicConfig().ResolveOutputFolder();
        AutomatonDebug.Log($"MusicViewModel.RefreshLibrary: Entry - {folder}");
        IReadOnlyList<MusicSong> songs;
        try
        {
            songs = new MusicLibrary(folder).List();
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"MusicViewModel.RefreshLibrary: Exit - could not list {folder}: {ex.GetType().Name}: {ex.Message}");
            LibraryStatus = $"Could not read {folder}: {ex.Message}";
            return;
        }

        Songs.Clear();
        foreach (var song in songs)
        {
            Songs.Add(new SongViewModel(song));
        }

        LibraryStatus = songs.Count == 0
            ? $"No songs yet. They are saved in {folder}."
            : $"{songs.Count} song(s) in {folder}";
        AutomatonDebug.Log($"MusicViewModel.RefreshLibrary: Exit - {songs.Count} song(s)");
    }

    [RelayCommand]
    private void DeleteSong(SongViewModel? song)
    {
        if (song == null)
        {
            return;
        }

        if (!song.IsConfirmingDelete)
        {
            // First click arms it; it disarms by itself, like the calendar's Delete.
            song.IsConfirmingDelete = true;
            DispatcherTimer.RunOnce(() => song.IsConfirmingDelete = false, TimeSpan.FromSeconds(5));
            AutomatonDebug.Log($"MusicViewModel.DeleteSong: armed for {song.FilePath}");
            return;
        }

        AutomatonDebug.Log($"MusicViewModel.DeleteSong: Entry - {song.FilePath}");
        try
        {
            SongPlayer.Shared.Release(song.FilePath);
            var library = new MusicLibrary(CurrentMusicConfig().ResolveOutputFolder());
            if (!library.Delete(song.FilePath))
            {
                LibraryStatus = $"{song.FileName} was not deleted (it is gone already, or outside the music folder).";
            }

            Songs.Remove(song);
            AutomatonDebug.Log($"MusicViewModel.DeleteSong: Exit - removed {song.FileName}");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"MusicViewModel.DeleteSong: failed {ex.GetType().Name}: {ex.Message}");
            AppErrorReporter.Report("Delete song", ex);
        }
    }

    /// <summary>Copies a song's inputs into the Create form, to make another like it.</summary>
    [RelayCommand]
    private void UseSettings(SongViewModel? song)
    {
        if (song?.Song == null)
        {
            return;
        }

        var info = song.Song.Info;
        AutomatonDebug.Log($"MusicViewModel.UseSettings: from {song.FileName}");
        Title = info.Title;
        Prompt = info.Prompt;
        Lyrics = info.Lyrics;
        Instrumental = info.IsInstrumental && song.Song.HasSidecar;
        DurationText = info.DurationSeconds is > 0 ? Math.Round(info.DurationSeconds.Value).ToString(CultureInfo.InvariantCulture) : string.Empty;
        BpmText = info.Bpm is > 0 ? info.Bpm.Value.ToString(CultureInfo.InvariantCulture) : string.Empty;
        Key = info.Key;
        TimeSignature = string.IsNullOrWhiteSpace(info.TimeSignature) ? string.Empty
            : info.TimeSignature.Contains('/') ? info.TimeSignature
            : info.TimeSignature == "6" ? "6/8" : $"{info.TimeSignature}/4";
        SeedText = info.Seed?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        GenerateStatus = $"Settings copied from \"{song.Title}\".";
    }

    [RelayCommand]
    private void OpenOutputFolder()
    {
        var folder = CurrentMusicConfig().ResolveOutputFolder();
        AutomatonDebug.Log($"MusicViewModel.OpenOutputFolder: {folder}");
        try
        {
            Directory.CreateDirectory(folder);
            Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppErrorReporter.Report("Open music folder", ex);
        }
    }

    /// <summary>Refreshes the library when a song lands from a chat, a moment after the files settle.</summary>
    private void WatchOutputFolder()
    {
        var folder = CurrentMusicConfig().ResolveOutputFolder();
        _watcher?.Dispose();
        _watcher = null;
        try
        {
            Directory.CreateDirectory(folder);
            var watcher = new FileSystemWatcher(folder, "*.json")
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite,
                IncludeSubdirectories = false
            };
            watcher.Created += (_, _) => ScheduleRefresh();
            watcher.Renamed += (_, _) => ScheduleRefresh();
            watcher.Deleted += (_, _) => ScheduleRefresh();
            watcher.EnableRaisingEvents = true;
            _watcher = watcher;
            AutomatonDebug.Log($"MusicViewModel.WatchOutputFolder: watching {folder}");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"MusicViewModel.WatchOutputFolder: cannot watch {folder} - {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void ScheduleRefresh()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed)
            {
                return;
            }

            _refreshDebounce ??= CreateDebounce();
            _refreshDebounce.Stop();
            _refreshDebounce.Start();
        });
    }

    private DispatcherTimer CreateDebounce()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(750) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            AutomatonDebug.Log("MusicViewModel: the music folder changed; refreshing the library");
            RefreshLibrary();
        };
        return timer;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        AutomatonDebug.Log($"MusicViewModel.Dispose: server started here={_launcher.IsRunning}");
        _generateCts?.Cancel();
        _readyCts?.Cancel();
        _watcher?.Dispose();
        _refreshDebounce?.Stop();
        _launcher.OutputReceived -= OnServerOutput;
        _launcher.Exited -= OnServerExited;
        _launcher.Dispose();
        SongPlayer.Shared.Stop();
    }
}
