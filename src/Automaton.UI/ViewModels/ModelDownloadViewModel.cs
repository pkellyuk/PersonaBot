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
/// The Download tab: list a Hugging Face repo's GGUF quantizations and fetch one.
///
/// A port of the WinUI Model Studio's Download page. It holds a reference to the Launch
/// tab for one reason, which is the whole point of the two living in one place: a model
/// that lands under the model root is offered for launching immediately, without a
/// rescan the user has to think to ask for.
/// </summary>
public sealed partial class ModelDownloadViewModel : ObservableObject, IDisposable
{
    private readonly ModelStudioConfigService _configService;
    private readonly ModelStudioConfig _config;
    private readonly ModelLaunchViewModel _launch;
    private readonly HuggingFaceModelClient _client = new();
    private readonly StringBuilder _log = new();

    private CancellationTokenSource? _downloadCts;
    private string _repoId = string.Empty;
    private string _lastTargetDir = string.Empty;
    private bool _disposed;

    public ObservableCollection<GgufGroup> Quants { get; } = [];

    [ObservableProperty] private string repoUrl = string.Empty;
    [ObservableProperty] private GgufGroup? selectedQuant;
    [ObservableProperty] private string statusText = "Idle";
    [ObservableProperty] private string logText = string.Empty;
    [ObservableProperty] private double progressValue;
    [ObservableProperty] private bool isBusy;
    [ObservableProperty] private string downloadDir = string.Empty;

    public ModelDownloadViewModel(
        ModelStudioConfigService configService,
        ModelStudioConfig config,
        ModelLaunchViewModel launch)
    {
        AutomatonDebug.LogInfo("ModelDownloadViewModel: Constructor entry");

        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _launch = launch ?? throw new ArgumentNullException(nameof(launch));

        // Backing field, so the persist handler does not fire during construction.
        downloadDir = _config.DownloadDir;

        AutomatonDebug.LogInfo("ModelDownloadViewModel: Constructor exit");
    }

    /// <summary>True while a download is running, which is the only thing that can be cancelled.</summary>
    public bool CanCancel => _downloadCts != null;

    /// <summary>
    /// Re-reads a config whose contents were replaced under us - the config file was
    /// switched for another one. A download in flight is left alone; it is writing to a
    /// folder that was chosen before the switch and finishing there is the right outcome.
    /// </summary>
    public void ReloadConfig()
    {
        DownloadDir = _config.DownloadDir;
    }

    /// <summary>
    /// Persists the download folder as soon as it changes, typed or browsed. The config
    /// instance is shared with the Launch tab, so this keeps one file in step.
    /// </summary>
    partial void OnDownloadDirChanged(string value)
    {
        _config.DownloadDir = string.IsNullOrWhiteSpace(value) ? @"D:\AI Models" : value.Trim();
        _configService.Save(_config);
    }

    [RelayCommand]
    private async Task Fetch()
    {
        AutomatonDebug.LogInfo($"ModelDownloadViewModel.Fetch: Entry - '{RepoUrl}'");

        if (IsBusy)
        {
            Log("Busy — wait for the current operation to finish.");
            return;
        }

        var repoId = HuggingFaceModelClient.ExtractRepoId(RepoUrl);
        if (string.IsNullOrEmpty(repoId))
        {
            Log("Paste a Hugging Face repo URL, or an org/name.");
            StatusText = "Not a repository";
            return;
        }

        _repoId = repoId;
        IsBusy = true;
        StatusText = "Fetching...";
        Log($"Fetching the file list for {repoId}");

        try
        {
            var groups = await _client.FetchGroupsAsync(repoId);

            Quants.Clear();
            foreach (var group in groups)
            {
                Quants.Add(group);
            }

            if (Quants.Count == 0)
            {
                StatusText = "No GGUF files in that repo";
                Log("That repo contains no GGUF files.");
            }
            else
            {
                StatusText = $"{Quants.Count} GGUF selection(s)";
                SelectedQuant = Quants[0];
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"ModelDownloadViewModel.Fetch: {ex.GetType().Name}: {ex.Message}");
            Log($"Fetch failed: {ex.Message}");
            StatusText = "Fetch failed";
        }
        finally
        {
            IsBusy = false;
        }

        AutomatonDebug.LogInfo("ModelDownloadViewModel.Fetch: Exit");
    }

    [RelayCommand]
    private async Task DownloadSelected()
    {
        AutomatonDebug.LogInfo("ModelDownloadViewModel.DownloadSelected: Entry");

        if (IsBusy)
        {
            Log("Busy — wait for the current operation to finish.");
            return;
        }

        if (SelectedQuant == null)
        {
            Log("Choose a quantization to download.");
            return;
        }

        var group = SelectedQuant;
        var downloadRoot = string.IsNullOrWhiteSpace(DownloadDir) ? @"D:\AI Models" : DownloadDir.Trim();

        IsBusy = true;
        ProgressValue = 0;
        StatusText = "Downloading...";
        Log($"Downloading {group.Label} — {group.Files.Count} file(s), {group.SizeDisplay}");

        var cts = new CancellationTokenSource();
        _downloadCts = cts;
        OnPropertyChanged(nameof(CanCancel));

        // Both callbacks are raised from the download's own thread, so they cross onto the
        // UI thread before touching bound state.
        var progress = new Progress<int>(percent => Dispatcher.UIThread.Post(() => ProgressValue = percent));
        void LogFromDownload(string message) => Dispatcher.UIThread.Post(() => Log(message));

        try
        {
            _lastTargetDir = await _client.DownloadAsync(
                _repoId, group, downloadRoot, progress, LogFromDownload, cts.Token);

            ProgressValue = 100;
            StatusText = $"Downloaded {group.Label}";
            Log($"Finished: {_lastTargetDir}");

            RefreshLaunchIfUnderModelRoot();
        }
        catch (OperationCanceledException)
        {
            StatusText = "Download cancelled";
            Log("Download cancelled. Partly written files are left in place.");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"ModelDownloadViewModel.DownloadSelected: {ex.GetType().Name}: {ex.Message}");
            Log($"Download failed: {ex.Message}");
            StatusText = "Download failed";
        }
        finally
        {
            _downloadCts = null;
            cts.Dispose();
            IsBusy = false;
            OnPropertyChanged(nameof(CanCancel));
        }

        AutomatonDebug.LogInfo("ModelDownloadViewModel.DownloadSelected: Exit");
    }

    /// <summary>
    /// Stops an in-flight download. A multi-gigabyte quant chosen by mistake is otherwise
    /// unstoppable short of closing the app.
    /// </summary>
    [RelayCommand]
    private void CancelDownload()
    {
        if (_downloadCts == null)
        {
            return;
        }

        AutomatonDebug.LogInfo("ModelDownloadViewModel.CancelDownload: cancelling");
        Log("Cancelling...");

        try
        {
            _downloadCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The download finished between the click and here.
        }
    }

    [RelayCommand]
    private void OpenDownloadFolder()
    {
        var folder = string.IsNullOrEmpty(_lastTargetDir)
            ? (string.IsNullOrWhiteSpace(DownloadDir) ? @"D:\AI Models" : DownloadDir.Trim())
            : _lastTargetDir;

        if (!Directory.Exists(folder))
        {
            Log("That folder does not exist yet.");
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo { FileName = folder, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"ModelDownloadViewModel.OpenDownloadFolder: {ex.GetType().Name}: {ex.Message}");
        }
    }

    [RelayCommand]
    private async Task BrowseDownloadDir()
    {
        var folder = await StoragePickers.PickFolderAsync("Choose the download folder", DownloadDir);
        if (folder == null)
        {
            return;
        }

        DownloadDir = folder;
    }

    /// <summary>
    /// Rescans the Launch tab when the download landed somewhere it would be found. A
    /// download to an unrelated folder is not a reason to rescan the model root.
    /// </summary>
    private void RefreshLaunchIfUnderModelRoot()
    {
        if (string.IsNullOrEmpty(_lastTargetDir))
        {
            return;
        }

        var modelRoot = _launch.ResolvedModelRoot;
        if (string.IsNullOrWhiteSpace(modelRoot))
        {
            return;
        }

        try
        {
            var fullRoot = Path.GetFullPath(modelRoot);
            var fullTarget = Path.GetFullPath(_lastTargetDir);

            if (!fullTarget.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
            {
                Log("Downloaded outside the model root, so the model list was not changed.");
                return;
            }

            Log("Rescanning the model root to include the new download.");
            _ = _launch.LoadModelsAsync();
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"ModelDownloadViewModel.RefreshLaunchIfUnderModelRoot: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void Log(string message)
    {
        _log.AppendLine(message);

        const int MaximumLogChars = 100_000;
        if (_log.Length > MaximumLogChars)
        {
            _log.Remove(0, _log.Length - MaximumLogChars);
        }

        LogText = _log.ToString();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        // An in-flight download would otherwise keep writing after the app has gone.
        try
        {
            _downloadCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already finished.
        }
    }
}
