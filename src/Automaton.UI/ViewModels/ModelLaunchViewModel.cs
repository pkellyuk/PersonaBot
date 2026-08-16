using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using Automaton.Core.ModelStudio;
using Automaton.Core.Services;
using Automaton.UI.Services;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Automaton.UI.ViewModels;

/// <summary>
/// The Launch tab: scan the model root for GGUF models, edit how one is launched, and run
/// llama-server.
///
/// A port of the WinUI Model Studio's Launch page, which is itself a port of the Python
/// launcher. The launch fields are strings rather than numbers on purpose - they bind
/// straight to text boxes, and the shared <c>config.json</c> already stores the per-model
/// copies as strings.
///
/// It also starts the two services Automaton's own voice stack consumes: Whisper, and the
/// Director model. Those are separate launchers from the main one so that starting voice
/// never stops the model server the user is talking to.
/// </summary>
public sealed partial class ModelLaunchViewModel : ObservableObject, IDisposable
{
    private readonly ModelStudioConfigService _configService;
    private readonly ModelStudioConfig _config;
    private readonly ModelScanner _scanner = new();
    private readonly LlamaCommandBuilder _commandBuilder;

    private readonly LlamaServerLauncher _launcher = new("automaton-main-llama-server");
    private readonly LlamaServerLauncher _whisperLauncher = new("automaton-whisper");
    private readonly LlamaServerLauncher _directorLauncher = new("automaton-director");

    /// <summary>The settings a newly discovered model starts from.</summary>
    private readonly ModelLaunchConfig _defaultLaunchConfig;

    private readonly StringBuilder _log = new();
    private bool _disposed;

    public ObservableCollection<ModelEntry> Models { get; } = [];

    [ObservableProperty] private ModelEntry? selectedModel;
    [ObservableProperty] private string detailText = "Select a model to see its details.";
    [ObservableProperty] private string logText = string.Empty;
    [ObservableProperty] private string statusText = "Idle";
    [ObservableProperty] private string voiceStatusText = "Voice services idle";
    [ObservableProperty] private bool isServerRunning;

    [ObservableProperty] private string modelRoot = string.Empty;
    [ObservableProperty] private string llamaServer = string.Empty;
    [ObservableProperty] private string cudaBin = string.Empty;
    [ObservableProperty] private string host = string.Empty;
    [ObservableProperty] private string port = string.Empty;
    [ObservableProperty] private string context = string.Empty;
    [ObservableProperty] private string flashAttention = string.Empty;
    [ObservableProperty] private string cacheTypeK = string.Empty;
    [ObservableProperty] private string cacheTypeV = string.Empty;
    [ObservableProperty] private string threads = string.Empty;
    [ObservableProperty] private string threadsBatch = string.Empty;
    [ObservableProperty] private string mmprojPath = string.Empty;
    [ObservableProperty] private string extraArgs = string.Empty;
    [ObservableProperty] private bool modelPositional;
    [ObservableProperty] private string directorContext = string.Empty;

    public ModelLaunchViewModel(ModelStudioConfigService configService, ModelStudioConfig config)
    {
        AutomatonDebug.LogInfo("ModelLaunchViewModel: Constructor entry");

        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _config.ModelLaunchConfigs ??= [];
        _commandBuilder = new LlamaCommandBuilder(_scanner);

        // Backing fields, not properties: assigning the properties here would fire the
        // change handlers and write the config back before it has even been shown.
        modelRoot = _config.ModelRoot;
        llamaServer = _config.LlamaServer;
        cudaBin = _config.CudaBin;
        host = _config.Host;
        port = _config.Port.ToString();
        context = _config.Context.ToString();
        flashAttention = _config.FlashAttention;
        cacheTypeK = _config.CacheTypeK;
        cacheTypeV = _config.CacheTypeV;
        threads = _config.Threads.ToString();
        threadsBatch = _config.ThreadsBatch.ToString();
        mmprojPath = _config.MmprojPath;
        extraArgs = _config.ExtraArgs;
        modelPositional = _config.ModelPositional;
        directorContext = _config.DirectorContext.ToString();

        _defaultLaunchConfig = CaptureLaunchConfig();

        _launcher.OutputReceived += line => PostLog(line);
        _launcher.Exited += OnServerExited;
        _whisperLauncher.OutputReceived += line => PostLog($"[Whisper] {line}");
        _whisperLauncher.Exited += code => OnVoiceExited("Whisper", code);
        _directorLauncher.OutputReceived += line => PostLog($"[Director] {line}");
        _directorLauncher.Exited += code => OnVoiceExited("Director", code);

        // Deliberately no scan here. See LoadModelsAsync.
        AutomatonDebug.LogInfo("ModelLaunchViewModel: Constructor exit");
    }

    /// <summary>
    /// Scans the model root without blocking the UI thread.
    ///
    /// The scan walks every subdirectory of the model root looking for .gguf files, and a
    /// model drive holding tens of gigabytes takes long enough that doing it inline froze
    /// the window on the first click of Models. The walk runs on a worker; only the
    /// collection update comes back here.
    /// </summary>
    public async Task LoadModelsAsync()
    {
        AutomatonDebug.LogInfo("ModelLaunchViewModel.LoadModelsAsync: Entry");

        SaveSettings();

        var root = ResolveRoot();
        StatusText = "Scanning...";

        List<ModelEntry> models;
        try
        {
            models = await Task.Run(() => _scanner.ScanModels(root));
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"ModelLaunchViewModel.LoadModelsAsync: {ex.GetType().Name}: {ex.Message}");
            StatusText = "Scan failed";
            Log($"Scanning {root} failed: {ex.Message}");
            return;
        }

        ApplyScannedModels(models, root);

        AutomatonDebug.LogInfo($"ModelLaunchViewModel.LoadModelsAsync: Exit - {Models.Count} model(s)");
    }

    /// <summary>The model root, exposed so the Download tab can tell whether a download landed in it.</summary>
    public string ResolvedModelRoot => ResolveRoot();

    // ------------------------------------------------------------------ selection

    /// <summary>
    /// Saves the outgoing model's launch settings before the incoming one overwrites the
    /// fields. Without this, editing model A then selecting model B silently discards A's
    /// edits.
    /// </summary>
    partial void OnSelectedModelChanging(ModelEntry? oldValue, ModelEntry? newValue)
    {
        if (oldValue == null)
        {
            return;
        }

        _config.ModelLaunchConfigs[oldValue.Key] = CaptureLaunchConfig();
    }

    partial void OnSelectedModelChanged(ModelEntry? value)
    {
        if (value == null)
        {
            DetailText = "Select a model to see its details.";
            return;
        }

        ApplyLaunchConfig(_config.ModelLaunchConfigs.TryGetValue(value.Key, out var saved)
            ? saved
            : _defaultLaunchConfig);

        _config.LastModelKey = value.Key;
        _configService.Save(_config);

        DetailText = DescribeModel(value);
    }

    private string DescribeModel(ModelEntry model)
    {
        var mmproj = _scanner.ResolveMmproj(model.Dir, MmprojPath);

        var builder = new StringBuilder();
        builder.AppendLine($"Provider:   {model.Provider}");
        builder.AppendLine($"Model:      {model.Model}");
        builder.AppendLine($"Quant:      {model.Quant}");
        builder.AppendLine($"Files:      {model.FilesCount}");
        builder.AppendLine($"Total size: {model.SizeDisplay}");
        builder.AppendLine($"Directory:  {model.Dir}");
        builder.AppendLine($"mmproj:     {(string.IsNullOrEmpty(mmproj) ? "none" : mmproj)}");
        builder.AppendLine();
        builder.AppendLine("Files:");

        // A split model can have dozens of parts and the detail pane is not a file browser.
        const int MaximumListed = 5;
        var shown = 0;
        foreach (var file in model.Files)
        {
            if (shown >= MaximumListed)
            {
                builder.AppendLine($"  (+{model.Files.Count - MaximumListed} more)");
                break;
            }

            builder.AppendLine($"  {file.Name}");
            shown++;
        }

        return builder.ToString().TrimEnd();
    }

    // ------------------------------------------------------------------- commands

    /// <summary>The Rescan button, and the Download tab after a model lands under the root.</summary>
    [RelayCommand]
    public Task LoadModels() => LoadModelsAsync();

    private void ApplyScannedModels(List<ModelEntry> models, string root)
    {
        Models.Clear();
        foreach (var model in models)
        {
            Models.Add(model);
        }

        if (Models.Count == 0)
        {
            DetailText = $"No GGUF models found under {root}.";
            SelectedModel = null;
            StatusText = "No models found";
            return;
        }

        RestoreLastSelection();
        StatusText = $"{Models.Count} model(s) found";
    }

    [RelayCommand]
    private void OpenModelFolder()
    {
        if (SelectedModel == null || string.IsNullOrEmpty(SelectedModel.Dir))
        {
            Log("Select a model first.");
            return;
        }

        OpenInShell(SelectedModel.Dir);
    }

    [RelayCommand]
    private async Task BrowseModelRoot()
    {
        var folder = await StoragePickers.PickFolderAsync("Choose the model root", ModelRoot);
        if (folder == null)
        {
            return;
        }

        ModelRoot = folder;
        await LoadModelsAsync();
    }

    [RelayCommand]
    private async Task BrowseLlamaServer()
    {
        var file = await StoragePickers.PickFileAsync("Choose llama-server", "Executable", ".exe", LlamaServer);
        if (file == null)
        {
            return;
        }

        LlamaServer = file;
        SaveSettings();
    }

    [RelayCommand]
    private async Task BrowseCudaBin()
    {
        var folder = await StoragePickers.PickFolderAsync("Choose the CUDA bin folder", CudaBin);
        if (folder == null)
        {
            return;
        }

        CudaBin = folder;
        SaveSettings();
    }

    [RelayCommand]
    private async Task BrowseMmproj()
    {
        var startAt = string.IsNullOrWhiteSpace(MmprojPath) ? SelectedModel?.Dir : MmprojPath;
        var file = await StoragePickers.PickFileAsync("Choose an mmproj file", "GGUF", ".gguf", startAt);
        if (file == null)
        {
            return;
        }

        MmprojPath = file;
        SaveSettings();
    }

    [RelayCommand]
    private void StartServer()
    {
        AutomatonDebug.LogInfo("ModelLaunchViewModel.StartServer: Entry");

        if (SelectedModel == null)
        {
            Log("Select a model to launch.");
            return;
        }

        var exe = LlamaServer.Trim();
        if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
        {
            Log("llama-server was not found. Set its path above.");
            return;
        }

        var modelPath = SelectedModel.PrimaryPath;
        if (string.IsNullOrEmpty(modelPath) || !File.Exists(modelPath))
        {
            Log("The model file was not found. Reload the model list.");
            return;
        }

        // An mmproj that was set explicitly but does not exist is a typo, and llama-server
        // would fail on it several seconds later with a less obvious message.
        if (!string.IsNullOrWhiteSpace(MmprojPath))
        {
            var mmproj = _scanner.ResolveMmproj(SelectedModel.Dir, MmprojPath);
            if (!File.Exists(mmproj))
            {
                Log("The mmproj file was not found. Correct the path, or clear it to auto-discover one.");
                return;
            }
        }

        SaveSettings();
        _config.LastModelKey = SelectedModel.Key;
        _configService.Save(_config);

        if (_launcher.IsRunning)
        {
            Log("Restarting llama-server...");
        }

        var args = _commandBuilder.BuildArguments(_config, modelPath);
        Log($"Launching {SelectedModel.Display}");
        Log(LlamaCommandBuilder.Render(exe, args));

        try
        {
            var started = _launcher.Start(
                exe,
                args,
                Path.GetDirectoryName(modelPath) ?? string.Empty,
                _config.CudaBin,
                _config.Port);

            IsServerRunning = started;
            StatusText = started
                ? $"Running on port {_config.Port}"
                : $"Port {_config.Port} is already in use";

            if (!started)
            {
                Log($"Not launched: port {_config.Port} is already serving, or another instance owns it.");
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"ModelLaunchViewModel.StartServer: {ex.GetType().Name}: {ex.Message}");
            Log($"Launch failed: {ex.Message}");
            StatusText = "Launch failed";
            IsServerRunning = false;
        }

        AutomatonDebug.LogInfo("ModelLaunchViewModel.StartServer: Exit");
    }

    [RelayCommand]
    private void StopServer()
    {
        if (!_launcher.IsRunning)
        {
            Log("No server started from here is running.");
            return;
        }

        Log("Stopping llama-server...");
        _launcher.Stop();
        IsServerRunning = false;
        StatusText = "Idle";
    }

    /// <summary>
    /// Starts Whisper and the Director model together, because the Director voice loop
    /// needs both and starting one alone leaves it half-working.
    /// </summary>
    [RelayCommand]
    private void StartVoiceServices()
    {
        AutomatonDebug.LogInfo("ModelLaunchViewModel.StartVoiceServices: Entry");

        SaveSettings();

        var whisperReady = StartWhisper();
        var directorReady = StartDirector();

        VoiceStatusText = whisperReady && directorReady
            ? $"Whisper {_config.WhisperPort} and Director {_config.DirectorPort} ready"
            : "Voice startup incomplete — see the log";

        AutomatonDebug.LogInfo($"ModelLaunchViewModel.StartVoiceServices: Exit - whisper={whisperReady}, director={directorReady}");
    }

    [RelayCommand]
    private void StopVoiceServices()
    {
        Log("Stopping the voice services started from here...");
        _directorLauncher.Stop();
        _whisperLauncher.Stop();
        VoiceStatusText = "Voice services idle";
    }

    [RelayCommand]
    private void ClearLog()
    {
        _log.Clear();
        LogText = string.Empty;
    }

    [RelayCommand]
    public void SaveSettings()
    {
        if (SelectedModel != null)
        {
            _config.ModelLaunchConfigs[SelectedModel.Key] = CaptureLaunchConfig();
        }

        _config.ModelRoot = string.IsNullOrWhiteSpace(ModelRoot) ? "." : ModelRoot.Trim();
        _config.LlamaServer = LlamaServer.Trim();
        _config.CudaBin = CudaBin.Trim();
        _config.Host = string.IsNullOrWhiteSpace(Host) ? "0.0.0.0" : Host.Trim();
        _config.Port = ParseInt(Port, 8080);
        _config.Context = ParseInt(Context, 4096);
        _config.FlashAttention = string.IsNullOrWhiteSpace(FlashAttention) ? "on" : FlashAttention.Trim();
        _config.CacheTypeK = string.IsNullOrWhiteSpace(CacheTypeK) ? "q8_0" : CacheTypeK.Trim();
        _config.CacheTypeV = string.IsNullOrWhiteSpace(CacheTypeV) ? "q8_0" : CacheTypeV.Trim();
        _config.Threads = ParseInt(Threads, 0);
        _config.ThreadsBatch = ParseInt(ThreadsBatch, 0);
        _config.MmprojPath = MmprojPath.Trim();
        _config.ExtraArgs = ExtraArgs.Trim();
        _config.ModelPositional = ModelPositional;

        // Zero context would start a Director that cannot hold a turn, so an unusable
        // value falls back rather than being stored.
        _config.DirectorContext = ParsePositiveInt(DirectorContext, 65536);
        DirectorContext = _config.DirectorContext.ToString();

        _configService.Save(_config);
    }

    // -------------------------------------------------------------- voice services

    private bool StartWhisper()
    {
        if (_whisperLauncher.IsRunning)
        {
            Log("Whisper is already running from here.");
            return true;
        }

        var exe = _config.WhisperServer;
        var model = _config.WhisperModel;
        var vadModel = _config.WhisperVadModel;

        if (!File.Exists(exe) || !File.Exists(model) || !File.Exists(vadModel))
        {
            Log("Whisper's executable, model or VAD model was not found. Check the whisper_* paths in config.json.");
            return false;
        }

        List<string> args =
        [
            "--port", _config.WhisperPort.ToString(),
            "-m", model,
            "-l", "en",
            "-bs", "5",
            "-bo", "5",
            "-sns",
            "-nth", "0.7",
            "-dev", "0",
            "-t", "8",
            "--vad",
            "-vm", vadModel,
            "-vt", "0.5",
            "-vsd", "200",
            "-vp", "100",

            // Biases the recogniser towards the vocabulary this project actually uses.
            "--prompt", "Automaton, Avalonia, MCP, whisper.cpp, Claude, ViewModel, async, await, repo, commit, branch, merge, refactor, nullable, endpoint."
        ];

        Log("Starting Whisper...");
        Log(LlamaCommandBuilder.Render(exe, args));

        try
        {
            var started = _whisperLauncher.Start(
                exe, args, Path.GetDirectoryName(model) ?? string.Empty, string.Empty, _config.WhisperPort);

            if (!started)
            {
                Log($"Whisper was not started: port {_config.WhisperPort} is already serving, or another instance owns it.");
            }

            // Something already listening on the port is a working Whisper as far as the
            // Director is concerned, so that counts as ready.
            return started || LlamaServerLauncher.IsPortInUse(_config.WhisperPort);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"ModelLaunchViewModel.StartWhisper: {ex.GetType().Name}: {ex.Message}");
            Log($"Whisper failed to start: {ex.Message}");
            return false;
        }
    }

    private bool StartDirector()
    {
        if (_directorLauncher.IsRunning)
        {
            Log("The Director model is already running from here.");
            return true;
        }

        var exe = LlamaServer.Trim();
        var model = _config.DirectorModel;

        if (!File.Exists(exe) || !File.Exists(model))
        {
            Log("llama-server or the Director model was not found. Check llama_server and director_model in config.json.");
            return false;
        }

        List<string> args =
        [
            "-m", model,

            // Loopback only: the Director model answers this machine, unlike the main
            // model server which is deliberately reachable from the network.
            "--host", "127.0.0.1",
            "--port", _config.DirectorPort.ToString(),
            "-c", _config.DirectorContext.ToString(),
            "-fa", "on",
            "--cache-type-k", "q8_0",
            "--cache-type-v", "q8_0",
            "-ngl", "999",
            "-fit", "off",
            "--parallel", "1",
            "--jinja",

            // Thinking off: the Director speaks its answers aloud, and reasoning read out
            // is neither useful nor short.
            "--reasoning", "off",
            "--reasoning-budget", "0",
            "--chat-template-kwargs", "{\"enable_thinking\":false}",
            "--no-webui"
        ];

        Log("Starting the Director model...");
        Log(LlamaCommandBuilder.Render(exe, args));

        try
        {
            var started = _directorLauncher.Start(
                exe,
                args,
                Path.GetDirectoryName(model) ?? string.Empty,
                _config.CudaBin,
                _config.DirectorPort);

            if (!started)
            {
                Log($"The Director model was not started: port {_config.DirectorPort} is already serving, or another instance owns it.");
            }

            return started || LlamaServerLauncher.IsPortInUse(_config.DirectorPort);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"ModelLaunchViewModel.StartDirector: {ex.GetType().Name}: {ex.Message}");
            Log($"The Director model failed to start: {ex.Message}");
            return false;
        }
    }

    // -------------------------------------------------------------------- plumbing

    private ModelLaunchConfig CaptureLaunchConfig() => new()
    {
        LlamaServer = LlamaServer,
        CudaBin = CudaBin,
        Host = Host,
        Port = Port,
        Context = Context,
        FlashAttention = FlashAttention,
        CacheTypeK = CacheTypeK,
        CacheTypeV = CacheTypeV,
        Threads = Threads,
        ThreadsBatch = ThreadsBatch,
        MmprojPath = MmprojPath,
        ExtraArgs = ExtraArgs,
        ModelPositional = ModelPositional
    };

    private void ApplyLaunchConfig(ModelLaunchConfig config)
    {
        if (config == null)
        {
            AutomatonDebug.LogError("ModelLaunchViewModel.ApplyLaunchConfig: config is null");
            return;
        }

        LlamaServer = config.LlamaServer;
        CudaBin = config.CudaBin;
        Host = config.Host;
        Port = config.Port;
        Context = config.Context;
        FlashAttention = config.FlashAttention;
        CacheTypeK = config.CacheTypeK;
        CacheTypeV = config.CacheTypeV;
        Threads = config.Threads;
        ThreadsBatch = config.ThreadsBatch;
        MmprojPath = config.MmprojPath;
        ExtraArgs = config.ExtraArgs;
        ModelPositional = config.ModelPositional;
    }

    private string ResolveRoot()
    {
        var root = string.IsNullOrWhiteSpace(ModelRoot) ? "." : ModelRoot.Trim();

        if (!Path.IsPathRooted(root))
        {
            root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, root));
        }

        return root;
    }

    private void RestoreLastSelection()
    {
        var lastKey = _config.LastModelKey ?? string.Empty;

        if (!string.IsNullOrEmpty(lastKey))
        {
            foreach (var model in Models)
            {
                if (string.Equals(model.Key, lastKey, StringComparison.Ordinal))
                {
                    SelectedModel = model;
                    return;
                }
            }
        }

        SelectedModel = Models.Count > 0 ? Models[0] : null;
    }

    private void OnServerExited(int code)
    {
        Dispatcher.UIThread.Post(() =>
        {
            Log($"llama-server exited with code {code}");
            StatusText = "Idle";
            IsServerRunning = false;
        });
    }

    private void OnVoiceExited(string service, int code)
    {
        Dispatcher.UIThread.Post(() =>
        {
            Log($"{service} exited with code {code}");
            VoiceStatusText = "One or more voice services stopped";
        });
    }

    /// <summary>Server output arrives on a process thread; the log is UI state.</summary>
    private void PostLog(string line) => Dispatcher.UIThread.Post(() => Log(line));

    private void Log(string message)
    {
        _log.AppendLine(message);

        // A loading model emits thousands of lines. Keeping all of them turns the log box
        // into the slowest control in the window.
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
            AutomatonDebug.LogError($"ModelLaunchViewModel.OpenInShell: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static int ParseInt(string? value, int fallback) =>
        int.TryParse(value?.Trim(), out var result) ? result : fallback;

    private static int ParsePositiveInt(string? value, int fallback) =>
        int.TryParse(value?.Trim(), out var result) && result > 0 ? result : fallback;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        AutomatonDebug.LogInfo("ModelLaunchViewModel.Dispose: Entry");

        // This stops every process started from here, because disposing a launcher stops
        // its process. That is what should happen: this view model lives as long as the
        // window does, so the only thing that disposes it is Automaton shutting down, and
        // a llama-server left behind would hold its port and its VRAM with its output
        // pipes wired to a process that no longer exists.
        _launcher.Dispose();
        _whisperLauncher.Dispose();
        _directorLauncher.Dispose();

        AutomatonDebug.LogInfo("ModelLaunchViewModel.Dispose: Exit");
    }
}
