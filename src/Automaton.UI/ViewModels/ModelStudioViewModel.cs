using Automaton.Core.ModelStudio;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.UI.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Automaton.UI.ViewModels;

/// <summary>
/// The Models section: launch a local GGUF model, download one from Hugging Face, or
/// generate images and video with stable-diffusion.cpp.
///
/// Both tabs share one config instance, so a setting changed on either is the setting the
/// other sees, and one file is written. That sharing is also why the config file can be
/// moved while the section is open: the instance stays, its contents are replaced, and
/// both tabs are told to re-read it - nothing is torn down, so a running server survives.
/// </summary>
public sealed partial class ModelStudioViewModel : ObservableObject, IDisposable
{
    private readonly ModelStudioConfigService _configService;
    private readonly ModelStudioConfig _config;

    /// <summary>
    /// Where the chosen config location is remembered. Null in tests and anywhere the
    /// location is passed in directly, in which case a change is not persisted.
    /// </summary>
    private readonly SettingsService? _settingsService;

    private bool _disposed;

    [ObservableProperty]
    private int selectedTabIndex;

    /// <param name="appConfig">
    /// The application's own config, so the Launch tab can point the Director at whichever
    /// server actually holds its model. Null outside the running app, where there is no
    /// Director to point anywhere.
    /// </param>
    /// <param name="appConfigService">Where a change to <paramref name="appConfig"/> is persisted.</param>
    public ModelStudioViewModel(
        string? configPath = null,
        SettingsService? settingsService = null,
        AppConfig? appConfig = null,
        IConfigService? appConfigService = null)
    {
        AutomatonDebug.LogInfo("ModelStudioViewModel: Constructor entry");

        _settingsService = settingsService;
        _configService = new ModelStudioConfigService(configPath);
        _config = _configService.Load();

        Launch = new ModelLaunchViewModel(_configService, _config, appConfig, appConfigService);
        Download = new ModelDownloadViewModel(_configService, _config, Launch);
        Images = new DiffusionViewModel(_configService, _config);
        Faces = new FaceDetectViewModel(appConfigService);
        Control = new ModelControlViewModel(Launch, appConfigService, Faces);

        AutomatonDebug.LogInfo($"ModelStudioViewModel: Constructor exit - config {_configService.ConfigPath}");
    }

    public ModelLaunchViewModel Launch { get; }

    public ModelDownloadViewModel Download { get; }

    /// <summary>The Images tab: stable-diffusion.cpp image and video generation.</summary>
    public DiffusionViewModel Images { get; }

    /// <summary>The Control tab: Start and Stop for every model server, and all of them at once.</summary>
    public ModelControlViewModel Control { get; }

    /// <summary>The Faces tab: the face server (FaceDetect's YOLO26 + InsightFace), its camera and the registered people.</summary>
    public FaceDetectViewModel Faces { get; }

    /// <summary>The Control tab's position in the tab strip.</summary>
    public const int ControlTabIndex = 3;

    /// <summary>The Faces tab's position in the tab strip.</summary>
    public const int FacesTabIndex = 4;

    partial void OnSelectedTabIndexChanged(int value)
    {
        Control.SetVisible(value == ControlTabIndex);
        Faces.SetVisible(value == FacesTabIndex);
    }

    /// <summary>The file both tabs read and write. Shown in the UI because it is not obvious.</summary>
    public string ConfigPath => _configService.ConfigPath;

    /// <summary>
    /// Warns when the config lives somewhere a build can delete. Only reachable now by
    /// choosing such a folder, but that is exactly when saying so is worth it.
    /// </summary>
    public bool IsConfigInBuildOutput => _configService.IsInBuildOutput;

    public string ConfigWarning => IsConfigInBuildOutput
        ? "This config lives in a build output folder. Cleaning or rebuilding that project will delete it."
        : string.Empty;

    /// <summary>
    /// Moves the config to another folder, or adopts the one already there.
    ///
    /// A folder holding a config is opened as-is - that is how a machine points at a
    /// synced or shared copy. An empty folder gets the current settings written into it,
    /// so choosing somewhere new never loses what is on screen.
    /// </summary>
    [RelayCommand]
    private async Task ChangeConfigLocation()
    {
        var folder = await StoragePickers.PickFolderAsync(
            "Choose the folder for the model config",
            Path.GetDirectoryName(ConfigPath));

        if (folder == null)
        {
            return;
        }

        UseConfigAt(Path.Combine(folder, ModelStudioConfigService.ConfigFileName));
    }

    /// <summary>Back to Automaton's own per-user file.</summary>
    [RelayCommand]
    private void UseDefaultConfigLocation() => UseConfigAt(ModelStudioConfigService.DefaultConfigPath);

    private void UseConfigAt(string path)
    {
        AutomatonDebug.LogInfo($"ModelStudioViewModel.UseConfigAt: Entry - '{path}'");

        if (string.Equals(Path.GetFullPath(path), ConfigPath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _configService.UseConfigPath(path);

        if (File.Exists(ConfigPath))
        {
            _config.CopyFrom(_configService.Load());
        }
        else
        {
            _configService.Save(_config);
        }

        Launch.ReloadConfigAsync().FireAndForget();
        Download.ReloadConfig();
        Images.ReloadFromConfig();

        OnPropertyChanged(nameof(ConfigPath));
        OnPropertyChanged(nameof(IsConfigInBuildOutput));
        OnPropertyChanged(nameof(ConfigWarning));

        RememberConfigLocation();

        AutomatonDebug.LogInfo($"ModelStudioViewModel.UseConfigAt: Exit - using {ConfigPath}");
    }

    /// <summary>
    /// Stores the location in Automaton's settings. The default is stored as null, so a
    /// later change to where the default lives is picked up rather than being pinned to
    /// wherever it happened to be the day the user last pressed the button.
    /// </summary>
    private void RememberConfigLocation()
    {
        if (_settingsService == null)
        {
            return;
        }

        try
        {
            var settings = _settingsService.LoadSettings();
            settings.ModelConfigPath =
                string.Equals(ConfigPath, ModelStudioConfigService.DefaultConfigPath, StringComparison.OrdinalIgnoreCase)
                    ? null
                    : ConfigPath;

            _settingsService.SaveSettings(settings);
        }
        catch (Exception ex)
        {
            AppErrorReporter.Report("Failed to remember the model config location", ex);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        AutomatonDebug.LogInfo("ModelStudioViewModel.Dispose: Entry");

        Launch.Dispose();
        Download.Dispose();
        Images.Dispose();
        Control.Dispose();
        Faces.Dispose();

        AutomatonDebug.LogInfo("ModelStudioViewModel.Dispose: Exit");
    }
}
