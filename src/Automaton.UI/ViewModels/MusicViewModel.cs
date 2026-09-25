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
    private readonly DispatcherTimer _monitor;
    private long _logOffset;
    private long _lastLogLength = -1;
    private int _monitorTicks;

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

    /// <summary>new, cover or remix (MUSIC.md §4b).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UsesSource))]
    [NotifyPropertyChangedFor(nameof(UsesNewSongFields))]
    private string _mode = MusicModes.New;

    /// <summary>The song to cover or remix: a library reference or an audio file's full path.</summary>
    [ObservableProperty]
    private string _sourceText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StrengthText))]
    private double _strength = MusicModes.DefaultCoverStrength;

    public IReadOnlyList<string> ModeChoices => MusicModes.All;

    public bool UsesSource => MusicModes.UsesSource(Mode);

    /// <summary>Length, BPM, key and time come from the source in a cover or remix.</summary>
    public bool UsesNewSongFields => !UsesSource;

    public string StrengthText => Strength.ToString("0.00", CultureInfo.InvariantCulture);

    partial void OnModeChanged(string value)
    {
        // Each mode starts from its own sensible strength; the slider still overrides it.
        Strength = MusicModes.DefaultStrength(value);
    }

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
        LoadSettings();
        _monitor = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _monitor.Tick += (_, _) => OnMonitorTick();
        _monitor.Start();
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
            // The desktop ties the server to itself, so even a hard kill of Automaton ends it.
            result = _launcher.Start(config, "desktop", tieToThisProcess: true);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"MusicViewModel.StartServerCoreAsync: Exit - start failed {ex.GetType().Name}: {ex.Message}");
            ServerStatus = $"Could not start: {ex.Message}";
            return;
        }

        if (result.Outcome == MusicServerStartOutcome.NotConfigured)
        {
            ServerStatus = result.Message;
            AutomatonDebug.Log("MusicViewModel.StartServerCoreAsync: Exit - not configured");
            return;
        }

        if (result.Outcome == MusicServerStartOutcome.Started)
        {
            // A new log file: show it from the start.
            _logOffset = 0;
        }

        IsServerStarting = true;
        ServerStatus = result.Outcome == MusicServerStartOutcome.Started ? "Starting…" : result.Message;
        RefreshServerOwnership();

        _readyCts?.Cancel();
        _readyCts?.Dispose();
        _readyCts = new CancellationTokenSource();
        try
        {
            var health = await _launcher.WaitUntilReadyAsync(config, _readyCts.Token);
            ServerStatus = DescribeHealth(health, _launcher.ReadLiveState());
        }
        catch (OperationCanceledException)
        {
            AutomatonDebug.Log("MusicViewModel.StartServerCoreAsync: readiness wait cancelled (Stop pressed)");
        }
        finally
        {
            IsServerStarting = false;
            RefreshServerOwnership();
        }

        AutomatonDebug.Log($"MusicViewModel.StartServerCoreAsync: Exit - {ServerStatus}");
    }

    [RelayCommand]
    private void StopServer()
    {
        AutomatonDebug.Log("MusicViewModel.StopServer: Entry");
        _readyCts?.Cancel();
        if (!_launcher.Stop())
        {
            ServerStatus = "Automaton did not start the server that is running (or none is), so there is nothing for it to stop.";
            _ = RefreshServerStatusAsync();
            return;
        }

        ServerStatus = "Stopped";
        RefreshServerOwnership();
        AutomatonDebug.Log("MusicViewModel.StopServer: Exit - stopped");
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

        var ours = _launcher.ReadLiveState();
        if (health == null)
        {
            _ = MusicServerLauncher.Plan(config, out var problem);
            ServerStatus = ours != null
                ? "Starting…"
                : problem.Length > 0 ? $"Not running. {problem}" : "Not running. Press Start.";
        }
        else
        {
            ServerStatus = DescribeHealth(health, ours);
        }

        IsServerStartedHere = ours != null;
        AutomatonDebug.Log($"MusicViewModel.RefreshServerStatusAsync: Exit - {ServerStatus}");
    }

    /// <summary>Hides what the log holds so far; new lines still appear.</summary>
    [RelayCommand]
    private void ClearLog()
    {
        _logOffset = _launcher.LogLength();
        ServerLog = string.Empty;
    }

    private static string DescribeHealth(MusicServerHealth? health, DetachedServerState? ours)
    {
        if (health == null)
        {
            return "The server did not come up - see the log below.";
        }

        var owner = ours == null
            ? " (started outside Automaton)"
            : ours.StartedBy == "desktop" ? string.Empty : $" (started by a {ours.StartedBy})";
        return health.ModelsInitialized
            ? $"Ready{owner} - {health.LoadedModel} loaded"
            : $"Ready{owner} - models load with the first song";
    }

    private void RefreshServerOwnership()
    {
        IsServerStartedHere = _launcher.ReadLiveState() != null;
    }

    /// <summary>
    /// Twice a second while the page exists: shows new server log lines, and every few seconds
    /// re-reads who is running the server, since a chat's music_control can start or stop it.
    /// </summary>
    private void OnMonitorTick()
    {
        if (_disposed)
        {
            return;
        }

        var length = _launcher.LogLength();
        if (length < _logOffset)
        {
            // A new server rotated the log.
            _logOffset = 0;
        }

        if (length != _lastLogLength)
        {
            _lastLogLength = length;
            ServerLog = _launcher.ReadLogTail(MaxLogChars, _logOffset);
        }

        if (++_monitorTicks % 10 != 0 || IsServerStarting)
        {
            return;
        }

        var startedHere = _launcher.ReadLiveState() != null;
        if (startedHere != IsServerStartedHere)
        {
            AutomatonDebug.Log($"MusicViewModel.OnMonitorTick: Automaton-started server is now {(startedHere ? "running" : "gone")}; refreshing");
            _ = RefreshServerStatusAsync();
        }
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
        var mode = MusicModes.Normalise(Mode);
        MusicSource? source = null;
        if (MusicModes.UsesSource(mode))
        {
            try
            {
                source = new MusicLibrary(config.ResolveOutputFolder()).ResolveSource(SourceText);
            }
            catch (Exception ex) when (ex is ArgumentException or FileNotFoundException)
            {
                GenerateStatus = ex.Message;
                AutomatonDebug.Log($"MusicViewModel.Generate: Exit - source not usable: {ex.Message}");
                return;
            }
        }

        // A cover with no lyrics given reuses a library song's own, so its vocals are kept;
        // Instrumental drops them on purpose.
        var lyrics = Instrumental
            ? (source != null ? "[Instrumental]" : string.Empty)
            : Lyrics.Trim().Length > 0 ? Lyrics.Trim() : source?.Lyrics ?? string.Empty;
        var title = Title.Trim().Length > 0 || source == null ? Title.Trim() : $"{source.Title} ({mode})";

        var request = new MusicRequest
        {
            Prompt = Prompt.Trim(),
            Lyrics = lyrics,
            Title = title,
            Mode = mode,
            SourceAudioPath = source?.FilePath ?? string.Empty,
            SourceTitle = source?.Title ?? string.Empty,
            Strength = source != null ? Math.Clamp(Strength, 0, 1) : null,
            DurationSeconds = source?.DurationSeconds ?? duration,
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
    /// <summary>Sets Create up to cover this song: keep it, restyle it.</summary>
    [RelayCommand]
    private void CoverSong(SongViewModel? song) => StartFromSong(song, MusicModes.Cover);

    /// <summary>Sets Create up to remix this song: a looser take on it.</summary>
    [RelayCommand]
    private void RemixSong(SongViewModel? song) => StartFromSong(song, MusicModes.Remix);

    private void StartFromSong(SongViewModel? song, string mode)
    {
        if (song == null)
        {
            return;
        }

        AutomatonDebug.Log($"MusicViewModel.StartFromSong: {mode} of {song.FileName}");
        Mode = mode;
        SourceText = song.FilePath;
        Title = string.Empty;
        Lyrics = song.Lyrics;
        Instrumental = song.Song?.HasSidecar == true && song.Song.Info.IsInstrumental;
        GenerateStatus = $"Ready to {mode} \"{song.Title}\": describe the new style above, then Generate.";
    }

    /// <summary>Sets the source to a file picked on disk (from the view's file picker).</summary>
    public void UseSourceFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        AutomatonDebug.Log($"MusicViewModel.UseSourceFile: {path}");
        SourceText = path;
        if (!UsesSource)
        {
            Mode = MusicModes.Cover;
        }
    }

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
        AutomatonDebug.Log($"MusicViewModel.Dispose: server started by Automaton={_launcher.ReadLiveState() != null}");
        _monitor.Stop();
        _generateCts?.Cancel();
        _readyCts?.Cancel();
        _watcher?.Dispose();
        _refreshDebounce?.Stop();
        _launcher.Stop();
        SongPlayer.Shared.Stop();
    }
}
