using Automaton.Core.ModelStudio;
using Automaton.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Automaton.UI.ViewModels;

/// <summary>
/// The Models section: launch a local GGUF model, or download one from Hugging Face.
///
/// A port of the WinUI Model Studio, which merged the two Python tools. It keeps that
/// shape - one Launch tab, one Download tab, one config - because the payoff of the merge
/// is that a model downloaded on one tab appears on the other without a restart.
///
/// This type owns the config and hands the same instance to both tabs, so a setting
/// changed on either is the setting the other sees, and one <c>config.json</c> is written.
/// </summary>
public sealed partial class ModelStudioViewModel : ObservableObject, IDisposable
{
    private readonly ModelStudioConfigService _configService;
    private readonly ModelStudioConfig _config;
    private bool _disposed;

    [ObservableProperty]
    private int selectedTabIndex;

    public ModelStudioViewModel(string? configPath = null)
    {
        AutomatonDebug.LogInfo("ModelStudioViewModel: Constructor entry");

        _configService = new ModelStudioConfigService(configPath);
        _config = _configService.Load();

        Launch = new ModelLaunchViewModel(_configService, _config);
        Download = new ModelDownloadViewModel(_configService, _config, Launch);

        AutomatonDebug.LogInfo($"ModelStudioViewModel: Constructor exit - config {_configService.ConfigPath}");
    }

    public ModelLaunchViewModel Launch { get; }

    public ModelDownloadViewModel Download { get; }

    /// <summary>The file both tabs read and write. Shown in the UI because it is not obvious.</summary>
    public string ConfigPath => _configService.ConfigPath;

    /// <summary>
    /// Warns when the config lives somewhere a build can delete.
    ///
    /// It currently does: the file is shared with the Python launcher and the WinUI Model
    /// Studio, and those keep it beside a build output. Saying so in the UI is the cheap
    /// half of the fix.
    /// </summary>
    public bool IsConfigInBuildOutput => _configService.IsInBuildOutput;

    public string ConfigWarning => IsConfigInBuildOutput
        ? "This config lives in a build output folder, shared with the Python and WinUI tools. Cleaning or rebuilding those will delete it."
        : string.Empty;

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

        AutomatonDebug.LogInfo("ModelStudioViewModel.Dispose: Exit");
    }
}
