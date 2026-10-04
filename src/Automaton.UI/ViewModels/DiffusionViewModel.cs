using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using Automaton.Core.ModelStudio;
using Automaton.Core.Services;
using Automaton.UI.Services;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Automaton.UI.ViewModels;

/// <summary>
/// The Images tab: generate images and video locally with stable-diffusion.cpp.
///
/// The third sibling of Launch and Download, and shaped like them on purpose - a model
/// root, a list, a settings pane, a log - because it answers the same questions about a
/// different kind of model. What it does not share is the idea of a running server:
/// sd-cli is a batch job, so this tab has a Generate button where Launch has Start/Stop,
/// and no state to keep between runs.
///
/// Settings are per model and saved on change. A diffusion model that wants 4 steps at
/// CFG 1 and one that wants 30 at CFG 7 are both normal, and carrying one model's numbers
/// over to the next is how you get a black image and no idea why.
/// </summary>
public sealed partial class DiffusionViewModel : ObservableObject, IDisposable
{
    private readonly ModelStudioConfigService _configService;
    private readonly ModelStudioConfig _config;
    private readonly DiffusionModelScanner _scanner = new();
    private readonly SdCliCommandBuilder _commandBuilder = new();
    private readonly SdCliRunner _runner = new();
    private readonly StringBuilder _log = new();

    private CancellationTokenSource? _generateCts;

    /// <summary>
    /// True while the selected model's saved settings are being loaded into the fields.
    /// Each assignment raises a change notification, and without this every one of them
    /// would save the half-populated form back over the model's stored settings.
    /// </summary>
    private bool _loadingSettings;

    private bool _disposed;

    public ObservableCollection<DiffusionModelEntry> Models { get; } = [];

    /// <summary>Populated from the binary's own help text; see <see cref="SdCliCapabilities"/>.</summary>
    public ObservableCollection<string> Samplers { get; } = [];
    public ObservableCollection<string> Schedulers { get; } = [];

    /// <summary>Images produced by the last run, newest first.</summary>
    public ObservableCollection<GeneratedItem> Results { get; } = [];

    [ObservableProperty] private DiffusionModelEntry? selectedModel;
    [ObservableProperty] private GeneratedItem? selectedResult;

    [ObservableProperty] private string sdCliPath = string.Empty;
    [ObservableProperty] private string modelRoot = string.Empty;
    [ObservableProperty] private string outputDir = string.Empty;

    [ObservableProperty] private string prompt = string.Empty;
    [ObservableProperty] private string negativePrompt = string.Empty;
    [ObservableProperty] private string initImagePath = string.Empty;

    [ObservableProperty] private int steps = 20;
    [ObservableProperty] private double cfgScale = 7.0;
    [ObservableProperty] private string samplingMethod = string.Empty;
    [ObservableProperty] private string scheduler = string.Empty;
    [ObservableProperty] private int width = 512;
    [ObservableProperty] private int height = 512;
    [ObservableProperty] private long seed = -1;
    [ObservableProperty] private int batchCount = 1;
    [ObservableProperty] private bool diffusionFlashAttention = true;
    [ObservableProperty] private bool offloadToCpu;
    [ObservableProperty] private bool vaeTiling;
    [ObservableProperty] private int threads;
    [ObservableProperty] private string extraArgs = string.Empty;

    [ObservableProperty] private int videoFrames = 33;
    [ObservableProperty] private int fps = 16;
    [ObservableProperty] private double flowShift = 3.0;
    [ObservableProperty] private int highNoiseSteps = 8;
    [ObservableProperty] private double highNoiseCfgScale = 3.5;

    /// <summary>True when the user asked for video rather than a still.</summary>
    [ObservableProperty] private bool generateVideo;

    [ObservableProperty] private string statusText = "Idle";
    [ObservableProperty] private string logText = string.Empty;
    [ObservableProperty] private string commandPreview = string.Empty;
    [ObservableProperty] private string capabilityText = "sd-cli not configured.";
    [ObservableProperty] private double progressValue;
    [ObservableProperty] private bool isGenerating;

    public DiffusionViewModel(ModelStudioConfigService configService, ModelStudioConfig config)
    {
        AutomatonDebug.LogInfo("DiffusionViewModel: Constructor entry");

        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _config.SdGenerationConfigs ??= [];

        ShowConfig();

        _runner.OutputReceived += line => Dispatcher.UIThread.Post(() => Log(line));
        _runner.ProgressChanged += OnProgress;

        AutomatonDebug.LogInfo("DiffusionViewModel: Constructor exit");
    }

    /// <summary>Whether the selected model can produce video at all.</summary>
    public bool CanGenerateVideo => SelectedModel?.SupportsVideo == true;

    /// <summary>Why the selected model cannot run, or empty when it can.</summary>
    public string MissingText
    {
        get
        {
            if (SelectedModel is null)
            {
                return string.Empty;
            }

            var missing = SelectedModel.MissingRequirements();
            return missing.Count == 0
                ? string.Empty
                : $"Missing: {string.Join(", ", missing)}. Put the file under the model root and rescan.";
        }
    }

    /// <summary>The companion files resolved for the selection, for the details pane.</summary>
    public string ComponentsText
    {
        get
        {
            if (SelectedModel is null)
            {
                return "Select a model to see its details.";
            }

            var entry = SelectedModel;
            var lines = new List<string>
            {
                $"Family:  {entry.FamilyDisplay}",
                $"Model:   {entry.Model.Name}  ({entry.Model.SizeDisplay})"
            };

            if (entry.IsCheckpoint)
            {
                lines.Add(string.Empty);
                lines.Add("All-in-one checkpoint: VAE and text encoders are built in.");
                return string.Join(Environment.NewLine, lines);
            }

            if (entry.HighNoiseModel is not null)
            {
                lines.Add($"High noise: {entry.HighNoiseModel.Name}  ({entry.HighNoiseModel.SizeDisplay})");
            }

            lines.Add($"VAE:     {entry.Vae?.Name ?? "(none found)"}");
            if (entry.Family == DiffusionFamily.MiniMaxH3)
            {
                lines.Add($"Text encoder: {entry.Llm?.Name ?? "(none found)"}");
                lines.Add($"Audio VAE: {entry.AudioVae?.Name ?? "(none found - the video will be silent)"}");
                return string.Join(Environment.NewLine, lines);
            }

            lines.Add($"T5:      {entry.T5?.Name ?? "(none found)"}");

            if (entry.ClipL is not null) lines.Add($"clip_l:  {entry.ClipL.Name}");
            if (entry.ClipG is not null) lines.Add($"clip_g:  {entry.ClipG.Name}");
            if (entry.ClipVision is not null) lines.Add($"clip_vision: {entry.ClipVision.Name}");

            return string.Join(Environment.NewLine, lines);
        }
    }

    /// <summary>
    /// Scans the model root and probes the binary.
    ///
    /// Called by the view when the tab is first shown rather than from the constructor:
    /// the root can hold hundreds of gigabytes across thousands of files, and doing that
    /// walk while the window is still being built stalls the whole app.
    /// </summary>
    public async Task LoadAsync()
    {
        await ProbeAsync();
        await RescanAsync();
    }

    [RelayCommand]
    private async Task Rescan()
    {
        await RescanAsync();
    }

    private async Task RescanAsync()
    {
        if (string.IsNullOrWhiteSpace(ModelRoot))
        {
            StatusText = "Set a model root to scan for diffusion models.";
            return;
        }

        StatusText = "Scanning...";

        var root = ModelRoot;
        var found = await Task.Run(() => _scanner.ScanModels(root));

        var previousKey = SelectedModel?.Key ?? _config.SdLastModelKey;

        Models.Clear();
        foreach (var entry in found)
        {
            Models.Add(entry);
        }

        SelectedModel = Models.FirstOrDefault(m => m.Key == previousKey) ?? Models.FirstOrDefault();

        var runnable = found.Count(m => m.IsRunnable);
        StatusText = found.Count == 0
            ? $"No diffusion models found under {root}."
            : $"{found.Count} model(s) found, {runnable} ready to run.";

        Log(StatusText);
    }

    /// <summary>Asks the binary what it supports, and fills the dropdowns from the answer.</summary>
    private async Task ProbeAsync()
    {
        var capabilities = await SdCliCapabilities.ProbeAsync(SdCliPath, _config.CudaBin);

        Samplers.Clear();
        Samplers.Add(string.Empty);
        foreach (var sampler in capabilities.Samplers)
        {
            Samplers.Add(sampler);
        }

        Schedulers.Clear();
        Schedulers.Add(string.Empty);
        foreach (var item in capabilities.Schedulers)
        {
            Schedulers.Add(item);
        }

        if (!capabilities.Probed)
        {
            CapabilityText = string.IsNullOrWhiteSpace(SdCliPath)
                ? "sd-cli not set. Browse to the stable-diffusion.cpp executable."
                : $"Could not run '{SdCliPath}'. Sampler list is a built-in fallback.";
            return;
        }

        var version = string.IsNullOrEmpty(capabilities.VersionLine) ? "sd-cli" : capabilities.VersionLine;
        CapabilityText = capabilities.SupportsVideo
            ? $"{version} — {capabilities.Samplers.Count} samplers, video supported."
            : $"{version} — {capabilities.Samplers.Count} samplers, no video support in this build.";
    }

    [RelayCommand]
    private async Task BrowseSdCli()
    {
        var extension = OperatingSystem.IsWindows() ? ".exe" : string.Empty;
        var file = await StoragePickers.PickFileAsync("Choose sd-cli", "Executable", extension, SdCliPath);
        if (file == null)
        {
            return;
        }

        SdCliPath = file;
        SaveSettings();
        await ProbeAsync();
    }

    [RelayCommand]
    private async Task BrowseModelRoot()
    {
        var folder = await StoragePickers.PickFolderAsync("Choose the diffusion model root", ModelRoot);
        if (folder == null)
        {
            return;
        }

        ModelRoot = folder;
        await RescanAsync();
    }

    [RelayCommand]
    private async Task BrowseOutputDir()
    {
        var folder = await StoragePickers.PickFolderAsync("Choose the output folder", OutputDir);
        if (folder == null)
        {
            return;
        }

        OutputDir = folder;
    }

    [RelayCommand]
    private async Task BrowseInitImage()
    {
        var file = await StoragePickers.PickFileAsync("Choose an init image", "Image", ".png", InitImagePath);
        if (file == null)
        {
            return;
        }

        InitImagePath = file;
    }

    [RelayCommand]
    private void ClearInitImage() => InitImagePath = string.Empty;

    /// <summary>
    /// Tries to find sd-cli without asking, starting from the llama-server the Launch tab
    /// already knows about. The two ship side by side often enough to be worth a guess.
    /// </summary>
    [RelayCommand]
    private async Task AutoDetect()
    {
        var found = SdCliCapabilities.TryDiscover(_config.LlamaServer);

        if (string.IsNullOrEmpty(found))
        {
            StatusText = "Could not find sd-cli automatically. Browse to it instead.";
            return;
        }

        SdCliPath = found;
        SaveSettings();
        await ProbeAsync();
        StatusText = $"Found {found}";
    }

    [RelayCommand]
    private void OpenOutputFolder()
    {
        var dir = ResolveOutputDir();
        if (Directory.Exists(dir))
        {
            OpenInShell(dir);
        }
    }

    [RelayCommand(CanExecute = nameof(CanGenerate))]
    private async Task Generate()
    {
        var entry = SelectedModel;
        if (entry is null)
        {
            return;
        }

        if (!entry.IsRunnable)
        {
            StatusText = MissingText;
            return;
        }

        if (string.IsNullOrWhiteSpace(SdCliPath) || !File.Exists(SdCliPath))
        {
            StatusText = "Set the path to sd-cli first.";
            return;
        }

        var isVideo = GenerateVideo && entry.SupportsVideo;

        var outputDir = ResolveOutputDir();
        Directory.CreateDirectory(outputDir);

        // The extension decides the container, and stable-diffusion.cpp only muxes video
        // into .avi, .webm or .webp - it silently rewrites anything else to .avi. Asking
        // for .avi is therefore the honest request; the mp4 the user can actually play is
        // made afterwards by ffmpeg.
        var extension = isVideo ? ".avi" : ".png";
        var stem = $"{DateTime.Now:yyyyMMdd-HHmmss}-{Sanitise(entry.BaseName)}";
        var outputPath = Path.Combine(outputDir, stem + extension);

        var request = new DiffusionRequest
        {
            Entry = entry,
            Settings = CaptureSettings(),
            Prompt = Prompt,
            Kind = isVideo ? DiffusionOutputKind.Video : DiffusionOutputKind.Image,
            OutputPath = outputPath,
            InitImagePath = string.IsNullOrWhiteSpace(InitImagePath) ? null : InitImagePath,
            LoraDir = ResolveLoraDir()
        };

        List<string> args;
        try
        {
            args = _commandBuilder.BuildArguments(request);
        }
        catch (Exception ex)
        {
            StatusText = ex.Message;
            Log(ex.Message);
            return;
        }

        CommandPreview = SdCliCommandBuilder.Render(SdCliPath, args);
        Log(CommandPreview);

        IsGenerating = true;
        ProgressValue = 0;
        StatusText = isVideo ? "Generating video..." : "Generating image...";

        _generateCts = new CancellationTokenSource();

        try
        {
            var result = await _runner.RunAsync(
                SdCliPath,
                args,
                _config.CudaBin,
                _config.SdTranscodeVideo,
                _config.SdFfmpeg,
                _generateCts.Token);

            if (!result.Success)
            {
                StatusText = result.ErrorMessage ?? "Generation failed.";
                Log(StatusText);
                return;
            }

            AddResults(result, isVideo);

            var seconds = result.Duration.TotalSeconds;
            StatusText = $"Done in {seconds:0.0}s — {result.OutputFiles.Count} file(s).";
            Log(StatusText);
        }
        finally
        {
            IsGenerating = false;
            ProgressValue = 0;
            _generateCts?.Dispose();
            _generateCts = null;
        }
    }

    private bool CanGenerate() => !IsGenerating && SelectedModel is not null;

    [RelayCommand]
    private void CancelGenerate()
    {
        _generateCts?.Cancel();
        _runner.Cancel();
        StatusText = "Cancelling...";
    }

    /// <summary>
    /// Puts the run's files at the top of the results list.
    ///
    /// Video rows point at the mp4 when ffmpeg made one, because that is the file that
    /// will open in something; the original container is still on disk beside it.
    /// </summary>
    private void AddResults(DiffusionResult result, bool isVideo)
    {
        var paths = isVideo && result.PlayableVideoPath is not null
            ? [result.PlayableVideoPath]
            : result.OutputFiles;

        foreach (var path in paths.Reverse())
        {
            Results.Insert(0, new GeneratedItem(path, isVideo, Prompt));
        }

        SelectedResult = Results.FirstOrDefault();
    }

    private void OnProgress(DiffusionProgress progress) => Dispatcher.UIThread.Post(() =>
    {
        ProgressValue = progress.Fraction * 100;
        StatusText = $"{progress.Stage} {progress.Step}/{progress.TotalSteps}";
    });

    // ---- settings plumbing ----

    partial void OnSelectedModelChanged(DiffusionModelEntry? value)
    {
        OnPropertyChanged(nameof(ComponentsText));
        OnPropertyChanged(nameof(MissingText));
        OnPropertyChanged(nameof(CanGenerateVideo));

        if (value is null)
        {
            return;
        }

        // A model that cannot do video must not stay ticked for it, or Generate would
        // build a vid_gen command the builder refuses.
        if (!value.SupportsVideo)
        {
            GenerateVideo = false;
        }
        else if (value.VideoOnly)
        {
            GenerateVideo = true;
        }

        LoadSettingsFor(value);
        _config.SdLastModelKey = value.Key;
        SaveSettings();
    }

    /// <summary>
    /// Loads a model's stored settings, or family defaults the first time it is selected.
    /// </summary>
    private void LoadSettingsFor(DiffusionModelEntry entry)
    {
        if (!_config.SdGenerationConfigs.TryGetValue(entry.Key, out var settings))
        {
            settings = DiffusionGenerationConfig.ForFamily(entry.Family, entry.Model.Name);
        }

        _loadingSettings = true;
        try
        {
            NegativePrompt = settings.NegativePrompt;
            Steps = settings.Steps;
            CfgScale = settings.CfgScale;
            SamplingMethod = settings.SamplingMethod;
            Scheduler = settings.Scheduler;
            Width = settings.Width;
            Height = settings.Height;
            Seed = settings.Seed;
            BatchCount = settings.BatchCount;
            DiffusionFlashAttention = settings.DiffusionFlashAttention;
            OffloadToCpu = settings.OffloadToCpu;
            VaeTiling = settings.VaeTiling;
            Threads = settings.Threads;
            ExtraArgs = settings.ExtraArgs;
            VideoFrames = settings.VideoFrames;
            Fps = settings.Fps;
            FlowShift = settings.FlowShift;
            HighNoiseSteps = settings.HighNoiseSteps;
            HighNoiseCfgScale = settings.HighNoiseCfgScale;
        }
        finally
        {
            _loadingSettings = false;
        }
    }

    private DiffusionGenerationConfig CaptureSettings() => new()
    {
        NegativePrompt = NegativePrompt,
        Steps = Steps,
        CfgScale = CfgScale,
        SamplingMethod = SamplingMethod ?? string.Empty,
        Scheduler = Scheduler ?? string.Empty,
        Width = Width,
        Height = Height,
        Seed = Seed,
        BatchCount = BatchCount,
        DiffusionFlashAttention = DiffusionFlashAttention,
        OffloadToCpu = OffloadToCpu,
        VaeTiling = VaeTiling,
        Threads = Threads,
        ExtraArgs = ExtraArgs ?? string.Empty,
        VideoFrames = VideoFrames,
        Fps = Fps,
        FlowShift = FlowShift,
        HighNoiseSteps = HighNoiseSteps,
        HighNoiseCfgScale = HighNoiseCfgScale,
        HighNoiseSamplingMethod = SamplingMethod ?? string.Empty
    };

    /// <summary>
    /// Writes the tab's settings back to the shared config.
    ///
    /// Per-model values are keyed off the selection, so switching model and back returns
    /// the numbers that were there. Only the file-level fields are written when nothing
    /// is selected.
    /// </summary>
    private void SaveSettings()
    {
        if (_loadingSettings)
        {
            return;
        }

        _config.SdCli = SdCliPath;
        _config.SdModelRoot = ModelRoot;
        _config.SdOutputDir = OutputDir;

        if (SelectedModel is not null)
        {
            _config.SdGenerationConfigs[SelectedModel.Key] = CaptureSettings();
        }

        try
        {
            _configService.Save(_config);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"DiffusionViewModel.SaveSettings: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void ShowConfig()
    {
        // Backing fields, so the change handlers do not write the config back while it is
        // still being read in.
        sdCliPath = _config.SdCli;
        modelRoot = _config.SdModelRoot;
        outputDir = _config.SdOutputDir;
    }

    /// <summary>Re-reads the config after the file has been switched for another.</summary>
    public void ReloadFromConfig()
    {
        _loadingSettings = true;
        try
        {
            SdCliPath = _config.SdCli;
            ModelRoot = _config.SdModelRoot;
            OutputDir = _config.SdOutputDir;
        }
        finally
        {
            _loadingSettings = false;
        }
    }

    // Every generation field persists on change, so the tab survives a restart without a
    // Save button. Grouped rather than written one per property to keep the noise down.
    partial void OnSdCliPathChanged(string value) => SaveSettings();
    partial void OnModelRootChanged(string value) => SaveSettings();
    partial void OnOutputDirChanged(string value) => SaveSettings();
    partial void OnNegativePromptChanged(string value) => SaveSettings();
    partial void OnStepsChanged(int value) => SaveSettings();
    partial void OnCfgScaleChanged(double value) => SaveSettings();
    partial void OnSamplingMethodChanged(string value) => SaveSettings();
    partial void OnSchedulerChanged(string value) => SaveSettings();
    partial void OnWidthChanged(int value) => SaveSettings();
    partial void OnHeightChanged(int value) => SaveSettings();
    partial void OnSeedChanged(long value) => SaveSettings();
    partial void OnBatchCountChanged(int value) => SaveSettings();
    partial void OnDiffusionFlashAttentionChanged(bool value) => SaveSettings();
    partial void OnOffloadToCpuChanged(bool value) => SaveSettings();
    partial void OnVaeTilingChanged(bool value) => SaveSettings();
    partial void OnThreadsChanged(int value) => SaveSettings();
    partial void OnExtraArgsChanged(string value) => SaveSettings();
    partial void OnVideoFramesChanged(int value) => SaveSettings();
    partial void OnFpsChanged(int value) => SaveSettings();
    partial void OnFlowShiftChanged(double value) => SaveSettings();
    partial void OnHighNoiseStepsChanged(int value) => SaveSettings();
    partial void OnHighNoiseCfgScaleChanged(double value) => SaveSettings();

    partial void OnIsGeneratingChanged(bool value) => GenerateCommand.NotifyCanExecuteChanged();

    // ---- helpers ----

    /// <summary>
    /// Where output goes. Defaults under the user profile rather than beside the models,
    /// which are usually on a full disk and often read-only on a shared drive.
    /// </summary>
    private string ResolveOutputDir()
    {
        if (!string.IsNullOrWhiteSpace(OutputDir))
        {
            return OutputDir;
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Automaton",
            "Generated");
    }

    /// <summary>
    /// The LoRA folder under the model root, when there is one. Passed as a directory
    /// because that is how sd-cli takes LoRAs - they are then named inline in the prompt.
    /// </summary>
    private string? ResolveLoraDir()
    {
        if (string.IsNullOrWhiteSpace(ModelRoot))
        {
            return null;
        }

        foreach (var name in (string[])["loras", "lora"])
        {
            var candidate = Path.Combine(ModelRoot, name);
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static string Sanitise(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(value.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
    }

    private void Log(string message)
    {
        _log.AppendLine(message);

        // A model load emits thousands of lines; keeping all of them makes the log box
        // the slowest control in the window.
        const int MaximumLogChars = 200_000;
        if (_log.Length > MaximumLogChars)
        {
            _log.Remove(0, _log.Length - MaximumLogChars);
        }

        LogText = _log.ToString();
    }

    private static void OpenInShell(string target)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = target, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"DiffusionViewModel.OpenInShell: {ex.GetType().Name}: {ex.Message}");
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _generateCts?.Cancel();
        _generateCts?.Dispose();
        _runner.Dispose();
    }
}

/// <summary>
/// One generated file in the results strip.
///
/// Both bitmaps are decoded once and kept. Bindings re-read a property whenever the view
/// invalidates, and decoding a 1024px PNG on every one of those - twice over, for the
/// thumbnail and the preview - is enough to stutter the whole window while a batch is
/// coming in.
/// </summary>
public sealed class GeneratedItem
{
    private Bitmap? _thumbnail;
    private Bitmap? _fullImage;
    private bool _thumbnailLoaded;
    private bool _fullImageLoaded;

    public GeneratedItem(string path, bool isVideo, string prompt)
    {
        Path = path;
        IsVideo = isVideo;
        Prompt = prompt;
        FileName = System.IO.Path.GetFileName(path);
    }

    public string Path { get; }
    public string FileName { get; }
    public string Prompt { get; }
    public bool IsVideo { get; }

    /// <summary>Null for a video with no poster frame beside it.</summary>
    public Bitmap? Thumbnail
    {
        get
        {
            if (_thumbnailLoaded)
            {
                return _thumbnail;
            }

            _thumbnailLoaded = true;
            _thumbnail = Decode(stream => Bitmap.DecodeToWidth(stream, 256));
            return _thumbnail;
        }
    }

    /// <summary>The full-size image for the preview pane. A video's poster frame, or null.</summary>
    public Bitmap? FullImage
    {
        get
        {
            if (_fullImageLoaded)
            {
                return _fullImage;
            }

            _fullImageLoaded = true;
            _fullImage = Decode(stream => new Bitmap(stream));
            return _fullImage;
        }
    }

    private Bitmap? Decode(Func<Stream, Bitmap> decode)
    {
        // A video has no pixels of its own to decode, but ffmpeg leaves its first frame
        // beside it; that is what the grid and the preview show.
        var source = IsVideo ? Automaton.Core.Images.ImageLibrary.FindPoster(Path) : Path;
        if (source == null || !File.Exists(source))
        {
            return null;
        }

        try
        {
            using var stream = File.OpenRead(source);
            return decode(stream);
        }
        catch (Exception ex)
        {
            // A file still being written, or one sd-cli left truncated after a failure.
            AutomatonDebug.LogWarning($"GeneratedItem.Decode: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }
}
