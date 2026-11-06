using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia;
using Avalonia.Styling;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.UI.Models;
using Automaton.UI.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SyslogSeverity = Automaton.Core.Services.Syslog.Severity;

namespace Automaton.UI.ViewModels;

public partial class SettingsViewModel : ViewModelBase
{
    partial void OnSelectedProviderChanged(ProviderItem? value)
    {
        OnPropertyChanged(nameof(CanDeleteSelectedProvider));
    }


    private SettingsOperationResult LoadProviders()
    {
        return RunSettingsStep("[SETTINGS]->[PROVIDERS]->[LOADING]", "Load provider settings", () =>
        {
            Providers.Clear();
            AutomatonDebug.Log($"[SETTINGS]->[PROVIDERS]->[LOADING] Config has {_config.Providers.Count} providers");
            foreach (var provider in _config.Providers)
            {
                AutomatonDebug.Log($"[SETTINGS]->[PROVIDERS]->[LOADING] Provider: {provider.Key}, Type: {provider.Value.Type}");
                var item = new ProviderItem
                {
                    Key = provider.Key,
                    Name = provider.Key,
                    Type = provider.Value.Type,
                    ApiKey = provider.Value.ApiKey ?? string.Empty,
                    BaseUrl = provider.Value.BaseUrl ?? string.Empty,
                    DefaultModel = provider.Value.DefaultModel ?? string.Empty,
                    MaxContextTokens = provider.Value.MaxContextTokens ?? GetEffectiveContextLimitForProvider(provider.Key),
                    MaxOutputTokens = provider.Value.MaxOutputTokens,
                    ReasoningEffortLevels = provider.Value.ReasoningEffortLevels is { Count: > 0 } levels ? string.Join(", ", levels) : string.Empty,
                    SuggestReplies = provider.Value.SuggestReplies,
                    IsCloud = provider.Value.IsCloud,
                    IsEnabled = provider.Value.Enabled,
                    IsDefault = string.Equals(provider.Key, _config.DefaultProvider, StringComparison.OrdinalIgnoreCase),
                    OnPropertyChange = item =>
                    {
                        CheckSettingsResult(HandleProviderItemChanged(item));
                        MarkSettingsChanged();
                    }
                };
                foreach (var parameter in provider.Value.RequestParameters)
                {
                    item.RequestParameters.Add(CreateRequestParameterItem(parameter.Key, parameter.Value, item));
                }
                Providers.Add(item);
            }

            if (Providers.Any() && Providers.All(provider => !provider.IsDefault))
            {
                Providers[0].IsDefault = true;
            }

            if (Providers.Any())
            {
                var selectedKey = !string.IsNullOrWhiteSpace(_config.DefaultProvider)
                    ? _config.DefaultProvider
                    : _config.Llm.Provider;

                SelectedProvider = Providers.FirstOrDefault(provider =>
                    string.Equals(provider.Key, selectedKey, StringComparison.OrdinalIgnoreCase))
                    ?? Providers.First();

                AutomatonDebug.Log($"[SETTINGS]->[PROVIDERS]->[LOADING] Selected provider: {SelectedProvider.Key}");
            }

            StatusMessage = $"Loaded {_config.Providers.Count} provider(s)";
            OnPropertyChanged(nameof(CanDeleteSelectedProvider));
        });
    }

    [RelayCommand]
    private async Task AddProviderAsync()
    {
        var newKey = $"provider-{Providers.Count + 1}";
        while (_config.Providers.ContainsKey(newKey))
        {
            newKey = $"provider-{new Random().Next(1000)}";
        }

        var newItem = new ProviderItem
        {
            Key = newKey,
            Name = "New Provider",
            Type = "openai-compatible",
            ApiKey = string.Empty,
            BaseUrl = string.Empty,
            DefaultModel = string.Empty,
            MaxContextTokens = null,
            MaxOutputTokens = null,
            ReasoningEffortLevels = string.Empty,
            SuggestReplies = false,
            IsEnabled = true,
            IsDefault = !Providers.Any(),
            OnPropertyChange = item => 
                {
                    CheckSettingsResult(HandleProviderItemChanged(item));
                    MarkSettingsChanged();
                }
        };

        Providers.Add(newItem);
        SelectedProvider = newItem;
        MarkSettingsChanged();
        StatusMessage = $"Added new provider: {newKey}";
        OnPropertyChanged(nameof(CanDeleteSelectedProvider));
    }

    [RelayCommand]
    private async Task ShareProviderAsync()
    {
        if (SelectedProvider == null)
        {
            StatusMessage = "No provider selected to share.";
            return;
        }

        if (_remoteSessionService == null)
        {
            StatusMessage = "Connection service not available.";
            return;
        }

        // Get the provider config from the config
        if (!_config.Providers.TryGetValue(SelectedProvider.Key, out var providerConfig))
        {
            StatusMessage = $"Provider config not found for {SelectedProvider.Key}";
            return;
        }

        // Share the provider
        _remoteSessionService.ShareProvider(SelectedProvider.Key, providerConfig, SelectedProvider.Name);
        StatusMessage = "Provider broadcast sent";
        ProviderShareNotification?.Invoke(this, "Provider broadcast sent");
    }

    /// <summary>
    /// Sends every configured provider to the connected devices, one share each. A device
    /// that already has a provider of the same key keeps its own, as with a single share.
    /// </summary>
    [RelayCommand]
    private void ShareAllProviders()
    {
        if (_remoteSessionService == null)
        {
            StatusMessage = "Connection service not available.";
            return;
        }

        if (_config.Providers.Count == 0)
        {
            StatusMessage = "No providers to share.";
            return;
        }

        foreach (var (key, providerConfig) in _config.Providers.ToList())
        {
            var name = Providers.FirstOrDefault(p => p.Key == key)?.Name ?? key;
            _remoteSessionService.ShareProvider(key, providerConfig, name);
        }

        var message = $"Broadcast {_config.Providers.Count} provider(s)";
        AutomatonDebug.Log($"[SETTINGS]->[PROVIDERS]->[SHARE_ALL] {message}");
        StatusMessage = message;
        ProviderShareNotification?.Invoke(this, message);
    }

    [RelayCommand]
    private void DeleteProvider(string? key)
    {
        if (string.IsNullOrEmpty(key) || Providers.Count <= 1)
        {
            StatusMessage = "Cannot delete: at least one provider is required";
            return;
        }

        var item = Providers.FirstOrDefault(p => p.Key == key);
        if (item != null)
        {
            var deletedWasDefault = item.IsDefault;
            Providers.Remove(item);

            if (deletedWasDefault && Providers.Any())
            {
                Providers[0].IsDefault = true;
            }

            SelectedProvider = Providers.First();
            OnPropertyChanged(nameof(CanDeleteSelectedProvider));
        CheckSettingsResult(AutoSaveConfig());
            StatusMessage = $"Deleted provider: {key}";
        }
    }

    [RelayCommand]
    private void AddProviderRequestParameter()
    {
        if (SelectedProvider == null)
        {
            return;
        }

        SelectedProvider.RequestParameters.Add(new ProviderRequestParameterItem
        {
            // DeepSeek params are configured per provider, not hardcoded as defaults:
            // Name = "reasoning_effort",
            // ValueType = "string",
            // Value = "high",
            Name = string.Empty,
            ValueType = "string",
            Value = string.Empty,
            OnPropertyChange = _ => CheckSettingsResult(MarkProviderSettingsChanged())
        });
        CheckSettingsResult(MarkProviderSettingsChanged());
    }

    [RelayCommand]
    private void DeleteProviderRequestParameter(ProviderRequestParameterItem? parameter)
    {
        if (SelectedProvider == null || parameter == null)
        {
            return;
        }

        SelectedProvider.RequestParameters.Remove(parameter);
        CheckSettingsResult(MarkProviderSettingsChanged());
    }

    private SettingsOperationResult MarkProviderSettingsChanged()
    {
        return RunSettingsStep("[SETTINGS]->[PROVIDERS]->[DIRTY]", "Mark provider settings changed", () =>
        {
            MarkSettingsChanged();
        });
    }

    private bool CanMoveUp(ProviderItem? provider) => provider != null && Providers.IndexOf(provider) > 0;

    private bool CanMoveDown(ProviderItem? provider) => provider != null && Providers.IndexOf(provider) < Providers.Count - 1;

    private static ProviderRequestParameterItem CreateRequestParameterItem(
        string name,
        JsonElement value,
        ProviderItem provider)
    {
        var valueType = value.ValueKind switch
        {
            JsonValueKind.String => "string",
            JsonValueKind.Number => "number",
            JsonValueKind.True or JsonValueKind.False => "boolean",
            _ => "json"
        };

        return new ProviderRequestParameterItem
        {
            Name = name,
            ValueType = valueType,
            Value = value.ValueKind == JsonValueKind.String
                ? value.GetString() ?? string.Empty
                : value.GetRawText(),
            OnPropertyChange = _ => provider.OnPropertyChange?.Invoke(provider)
        };
    }

    /// <summary>
    /// The saved form of one provider row. Both saves go through this: the auto-save used to
    /// build its own copy without MaxOutputTokens or ReasoningEffortLevels, so every edit in the
    /// provider editor briefly wrote config.json without them.
    /// </summary>
    private static ProviderConfig BuildProviderConfig(ProviderItem item)
    {
        if (item == null)
        {
            throw new ArgumentNullException(nameof(item));
        }

        return new ProviderConfig
        {
            Type = item.Type,
            ApiKey = string.IsNullOrWhiteSpace(item.ApiKey) ? null : item.ApiKey,
            BaseUrl = string.IsNullOrWhiteSpace(item.BaseUrl) ? null : item.BaseUrl,
            DefaultModel = string.IsNullOrWhiteSpace(item.DefaultModel) ? null : item.DefaultModel,
            MaxContextTokens = item.MaxContextTokens,
            MaxOutputTokens = item.MaxOutputTokens,
            ReasoningEffortLevels = ReasoningEffortSettings.ParseLevels(item.ReasoningEffortLevels),
            Enabled = item.IsEnabled,
            SuggestReplies = item.SuggestReplies,
            IsCloud = item.IsCloud,
            RequestParameters = BuildRequestParameters(item)
        };
    }

    private static Dictionary<string, JsonElement> BuildRequestParameters(ProviderItem provider)
    {
        var parameters = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var parameter in provider.RequestParameters)
        {
            if (string.IsNullOrWhiteSpace(parameter.Name))
            {
                continue;
            }

            parameters[parameter.Name.Trim()] = parameter.ToJsonElement();
        }

        return parameters;
    }

    // Reordering commands
    [RelayCommand(CanExecute = nameof(CanMoveUp))]
    private void MoveUp(ProviderItem? provider)
    {
        if (provider == null) return;
        SelectedProvider = provider;

        int index = Providers.IndexOf(provider);
        if (index > 0)
        {
            Providers.RemoveAt(index);
            Providers.Insert(index - 1, provider);
            
            // Auto-save config and update live provider
            CheckSettingsResult(AutoSaveConfig());
            
            StatusMessage = $"Moved {provider.Name} up";
            MoveUpCommand.NotifyCanExecuteChanged();
            MoveDownCommand.NotifyCanExecuteChanged();
        }
    }

    [RelayCommand(CanExecute = nameof(CanMoveDown))]
    private void MoveDown(ProviderItem? provider)
    {
        if (provider == null) return;
        SelectedProvider = provider;

        int index = Providers.IndexOf(provider);
        if (index < Providers.Count - 1)
        {
            Providers.RemoveAt(index);
            Providers.Insert(index + 1, provider);
            
            // Auto-save config and update live provider
            CheckSettingsResult(AutoSaveConfig());
            
            StatusMessage = $"Moved {provider.Name} down";
            MoveUpCommand.NotifyCanExecuteChanged();
            MoveDownCommand.NotifyCanExecuteChanged();
        }
    }

    // Auto-save config and update live provider
    private SettingsOperationResult AutoSaveConfig()
    {
        return RunSettingsStep("[SETTINGS]->[PROVIDERS]->[SAVING]", "Auto-save provider settings", () =>
        {
            // Update providers from UI
            _config.Providers.Clear();
            foreach (var item in Providers)
            {
                _config.Providers[item.Key] = BuildProviderConfig(item);
            }

            var defaultProvider = Providers.FirstOrDefault(provider => provider.IsDefault) ?? Providers.FirstOrDefault();
            if (defaultProvider != null && _config.Providers.ContainsKey(defaultProvider.Key))
            {
                _config.DefaultProvider = defaultProvider.Key;
                DefaultProvider = defaultProvider.Key;
                _config.Llm.Provider = defaultProvider.Key;
                if (!string.IsNullOrWhiteSpace(defaultProvider.DefaultModel))
                {
                    _config.Llm.Model = defaultProvider.DefaultModel;
                }

                _config.Llm.ContextLimitTokens = defaultProvider.MaxContextTokens ?? _config.Llm.ContextLimitTokens;
            }

            _configService.SaveConfig(_config);
            HasUnsavedChanges = false;
            
            // Notify MainWindowViewModel that provider changed
            AutomatonDebug.Log("[SETTINGS]->[PROVIDERS]->[SAVING] OnProviderChanged called");
            OnProviderChanged();
        });
    }

    private int? GetEffectiveContextLimitForProvider(string providerKey)
    {
        if (string.Equals(_config.DefaultProvider, providerKey, StringComparison.OrdinalIgnoreCase))
        {
            return _config.Llm.ContextLimitTokens;
        }

        return _config.Providers.TryGetValue(providerKey, out var provider)
            ? provider.MaxContextTokens
            : null;
    }

    private SettingsOperationResult HandleProviderItemChanged(ProviderItem changedItem)
    {
        return RunSettingsStep("[SETTINGS]->[PROVIDERS]->[SELECTION]", "Apply provider item change", () =>
        {
            if (!changedItem.IsDefault)
            {
                return;
            }

            foreach (var provider in Providers.Where(provider => !ReferenceEquals(provider, changedItem) && provider.IsDefault))
            {
                provider.IsDefault = false;
            }
        });
    }
}

