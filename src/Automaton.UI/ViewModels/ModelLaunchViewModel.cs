using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Automaton.Core.ModelStudio;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Services.Search;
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

    /// <summary>
    /// The application's config, holding the Director's endpoint. Null when the Launch tab
    /// is built outside the running app, in which case the endpoint is left alone and the
    /// reason is logged rather than silently skipped.
    /// </summary>
    private readonly AppConfig? _appConfig;
    private readonly IConfigService? _appConfigService;
    private readonly ModelScanner _scanner = new();
    private readonly LlamaCommandBuilder _commandBuilder;

    private readonly LlamaServerLauncher _launcher = new("automaton-main-llama-server");
    private readonly LlamaServerLauncher _whisperLauncher = new("automaton-whisper");
    private readonly LlamaServerLauncher _directorLauncher = new("automaton-director");

    /// <summary>
    /// The embedding server that backs semantic search.
    /// </summary>
    /// <remarks>
    /// Named differently from another application's "automaton-embedding" on purpose. The instance
    /// lock a launcher takes is machine-wide, so sharing the name would make one application
    /// believe it owned the other's process and stop it. With distinct names the port check
    /// does the right thing instead: whichever starts first serves both, and the second
    /// declines and says so.
    /// </remarks>
    private readonly LlamaServerLauncher _embeddingLauncher = new("automaton-embedding-search");

    /// <summary>The settings a newly discovered model starts from.</summary>
    private readonly ModelLaunchConfig _defaultLaunchConfig;

    private readonly StringBuilder _log = new();
    private bool _disposed;

    /// <summary>
    /// True while a role tick is being reflected onto the other rows. Clearing the losing
    /// row raises its own change notification, and without this the handler would recurse
    /// straight back into itself.
    /// </summary>
    private bool _applyingRoles;

    public ObservableCollection<ModelListItem> Models { get; } = [];

    [ObservableProperty] private ModelListItem? selectedModel;
    [ObservableProperty] private string detailText = "Select a model to see its details.";
    [ObservableProperty] private string logText = string.Empty;
    [ObservableProperty] private string statusText = "Idle";
    [ObservableProperty] private string voiceStatusText = "Voice services idle";
    [ObservableProperty] private string embeddingStatusText = "Embedding server idle";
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

    /// <summary>
    /// whisper-server's executable. The Director model deliberately has no field of its
    /// own: it is llama-server like the main model server, so it reuses
    /// <see cref="LlamaServer"/> rather than being pointed at the same binary twice.
    /// </summary>
    [ObservableProperty] private string whisperServer = string.Empty;

    /// <summary>Whisper's ggml transcription model, and the Silero VAD model beside it.</summary>
    [ObservableProperty] private string whisperModel = string.Empty;
    [ObservableProperty] private string whisperVadModel = string.Empty;

    /// <summary>
    /// The embedding model, the port it serves on and the width vectors are stored at. Shared
    /// with another application through the same config.json, so setting them in either configures both.
    /// </summary>
    [ObservableProperty] private string embeddingModel = string.Empty;
    [ObservableProperty] private string embeddingPort = string.Empty;
    [ObservableProperty] private string embeddingDimension = string.Empty;

    /// <summary>
    /// Which servers start with the desktop. Off by default: loading a large model is not
    /// something to begin doing uninvited on a machine that never asked for it.
    /// </summary>
    [ObservableProperty] private bool autoStartInference;
    [ObservableProperty] private bool autoStartVoice;
    [ObservableProperty] private bool autoStartEmbedding;

    public ModelLaunchViewModel(
        ModelStudioConfigService configService,
        ModelStudioConfig config,
        AppConfig? appConfig = null,
        IConfigService? appConfigService = null)
    {
        AutomatonDebug.LogInfo("ModelLaunchViewModel: Constructor entry");

        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _config = config ?? throw new ArgumentNullException(nameof(config));

        // Both or neither: pointing the Director somewhere without being able to save it
        // would last only until the next start, which is worse than not moving it.
        _appConfig = appConfigService == null ? null : appConfig;
        _appConfigService = appConfig == null ? null : appConfigService;
        _config.ModelLaunchConfigs ??= [];
        _commandBuilder = new LlamaCommandBuilder(_scanner);

        ShowConfig();

        _defaultLaunchConfig = CaptureLaunchConfig();

        _launcher.OutputReceived += line => PostLog(line);
        _launcher.Exited += OnServerExited;
        _whisperLauncher.OutputReceived += line => PostLog($"[Whisper] {line}");
        _whisperLauncher.Exited += code => OnVoiceExited("Whisper", code);
        _directorLauncher.OutputReceived += line => PostLog($"[Director] {line}");
        _directorLauncher.Exited += code => OnVoiceExited("Director", code);
        _embeddingLauncher.OutputReceived += line => PostLog($"[Embedding] {line}");
        _embeddingLauncher.Exited += OnEmbeddingExited;

        // Deliberately no scan here. See LoadModelsAsync.
        AutomatonDebug.LogInfo("ModelLaunchViewModel: Constructor exit");
    }

    /// <summary>
    /// Puts the config's values into the fields.
    ///
    /// Backing fields, not properties: these run during construction and again when the
    /// config file is switched, and assigning the properties would fire the change
    /// handlers, writing the config back before it has even been shown.
    /// </summary>
    private void ShowConfig()
    {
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
        whisperServer = _config.WhisperServer;
        whisperModel = _config.WhisperModel;
        whisperVadModel = _config.WhisperVadModel;
        embeddingModel = _config.EmbeddingModel;
        embeddingPort = _config.EmbeddingPort.ToString();
        embeddingDimension = _config.EmbeddingDimension.ToString();
        autoStartInference = _config.AutoStartInference;
        autoStartVoice = _config.AutoStartVoice;
        autoStartEmbedding = _config.AutoStartEmbedding;

        OnPropertyChanged(string.Empty);
    }

    /// <summary>
    /// Re-reads a config whose contents were replaced under us - the config file was
    /// switched for another one. Nothing here is torn down, so servers started from this
    /// tab keep running; only what is displayed changes.
    /// </summary>
    public Task ReloadConfigAsync()
    {
        AutomatonDebug.LogInfo("ModelLaunchViewModel.ReloadConfigAsync: Entry");

        ShowConfig();
        return LoadModelsAsync();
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
    partial void OnSelectedModelChanging(ModelListItem? oldValue, ModelListItem? newValue)
    {
        if (oldValue == null)
        {
            return;
        }

        _config.ModelLaunchConfigs[oldValue.Key] = CaptureLaunchConfig();
    }

    /// <summary>
    /// Selection only decides whose launch settings are on show. Which model is served is
    /// the Infer tick, so nothing here writes <c>last_model_key</c> - clicking through the
    /// list to read a model's details must not quietly reassign a role.
    /// </summary>
    partial void OnSelectedModelChanged(ModelListItem? value)
    {
        if (value == null)
        {
            DetailText = "Select a model to see its details.";
            return;
        }

        ApplyLaunchConfig(_config.ModelLaunchConfigs.TryGetValue(value.Key, out var saved)
            ? saved
            : _defaultLaunchConfig);

        _configService.Save(_config);

        DetailText = DescribeModel(value.Entry);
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

    // ---------------------------------------------------------------------- roles

    /// <summary>
    /// A row's Voice or Infer tick changed. Both roles are single-holder, so the tick that
    /// won clears the others and is written straight to the config: a role chosen in the
    /// list and then lost on restart would be worse than no tick at all.
    /// </summary>
    private void OnModelItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_applyingRoles || sender is not ModelListItem item)
        {
            return;
        }

        switch (e.PropertyName)
        {
            case nameof(ModelListItem.IsVoice):
                ApplyVoiceRole(item);
                break;

            case nameof(ModelListItem.IsInference):
                ApplyInferenceRole(item);
                break;
        }
    }

    private void ApplyVoiceRole(ModelListItem item)
    {
        _applyingRoles = true;
        try
        {
            if (item.IsVoice)
            {
                ClearRole(item, voice: true);
                _config.DirectorModel = item.PrimaryPath;
                Log(item.IsInference
                    ? $"Voice model: {item.Display}. This is also the Infer model, so the Director will share the inference server on port {_config.Port} rather than load a second copy. Restart the voice services to pick it up."
                    : $"Voice model: {item.Display}. Restart the voice services to pick it up.");
            }
            else
            {
                _config.DirectorModel = string.Empty;
                Log("No voice model is set. The Director cannot start without one.");
            }
        }
        finally
        {
            _applyingRoles = false;
        }

        _configService.Save(_config);
    }

    private void ApplyInferenceRole(ModelListItem item)
    {
        _applyingRoles = true;
        try
        {
            if (item.IsInference)
            {
                ClearRole(item, voice: false);
                _config.LastModelKey = item.Key;
                Log(item.IsVoice
                    ? $"Inference model: {item.Display}. This is also the Voice model, so the Director will share this server on port {_config.Port} rather than load a second copy. Restart the voice services to pick it up."
                    : $"Inference model: {item.Display}.");
            }
            else
            {
                _config.LastModelKey = string.Empty;
            }
        }
        finally
        {
            _applyingRoles = false;
        }

        _configService.Save(_config);
    }

    /// <summary>Drops the given role from every row but <paramref name="keep"/>.</summary>
    private void ClearRole(ModelListItem keep, bool voice)
    {
        foreach (var other in Models)
        {
            if (ReferenceEquals(other, keep))
            {
                continue;
            }

            if (voice)
            {
                other.IsVoice = false;
            }
            else
            {
                other.IsInference = false;
            }
        }
    }

    // ------------------------------------------------------------------- commands

    /// <summary>The Rescan button, and the Download tab after a model lands under the root.</summary>
    [RelayCommand]
    public Task LoadModels() => LoadModelsAsync();

    private void ApplyScannedModels(List<ModelEntry> models, string root)
    {
        foreach (var existing in Models)
        {
            existing.PropertyChanged -= OnModelItemPropertyChanged;
        }

        Models.Clear();

        // Roles come from the config rather than from the row, so a rescan - or a fresh
        // start - shows the same two ticks the last session left behind.
        var directorModel = _config.DirectorModel ?? string.Empty;
        var inferenceKey = _config.LastModelKey ?? string.Empty;

        _applyingRoles = true;
        try
        {
            foreach (var model in models)
            {
                var item = new ModelListItem(model)
                {
                    IsVoice = !string.IsNullOrEmpty(directorModel)
                              && string.Equals(model.PrimaryPath, directorModel, StringComparison.OrdinalIgnoreCase),
                    IsInference = !string.IsNullOrEmpty(inferenceKey)
                                  && string.Equals(model.Key, inferenceKey, StringComparison.Ordinal)
                };

                item.PropertyChanged += OnModelItemPropertyChanged;
                Models.Add(item);
            }
        }
        finally
        {
            _applyingRoles = false;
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
    private async Task BrowseWhisperServer()
    {
        var file = await StoragePickers.PickFileAsync("Choose whisper-server", "Executable", ".exe", WhisperServer);
        if (file == null)
        {
            return;
        }

        WhisperServer = file;
        SaveSettings();
    }

    /// <summary>
    /// Both Whisper models start from wherever the last one points, which for a stock
    /// whisper.cpp checkout is the same models folder.
    /// </summary>
    [RelayCommand]
    private async Task BrowseWhisperModel()
    {
        var file = await StoragePickers.PickFileAsync(
            "Choose the Whisper model", "GGML model", ".bin", WhisperModelStartFolder());
        if (file == null)
        {
            return;
        }

        WhisperModel = file;
        SaveSettings();
    }

    [RelayCommand]
    private async Task BrowseWhisperVadModel()
    {
        var file = await StoragePickers.PickFileAsync(
            "Choose the Whisper VAD model", "GGML model", ".bin", WhisperModelStartFolder());
        if (file == null)
        {
            return;
        }

        WhisperVadModel = file;
        SaveSettings();
    }

    private string? WhisperModelStartFolder()
    {
        foreach (var candidate in new[] { WhisperModel, WhisperVadModel })
        {
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                return candidate;
            }
        }

        // Nothing set yet: whisper.cpp keeps its models one level up from the built
        // server, so the picker opens somewhere useful rather than at the user's home.
        var exeDirectory = Path.GetDirectoryName(WhisperServer.Trim());
        return string.IsNullOrEmpty(exeDirectory) ? null : exeDirectory;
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

        // The Infer tick decides what is served; the selection is only a fallback for a
        // list where nothing has been ticked yet.
        var target = Models.FirstOrDefault(model => model.IsInference) ?? SelectedModel;
        if (target == null)
        {
            Log("Tick Infer next to a model, or select one, to launch it.");
            return;
        }

        // Launch settings are per model and live in the fields on the right, so the model
        // being launched has to be the one those fields describe.
        if (!ReferenceEquals(target, SelectedModel))
        {
            SelectedModel = target;
        }

        var exe = LlamaServer.Trim();
        if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
        {
            Log("llama-server was not found. Set its path above.");
            return;
        }

        var modelPath = target.PrimaryPath;
        if (string.IsNullOrEmpty(modelPath) || !File.Exists(modelPath))
        {
            Log("The model file was not found. Reload the model list.");
            return;
        }

        // An mmproj that was set explicitly but does not exist is a typo, and llama-server
        // would fail on it several seconds later with a less obvious message.
        if (!string.IsNullOrWhiteSpace(MmprojPath))
        {
            var mmproj = _scanner.ResolveMmproj(target.Dir, MmprojPath);
            if (!File.Exists(mmproj))
            {
                Log("The mmproj file was not found. Correct the path, or clear it to auto-discover one.");
                return;
            }
        }

        SaveSettings();

        // Launching a model is a way of choosing it, so the tick follows the launch
        // rather than having to be set separately first.
        target.IsInference = true;
        _config.LastModelKey = target.Key;
        _configService.Save(_config);

        if (_launcher.IsRunning)
        {
            Log("Restarting llama-server...");
        }

        var args = _commandBuilder.BuildArguments(_config, modelPath);
        Log($"Launching {target.Display}");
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
        var shared = VoiceSharesInferenceModel();
        var directorReady = StartDirector();
        var directorPort = shared ? _config.Port : _config.DirectorPort;

        VoiceStatusText = whisperReady && directorReady
            ? shared
                ? $"Whisper {_config.WhisperPort}; Director shares the inference server on {directorPort}"
                : $"Whisper {_config.WhisperPort} and Director {directorPort} ready"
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


    // ---------------------------------------------------------------- autostart

    /// <summary>
    /// Starts whichever servers are ticked for autostart, in the background.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Called once when the desktop comes up, and only when something is actually ticked -
    /// building this view model scans the whole model root, which is real work to do for a
    /// section the user may never open, so an unticked configuration must not pay for it.
    /// </para>
    /// <para>
    /// Each server is started independently and a failure in one does not stop the others:
    /// the reason lands in the Model Studio log and the relevant status line, where it is
    /// visible when someone next looks, rather than blocking startup over a model path that
    /// has moved.
    /// </para>
    /// </remarks>
    public async Task AutoStartAsync()
    {
        AutomatonDebug.LogInfo($"ModelLaunchViewModel.AutoStartAsync: Entry - inference={AutoStartInference}, voice={AutoStartVoice}, embedding={AutoStartEmbedding}");

        if (!AutoStartInference && !AutoStartVoice && !AutoStartEmbedding)
        {
            AutomatonDebug.LogInfo("ModelLaunchViewModel.AutoStartAsync: Exit - nothing is set to autostart");
            return;
        }

        if (AutoStartInference)
        {
            try
            {
                // The model list has to be loaded first: the Infer tick lives on a row, and
                // without a scan there are no rows to carry it.
                if (Models.Count == 0)
                {
                    Log("Autostart: scanning for models...");
                    await LoadModelsAsync().ConfigureAwait(true);
                }

                if (Models.Any(m => m.IsInference))
                {
                    Log("Autostart: starting the inference server.");
                    StartServer();
                }
                else
                {
                    Log("Autostart: no model is ticked Infer, so there is nothing to start. Tick one, or untick autostart.");
                }
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"ModelLaunchViewModel.AutoStartAsync: inference server: {ex.Message}");
                Log($"Autostart: the inference server failed to start: {ex.Message}");
            }
        }

        if (AutoStartVoice)
        {
            try
            {
                Log("Autostart: starting the voice services.");
                StartVoiceServices();
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"ModelLaunchViewModel.AutoStartAsync: voice services: {ex.Message}");
                Log($"Autostart: the voice services failed to start: {ex.Message}");
            }
        }

        if (AutoStartEmbedding)
        {
            try
            {
                Log("Autostart: starting the embedding server.");
                StartEmbeddingServer();
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"ModelLaunchViewModel.AutoStartAsync: embedding server: {ex.Message}");
                Log($"Autostart: the embedding server failed to start: {ex.Message}");
            }
        }

        AutomatonDebug.LogInfo("ModelLaunchViewModel.AutoStartAsync: Exit");
    }

    // A tick is a decision, so it is written when it is made rather than waiting for
    // something else to call SaveSettings. ShowConfig assigns the backing fields directly,
    // so loading the config does not come back through here and rewrite the file.
    partial void OnAutoStartInferenceChanged(bool value) => SaveAutoStart(nameof(AutoStartInference), value);

    partial void OnAutoStartVoiceChanged(bool value) => SaveAutoStart(nameof(AutoStartVoice), value);

    partial void OnAutoStartEmbeddingChanged(bool value) => SaveAutoStart(nameof(AutoStartEmbedding), value);

    private void SaveAutoStart(string which, bool value)
    {
        AutomatonDebug.LogInfo($"ModelLaunchViewModel.SaveAutoStart: {which}={value}");
        _config.AutoStartInference = AutoStartInference;
        _config.AutoStartVoice = AutoStartVoice;
        _config.AutoStartEmbedding = AutoStartEmbedding;
        _configService.Save(_config);
    }

    // ---------------------------------------------------------- semantic search

    /// <summary>
    /// Starts the embedding server that turns transcripts into vectors.
    /// </summary>
    /// <remarks>
    /// The pooling flag comes from <see cref="EmbeddingContract.Pooling"/> rather than being
    /// typed here, so the value the server runs with and the value hashed into the vector
    /// fingerprint cannot drift apart. Getting it wrong produces vectors that are all subtly
    /// wrong in a way no test notices - the reason it is a shared constant and not a literal.
    /// </remarks>
    [RelayCommand]
    private void StartEmbeddingServer()
    {
        AutomatonDebug.LogInfo("ModelLaunchViewModel.StartEmbeddingServer: Entry");
        SaveSettings();

        if (_embeddingLauncher.IsRunning)
        {
            Log("The embedding server is already running from here.");
            EmbeddingStatusText = $"Embedding server on {_config.EmbeddingPort}";
            AutomatonDebug.LogInfo("ModelLaunchViewModel.StartEmbeddingServer: Exit - already running");
            return;
        }

        var exe = LlamaServer.Trim();
        var model = EmbeddingModel.Trim();

        if (!IsWhisperPathUsable(exe, "llama-server executable") || !IsWhisperPathUsable(model, "embedding model"))
        {
            EmbeddingStatusText = "Embedding server not configured";
            AutomatonDebug.LogWarning("ModelLaunchViewModel.StartEmbeddingServer: Exit - a path is missing");
            return;
        }

        List<string> args =
        [
            "-m", model,
            "--embedding",
            "--pooling", EmbeddingContract.Pooling,
            "--host", "127.0.0.1",
            "--port", _config.EmbeddingPort.ToString(),

            // Batch sizes match the context so one long chunk embeds in a single pass.
            "-c", "8192",
            "-b", "8192",
            "-ub", "8192",
            "-ngl", "999",
            "--parallel", "1",
            "--no-webui"
        ];

        Log("Starting the embedding server...");
        Log(LlamaCommandBuilder.Render(exe, args));

        try
        {
            var started = _embeddingLauncher.Start(
                exe, args, Path.GetDirectoryName(model) ?? string.Empty, CudaBin.Trim(), _config.EmbeddingPort);

            if (!started)
            {
                Log($"The embedding server was not started here: port {_config.EmbeddingPort} is already serving, or another instance owns it.");
            }

            // Something already listening on the port is a working embedding server as far as
            // search is concerned - very likely a shared server running in another application.
            var ready = started || LlamaServerLauncher.IsPortInUse(_config.EmbeddingPort);
            EmbeddingStatusText = ready
                ? $"Embedding server on {_config.EmbeddingPort} ({_config.EmbeddingDimension} dims)"
                : "Embedding server did not start - see the log";

            AutomatonDebug.LogInfo($"ModelLaunchViewModel.StartEmbeddingServer: Exit - started={started}, ready={ready}");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"ModelLaunchViewModel.StartEmbeddingServer: {ex.GetType().Name}: {ex.Message}");
            Log($"The embedding server failed to start: {ex.Message}");
            EmbeddingStatusText = "Embedding server failed - see the log";
        }
    }

    /// <summary>
    /// Stops the embedding server, if this application started it.
    /// </summary>
    /// <remarks>
    /// Scoped to this launcher's own process, so pressing Stop here cannot take down a server
    /// the other application started and is still using.
    /// </remarks>
    [RelayCommand]
    private void StopEmbeddingServer()
    {
        AutomatonDebug.LogInfo("ModelLaunchViewModel.StopEmbeddingServer: Entry");

        if (!_embeddingLauncher.IsRunning)
        {
            Log("No embedding server was started from here; nothing to stop.");
            AutomatonDebug.LogInfo("ModelLaunchViewModel.StopEmbeddingServer: Exit - not ours to stop");
            return;
        }

        Log("Stopping the embedding server started from here...");
        _embeddingLauncher.Stop();
        EmbeddingStatusText = "Embedding server idle";
        AutomatonDebug.LogInfo("ModelLaunchViewModel.StopEmbeddingServer: Exit");
    }

    [RelayCommand]
    private async Task BrowseEmbeddingModel()
    {
        var file = await StoragePickers.PickFileAsync(
            "Choose the embedding model", "GGUF model", ".gguf",
            string.IsNullOrWhiteSpace(EmbeddingModel) ? ModelRoot : EmbeddingModel);

        if (file == null)
        {
            return;
        }

        EmbeddingModel = file;
        SaveSettings();
    }

    private void OnEmbeddingExited(int code)
    {
        Dispatcher.UIThread.Post(() =>
        {
            Log($"The embedding server exited with code {code}");
            EmbeddingStatusText = "Embedding server stopped";
        });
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

        _config.WhisperServer = WhisperServer.Trim();
        _config.WhisperModel = WhisperModel.Trim();
        _config.WhisperVadModel = WhisperVadModel.Trim();

        _config.EmbeddingModel = EmbeddingModel.Trim();
        _config.EmbeddingPort = ParsePositiveInt(EmbeddingPort, 8083);
        EmbeddingPort = _config.EmbeddingPort.ToString();
        _config.EmbeddingDimension = ParsePositiveInt(EmbeddingDimension, 1024);
        EmbeddingDimension = _config.EmbeddingDimension.ToString();

        _config.AutoStartInference = AutoStartInference;
        _config.AutoStartVoice = AutoStartVoice;
        _config.AutoStartEmbedding = AutoStartEmbedding;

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

        var exe = WhisperServer.Trim();
        var model = WhisperModel.Trim();
        var vadModel = WhisperVadModel.Trim();

        // Named one at a time: "one of these three is missing" leaves the user checking
        // paths that were fine.
        if (!IsWhisperPathUsable(exe, "whisper-server executable")
            || !IsWhisperPathUsable(model, "Whisper model")
            || !IsWhisperPathUsable(vadModel, "Whisper VAD model"))
        {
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

    private bool IsWhisperPathUsable(string path, string description)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            Log($"No {description} is set. Choose one under Voice services.");
            return false;
        }

        if (!File.Exists(path))
        {
            Log($"The {description} was not found at '{path}'. Choose it again under Voice services.");
            return false;
        }

        return true;
    }

    /// <summary>
    /// True when the model ticked Voice is the very same file as the model ticked Infer.
    ///
    /// Compared by path rather than by row, because the Voice role is stored as a path and
    /// the Infer role as a key, and a rescan replaces every row object.
    /// </summary>
    private bool VoiceSharesInferenceModel()
    {
        var directorModel = (_config.DirectorModel ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(directorModel))
        {
            return false;
        }

        var inference = Models.FirstOrDefault(model => model.IsInference);
        if (inference == null)
        {
            return false;
        }

        var inferenceModel = (inference.PrimaryPath ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(inferenceModel))
        {
            return false;
        }

        try
        {
            return string.Equals(
                Path.GetFullPath(inferenceModel),
                Path.GetFullPath(directorModel),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            // A path the file system rejects cannot be the same file as anything, so the
            // two roles are treated as distinct rather than the start being abandoned.
            AutomatonDebug.LogWarning($"ModelLaunchViewModel.VoiceSharesInferenceModel: {ex.GetType().Name}: {ex.Message}");
            return string.Equals(inferenceModel, directorModel, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// The value of an <c>--api-key</c> in the inference server's extra arguments, or an
    /// empty string when it was started without one.
    ///
    /// A server started with a key rejects every request that does not carry it, so this
    /// has to travel with the port when the Director is pointed at that server.
    /// </summary>
    private static string ReadApiKey(string? extraArgs)
    {
        if (string.IsNullOrWhiteSpace(extraArgs))
        {
            return string.Empty;
        }

        var tokens = LlamaCommandBuilder.SplitArgs(extraArgs);
        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];

            if (token.StartsWith("--api-key=", StringComparison.OrdinalIgnoreCase))
            {
                return token["--api-key=".Length..];
            }

            if (string.Equals(token, "--api-key", StringComparison.OrdinalIgnoreCase) && i + 1 < tokens.Count)
            {
                return tokens[i + 1];
            }
        }

        return string.Empty;
    }

    /// <summary>
    /// Points the Director at <paramref name="port"/>, with the key that port demands, and
    /// saves that - so the endpoint survives a restart and a Director built later in this
    /// session reads the new value.
    ///
    /// A Director conversation already built keeps the endpoint it was constructed with,
    /// which is why the change is logged rather than applied silently.
    /// </summary>
    private void PointDirectorAtPort(int port, string apiKey)
    {
        AutomatonDebug.LogInfo($"ModelLaunchViewModel.PointDirectorAtPort: Entry - port={port}, apiKey={(string.IsNullOrEmpty(apiKey) ? "none" : "set")}");

        if (port <= 0)
        {
            AutomatonDebug.LogWarning($"ModelLaunchViewModel.PointDirectorAtPort: Exiting - port {port} is not usable");
            return;
        }

        if (_appConfig == null || _appConfigService == null)
        {
            AutomatonDebug.LogInfo("ModelLaunchViewModel.PointDirectorAtPort: Exiting - no application config was supplied");
            return;
        }

        var director = _appConfig.Director ??= new DirectorConfig();
        var baseUrl = $"http://127.0.0.1:{port}/v1";
        var key = apiKey ?? string.Empty;

        if (string.Equals(director.BaseUrl, baseUrl, StringComparison.OrdinalIgnoreCase)
            && string.Equals(director.ApiKey ?? string.Empty, key, StringComparison.Ordinal))
        {
            AutomatonDebug.LogInfo($"ModelLaunchViewModel.PointDirectorAtPort: Exiting - already {baseUrl}");
            return;
        }

        var previousUrl = director.BaseUrl;
        var previousKey = director.ApiKey ?? string.Empty;
        director.BaseUrl = baseUrl;
        director.ApiKey = key;

        try
        {
            _appConfigService.SaveConfig(_appConfig);
            Log($"The Director now talks to {baseUrl} (was {previousUrl}){(string.IsNullOrEmpty(key) ? " with no API key" : " with the server's API key")}. A Director conversation already open keeps the old endpoint until the app is restarted.");
            AutomatonDebug.LogInfo($"ModelLaunchViewModel.PointDirectorAtPort: Exit - baseUrl={baseUrl}, previous={previousUrl}");
        }
        catch (Exception ex)
        {
            director.BaseUrl = previousUrl;
            director.ApiKey = previousKey;
            AutomatonDebug.LogError($"ModelLaunchViewModel.PointDirectorAtPort: {ex.GetType().Name}: {ex.Message}");
            Log($"The Director endpoint could not be saved: {ex.Message}");
        }
    }

    /// <summary>
    /// Serves the Director from the inference server instead of loading the same weights a
    /// second time. Called only when the two roles hold the same file.
    /// </summary>
    private bool ShareInferenceServerWithDirector()
    {
        AutomatonDebug.LogInfo("ModelLaunchViewModel.ShareInferenceServerWithDirector: Entry");

        // A Director server left over from a previous, unshared choice is a second copy of
        // the same weights in VRAM, so it goes.
        if (_directorLauncher.IsRunning)
        {
            Log("Voice and Infer are the same model, so the separate Director server is being stopped.");
            _directorLauncher.Stop();
        }

        if (!_launcher.IsRunning && !LlamaServerLauncher.IsPortInUse(_config.Port))
        {
            Log("Voice and Infer are the same model, so the inference server is being started to serve both.");
            StartServer();
        }

        var serving = _launcher.IsRunning || LlamaServerLauncher.IsPortInUse(_config.Port);
        if (!serving)
        {
            Log($"The Director has no server: Voice and Infer are the same model, but nothing is serving port {_config.Port}. Start the model server first.");
            AutomatonDebug.LogWarning("ModelLaunchViewModel.ShareInferenceServerWithDirector: Exit - nothing serving the inference port");
            return false;
        }

        // The shared server may hold an --api-key and, unlike the Director's own server,
        // has thinking left on. The key travels with the port here; the thinking is turned
        // off per request by the Director's own request parameters.
        PointDirectorAtPort(_config.Port, ReadApiKey(_config.ExtraArgs));
        Log($"The Director shares the inference server on port {_config.Port}; no second copy of the model is loaded.");

        AutomatonDebug.LogInfo($"ModelLaunchViewModel.ShareInferenceServerWithDirector: Exit - sharing port {_config.Port}");
        return true;
    }

    private bool StartDirector()
    {
        AutomatonDebug.LogInfo("ModelLaunchViewModel.StartDirector: Entry");

        // The whole point: one model file, one loaded copy. The Director is served by the
        // inference server rather than by a second llama-server holding the same weights.
        if (VoiceSharesInferenceModel())
        {
            return ShareInferenceServerWithDirector();
        }

        if (_directorLauncher.IsRunning)
        {
            Log("The Director model is already running from here.");
            return true;
        }

        var exe = LlamaServer.Trim();
        var model = _config.DirectorModel;

        if (!File.Exists(exe) || !File.Exists(model))
        {
            Log(string.IsNullOrWhiteSpace(model)
                ? "No voice model is set. Tick Voice next to a model in the list."
                : "llama-server or the voice model was not found. The Director runs on the llama-server path above, and on the model ticked Voice.");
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

        // The Director is shown photographs of the room by the room watch, and a model
        // loaded without its projector answers those with an apology rather than a
        // description. Discovered the same way the main server discovers it - the file
        // sits beside the model - so a multimodal model is multimodal here too.
        //
        // Inserted rather than appended: llama-server wants --mmproj alongside -m, and
        // the flag is only added when the file is actually there, so a text-only model
        // starts exactly as it did before.
        var directorMmproj = _scanner.ResolveMmproj(Path.GetDirectoryName(model), configuredPath: null);
        if (!string.IsNullOrWhiteSpace(directorMmproj) && File.Exists(directorMmproj))
        {
            args.InsertRange(2, ["--mmproj", directorMmproj]);
            Log($"The Director model has a projector beside it, so it can see images: {Path.GetFileName(directorMmproj)}");
        }
        else
        {
            Log("No projector was found beside the Director model, so it will not be able to see room camera frames.");
        }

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

            var ready = started || LlamaServerLauncher.IsPortInUse(_config.DirectorPort);
            if (ready)
            {
                // Undoes a previous share: the Director has its own server again, so the
                // endpoint comes back off the inference port - and its key with it, since
                // the Director's server is started without --api-key.
                PointDirectorAtPort(_config.DirectorPort, string.Empty);
            }

            AutomatonDebug.LogInfo($"ModelLaunchViewModel.StartDirector: Exit - ready={ready}, port={_config.DirectorPort}");
            return ready;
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
        _embeddingLauncher.Dispose();

        AutomatonDebug.LogInfo("ModelLaunchViewModel.Dispose: Exit");
    }
}
