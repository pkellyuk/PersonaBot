using System;
using System.Collections.ObjectModel;
using Automaton.Core.Models;
using Automaton.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Automaton.UI.ViewModels;

/// <summary>
/// The Director page's Max workers dropdown: how many workers run at once (1 to 10). A change is
/// saved to <see cref="DirectorConfig.MaxWorkers"/> and applied to the running Director at once,
/// so raising it starts queued goals without waiting for another turn.
/// </summary>
public partial class DirectorViewModel
{
    private IConfigService? _workerLimitConfig;
    private bool _loadingWorkerLimit;

    public ObservableCollection<int> WorkerLimitChoices { get; } = CreateWorkerLimitChoices();

    [ObservableProperty]
    private int _selectedWorkerLimit = 2;

    public bool CanChooseWorkerLimit => _workerLimitConfig != null;

    private static ObservableCollection<int> CreateWorkerLimitChoices()
    {
        var choices = new ObservableCollection<int>();
        for (var count = DirectorConfig.MinWorkers; count <= DirectorConfig.MaxWorkersLimit; count++)
        {
            choices.Add(count);
        }

        return choices;
    }

    /// <summary>Called once after construction with the app's config; shows the limit the Director is running with.</summary>
    public void InitialiseWorkerLimit(IConfigService? configService)
    {
        AutomatonDebug.Log($"DirectorViewModel.InitialiseWorkerLimit: Entry - config {(configService == null ? "missing" : "supplied")}, running limit={_director.MaxConcurrentWorkers}");
        _workerLimitConfig = configService;
        OnPropertyChanged(nameof(CanChooseWorkerLimit));

        _loadingWorkerLimit = true;
        try
        {
            // The Director's own limit, not the file: it is what is actually in force.
            SelectedWorkerLimit = DirectorConfig.ClampWorkers(_director.MaxConcurrentWorkers);
        }
        finally
        {
            _loadingWorkerLimit = false;
        }

        AutomatonDebug.Log($"DirectorViewModel.InitialiseWorkerLimit: Exit - showing {SelectedWorkerLimit}");
    }

    partial void OnSelectedWorkerLimitChanged(int value)
    {
        if (_loadingWorkerLimit)
        {
            return;
        }

        var limit = DirectorConfig.ClampWorkers(value);
        AutomatonDebug.Log($"DirectorViewModel.OnSelectedWorkerLimitChanged: Entry - {limit}");
        _director.SetMaxConcurrentWorkers(limit);

        if (_workerLimitConfig == null)
        {
            AutomatonDebug.LogWarning("DirectorViewModel.OnSelectedWorkerLimitChanged: Exit - applied but not saved, no settings service");
            return;
        }

        try
        {
            var config = _workerLimitConfig.LoadOrCreateConfig();
            config.Director ??= new DirectorConfig();
            config.Director.MaxWorkers = limit;
            _workerLimitConfig.SaveConfig(config);
            AutomatonDebug.Log($"DirectorViewModel.OnSelectedWorkerLimitChanged: Exit - saved max workers {limit}");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"DirectorViewModel.OnSelectedWorkerLimitChanged: saving max workers {limit} failed - {ex.GetType().Name}: {ex.Message}");
        }
    }
}
