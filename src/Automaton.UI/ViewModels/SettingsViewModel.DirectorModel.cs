using System.Collections.ObjectModel;
using System.Collections.Specialized;
using Automaton.Core.Models;
using Automaton.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Automaton.UI.ViewModels;

/// <summary>
/// Settings -> Director model: whether the Director's conversation runs on its own local
/// server or on one of the app's providers (a hosted model such as DeepSeek V4 Flash), and the
/// limits and thinking level used there. Saved with the rest of Settings; the Director picks
/// the change up at the start of its next turn.
/// </summary>
public partial class SettingsViewModel
{
    /// <summary>The first choice: the Director's own llama-server, as configured on the Launch tab.</summary>
    public const string DirectorLocalChoice = "Local server (the Director's own)";

    /// <summary>The first thinking choice: send nothing, so the provider's own parameters decide.</summary>
    public const string DirectorEffortProviderDefault = "as the provider sets it";

    public ObservableCollection<string> DirectorModelChoices { get; } = new();

    public ObservableCollection<string> DirectorReasoningChoices { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDirectorOnProvider))]
    [NotifyPropertyChangedFor(nameof(DirectorModelSummary))]
    private string _selectedDirectorModelChoice = DirectorLocalChoice;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DirectorModelSummary))]
    private string _directorProviderModel = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DirectorModelSummary))]
    private string _directorReasoningEffort = "none";

    [ObservableProperty]
    private decimal? _directorProviderMaxTokens = 4096;

    [ObservableProperty]
    private decimal? _directorProviderContextLimit = 65536;

    private bool _loadingDirectorModel;
    private bool _directorModelChoicesHooked;

    public bool IsDirectorOnProvider => !string.Equals(SelectedDirectorModelChoice, DirectorLocalChoice, StringComparison.Ordinal);

    /// <summary>The selected provider's default model, shown as the model box's watermark.</summary>
    public string DirectorProviderModelWatermark =>
        FindDirectorProvider(SelectedDirectorModelChoice)?.DefaultModel is { Length: > 0 } model
            ? $"{model} (the provider's default)"
            : "the provider's default model";

    public string DirectorModelSummary => IsDirectorOnProvider
        ? $"The Director's conversation runs on {SelectedDirectorModelChoice}" +
          $" ({(string.IsNullOrWhiteSpace(DirectorProviderModel) ? "its default model" : DirectorProviderModel.Trim())}, thinking {DirectorReasoningEffort})." +
          " The room watch and the voice filter stay on the local server. Each turn is a paid request."
        : $"The Director runs on its own local server ({_config.Director.BaseUrl}, {_config.Director.Model}).";

    /// <summary>Called while the settings load, so the saved values show without marking a change.</summary>
    private void LoadDirectorModelSettings()
    {
        var director = _config.Director ?? new DirectorConfig();
        AutomatonDebug.Log($"[SETTINGS]->[DIRECTOR_MODEL]->[LOADING] provider='{director.Provider}', model='{director.ProviderModel}', effort='{director.ProviderReasoningEffort}'");
        HookDirectorModelChoices();
        _loadingDirectorModel = true;
        try
        {
            RefreshDirectorModelChoices(director.Provider);
            DirectorProviderModel = director.ProviderModel ?? string.Empty;
            DirectorProviderMaxTokens = director.ProviderMaxTokens > 0 ? director.ProviderMaxTokens : 4096;
            DirectorProviderContextLimit = director.ProviderContextLimitTokens > 0 ? director.ProviderContextLimitTokens : 65536;
            RefreshDirectorReasoningChoices(string.IsNullOrWhiteSpace(director.ProviderReasoningEffort)
                ? DirectorEffortProviderDefault
                : director.ProviderReasoningEffort);
        }
        finally
        {
            _loadingDirectorModel = false;
        }

        OnPropertyChanged(nameof(DirectorModelSummary));
        OnPropertyChanged(nameof(DirectorProviderModelWatermark));
    }

    /// <summary>Called by Save, before the config is written.</summary>
    private void ApplyDirectorModelSettings()
    {
        var director = _config.Director ??= new DirectorConfig();
        director.Provider = IsDirectorOnProvider ? SelectedDirectorModelChoice : string.Empty;
        director.ProviderModel = DirectorProviderModel?.Trim() ?? string.Empty;
        director.ProviderReasoningEffort = string.Equals(DirectorReasoningEffort, DirectorEffortProviderDefault, StringComparison.Ordinal)
            ? string.Empty
            : ReasoningEffortSettings.Normalize(DirectorReasoningEffort) ?? string.Empty;
        director.ProviderMaxTokens = DirectorProviderMaxTokens is > 0 ? (int)DirectorProviderMaxTokens.Value : 4096;
        director.ProviderContextLimitTokens = DirectorProviderContextLimit is > 0 ? (int)DirectorProviderContextLimit.Value : 65536;
        AutomatonDebug.Log($"[SETTINGS]->[DIRECTOR_MODEL]->[SAVING] provider='{director.Provider}', model='{director.ProviderModel}', effort='{director.ProviderReasoningEffort}', maxTokens={director.ProviderMaxTokens}, context={director.ProviderContextLimitTokens}");
    }

    /// <summary>Keeps the choices in step with the Providers list as providers are added, renamed or removed.</summary>
    private void HookDirectorModelChoices()
    {
        if (_directorModelChoicesHooked)
        {
            return;
        }

        _directorModelChoicesHooked = true;
        Providers.CollectionChanged += (_, _) => RefreshDirectorModelChoices(IsDirectorOnProvider ? SelectedDirectorModelChoice : null);
    }

    private void RefreshDirectorModelChoices(string? keep)
    {
        var wasLoading = _loadingDirectorModel;
        _loadingDirectorModel = true;
        try
        {
            DirectorModelChoices.Clear();
            DirectorModelChoices.Add(DirectorLocalChoice);
            foreach (var provider in Providers.Where(provider => provider.IsEnabled && !string.IsNullOrWhiteSpace(provider.Key)))
            {
                DirectorModelChoices.Add(provider.Key);
            }

            var match = string.IsNullOrWhiteSpace(keep)
                ? null
                : DirectorModelChoices.FirstOrDefault(choice => string.Equals(choice, keep.Trim(), StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(keep) && match == null)
            {
                AutomatonDebug.LogWarning($"[SETTINGS]->[DIRECTOR_MODEL] provider '{keep}' is not an enabled provider; showing the local server");
            }

            SelectedDirectorModelChoice = match ?? DirectorLocalChoice;
        }
        finally
        {
            _loadingDirectorModel = wasLoading;
        }
    }

    /// <summary>The thinking levels the chosen provider understands, after "as the provider sets it".</summary>
    private void RefreshDirectorReasoningChoices(string? keep)
    {
        var provider = FindDirectorProvider(SelectedDirectorModelChoice);
        var ladder = provider == null
            ? ReasoningEffortSettings.CycleOrder
            : ReasoningEffortSettings.ParseLevels(provider.ReasoningEffortLevels) ?? (IReadOnlyList<string>)ReasoningEffortSettings.CycleOrder;

        var wasLoading = _loadingDirectorModel;
        _loadingDirectorModel = true;
        try
        {
            DirectorReasoningChoices.Clear();
            DirectorReasoningChoices.Add(DirectorEffortProviderDefault);
            foreach (var level in ladder)
            {
                DirectorReasoningChoices.Add(level);
            }

            var wanted = string.IsNullOrWhiteSpace(keep) ? "none" : keep.Trim();
            DirectorReasoningEffort = DirectorReasoningChoices.FirstOrDefault(choice => string.Equals(choice, wanted, StringComparison.OrdinalIgnoreCase))
                ?? (DirectorReasoningChoices.Contains("none") ? "none" : DirectorEffortProviderDefault);
        }
        finally
        {
            _loadingDirectorModel = wasLoading;
        }
    }

    private ProviderItem? FindDirectorProvider(string? key) =>
        string.IsNullOrWhiteSpace(key) || string.Equals(key, DirectorLocalChoice, StringComparison.Ordinal)
            ? null
            : Providers.FirstOrDefault(provider => string.Equals(provider.Key, key, StringComparison.OrdinalIgnoreCase));

    partial void OnSelectedDirectorModelChoiceChanged(string value)
    {
        OnPropertyChanged(nameof(DirectorProviderModelWatermark));
        if (_loadingDirectorModel)
        {
            return;
        }

        AutomatonDebug.Log($"[SETTINGS]->[DIRECTOR_MODEL] choice '{value}'");
        RefreshDirectorReasoningChoices(DirectorReasoningEffort);
        MarkSettingsChanged();
    }

    partial void OnDirectorProviderModelChanged(string value) => MarkDirectorModelChanged();

    partial void OnDirectorReasoningEffortChanged(string value) => MarkDirectorModelChanged();

    partial void OnDirectorProviderMaxTokensChanged(decimal? value) => MarkDirectorModelChanged();

    partial void OnDirectorProviderContextLimitChanged(decimal? value) => MarkDirectorModelChanged();

    private void MarkDirectorModelChanged()
    {
        if (!_loadingDirectorModel)
        {
            MarkSettingsChanged();
        }
    }
}
