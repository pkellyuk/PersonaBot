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
    /// <summary>The first model choice for a role: whatever the chat it reviews is using.</summary>
    public const string RoleSameAsChatChoice = "Same as the chat";

    /// <summary>"Same as the chat", then every enabled provider (and any a role names that is not).</summary>
    public ObservableCollection<string> RoleProviderChoices { get; } = new();

    private bool _roleProviderChoicesHooked;

    /// <summary>The selected role's provider default model, shown as the model box's watermark.</summary>
    public string SelectedRoleModelWatermark =>
        SelectedRole is { HasOwnModel: true } role
        && Providers.FirstOrDefault(provider => string.Equals(provider.Key, role.ProviderChoice, StringComparison.OrdinalIgnoreCase)) is { DefaultModel.Length: > 0 } provider
            ? $"{provider.DefaultModel} (the provider's default)"
            : "the provider's default model";

    partial void OnSelectedRoleChanged(RoleItem? value)
    {
        OnPropertyChanged(nameof(CanDeleteSelectedRole));
        OnPropertyChanged(nameof(SelectedRoleModelWatermark));
    }

    private void OnRoleItemChanged(RoleItem role)
    {
        if (ReferenceEquals(role, SelectedRole))
        {
            OnPropertyChanged(nameof(SelectedRoleModelWatermark));
        }

        if (_suppressRoleChangeTracking)
        {
            return;
        }

        MarkSettingsChanged();
    }

    /// <summary>Keeps the model choices in step with the Providers list as providers are added, renamed or removed.</summary>
    private void HookRoleProviderChoices()
    {
        if (_roleProviderChoicesHooked)
        {
            return;
        }

        _roleProviderChoicesHooked = true;
        Providers.CollectionChanged += (_, _) => RefreshRoleProviderChoices();
    }

    /// <summary>
    /// Rebuilds the model choices without disturbing any role's pick. Clearing a ComboBox's
    /// items writes null back through its binding, so each role's choice is put back after.
    /// A provider a role names that is not enabled stays listed: dropping it would silently move
    /// the role onto the chat's model at the next save, which is exactly what it was set to avoid.
    /// </summary>
    private void RefreshRoleProviderChoices()
    {
        var picks = Roles.Select(role => (role, choice: role.ProviderChoice)).ToList();
        var wasSuppressed = _suppressRoleChangeTracking;
        _suppressRoleChangeTracking = true;
        try
        {
            RoleProviderChoices.Clear();
            RoleProviderChoices.Add(RoleSameAsChatChoice);
            foreach (var provider in Providers.Where(provider => provider.IsEnabled && !string.IsNullOrWhiteSpace(provider.Key)))
            {
                RoleProviderChoices.Add(provider.Key);
            }

            foreach (var (_, choice) in picks)
            {
                if (!string.IsNullOrWhiteSpace(choice)
                    && !RoleProviderChoices.Any(existing => string.Equals(existing, choice, StringComparison.OrdinalIgnoreCase)))
                {
                    AutomatonDebug.LogWarning($"[SETTINGS]->[ROLES] a role names provider '{choice}', which is not an enabled provider; kept so the role is skipped rather than moved");
                    RoleProviderChoices.Add(choice);
                }
            }

            foreach (var (role, choice) in picks)
            {
                role.ProviderChoice = string.IsNullOrWhiteSpace(choice)
                    ? RoleSameAsChatChoice
                    : RoleProviderChoices.First(existing => string.Equals(existing, choice, StringComparison.OrdinalIgnoreCase));
            }
        }
        finally
        {
            _suppressRoleChangeTracking = wasSuppressed;
        }

        AutomatonDebug.Log($"[SETTINGS]->[ROLES] model choices: {string.Join(", ", RoleProviderChoices)}");
        OnPropertyChanged(nameof(SelectedRoleModelWatermark));
    }

    partial void OnSystemPromptTemplateChanged(string value)
    {
        var savedTemplate = string.IsNullOrWhiteSpace(_appSettings.SystemPromptTemplate)
            ? Services.SystemPromptTemplate.Default
            : _appSettings.SystemPromptTemplate;

        if (!string.Equals(savedTemplate, value, StringComparison.Ordinal))
        {
            MarkSettingsChanged();
        }
    }

    [RelayCommand]
    private void ResetSystemPromptTemplate()
    {
        SystemPromptTemplate = Services.SystemPromptTemplate.Default;
        MarkUnsavedChanges();
    }

    partial void OnDreamPromptTemplateChanged(string value)
    {
        var savedTemplate = string.IsNullOrWhiteSpace(_appSettings.DreamPromptTemplate)
            ? Services.DreamPromptTemplate.Default
            : _appSettings.DreamPromptTemplate;

        if (!string.Equals(savedTemplate, value, StringComparison.Ordinal))
        {
            MarkSettingsChanged();
        }
    }

    [RelayCommand]
    private void ResetDreamPromptTemplate()
    {
        DreamPromptTemplate = Services.DreamPromptTemplate.Default;
        MarkUnsavedChanges();
    }

    partial void OnDirectorSystemPromptChanged(string value)
    {
        var savedPrompt = string.IsNullOrWhiteSpace(_config.Director.SystemPrompt)
            ? Automaton.AI.Director.DirectorConversationService.SystemPrompt
            : _config.Director.SystemPrompt;

        if (!string.Equals(savedPrompt, value, StringComparison.Ordinal))
        {
            MarkSettingsChanged();
        }
    }

    [RelayCommand]
    private void ResetDirectorSystemPrompt()
    {
        DirectorSystemPrompt = Automaton.AI.Director.DirectorConversationService.SystemPrompt;
        MarkUnsavedChanges();
    }

    private SettingsOperationResult LoadRoles()
    {
        return RunSettingsStep("[SETTINGS]->[ROLES]->[LOADING]", "Load role settings", () =>
        {
            _suppressRoleChangeTracking = true;
            try
            {
                Roles.Clear();
                foreach (var agent in _config.Agents)
                {
                    var invocationOption = AvailableRoleInvocationModes.FirstOrDefault(option =>
                        string.Equals(option.Key, agent.Value.InvokeWhen, StringComparison.OrdinalIgnoreCase))
                        ?? AvailableRoleInvocationModes[0];

                    var ownProvider = string.IsNullOrWhiteSpace(agent.Value.Provider) ? null : agent.Value.Provider.Trim();
                    var item = new RoleItem
                    {
                        Key = agent.Key,
                        LoadedKey = agent.Key,
                        Name = agent.Value.Name ?? agent.Key,
                        Description = agent.Value.Description ?? string.Empty,
                        SystemPrompt = agent.Value.SystemPrompt ?? string.Empty,
                        InvocationOption = invocationOption,
                        IsEnabled = !agent.Value.Disable,
                        ProviderChoice = ownProvider ?? RoleSameAsChatChoice,
                        Model = ownProvider == null ? string.Empty : agent.Value.Model?.Trim() ?? string.Empty,
                        OnPropertyChange = OnRoleItemChanged
                    };

                    AutomatonDebug.Log($"[SETTINGS]->[ROLES]->[LOADING] role '{agent.Key}' on {(ownProvider == null ? "the chat's model" : $"{ownProvider}:{(string.IsNullOrWhiteSpace(item.Model) ? "(its default)" : item.Model)}")}");
                    Roles.Add(item);
                }

                HookRoleProviderChoices();
                RefreshRoleProviderChoices();
                SelectedRole = Roles.Any() ? Roles.First() : null;
                OnPropertyChanged(nameof(CanDeleteSelectedRole));
            }
            finally
            {
                _suppressRoleChangeTracking = false;
            }
        });
    }

    [RelayCommand]
    private void AddRole()
    {
        var newKey = $"role-{Roles.Count + 1}";
        while (_config.Agents.ContainsKey(newKey) || Roles.Any(role => string.Equals(role.Key, newKey, StringComparison.OrdinalIgnoreCase)))
        {
            newKey = $"role-{Random.Shared.Next(1000, 9999)}";
        }

        var newItem = new RoleItem
        {
            Key = newKey,
            Name = $"New Role {Roles.Count + 1}",
            Description = string.Empty,
            SystemPrompt = string.Empty,
            InvocationOption = AvailableRoleInvocationModes[0],
            IsEnabled = true,
            ProviderChoice = RoleSameAsChatChoice,
            OnPropertyChange = OnRoleItemChanged
        };

        Roles.Add(newItem);
        SelectedRole = newItem;
        MarkSettingsChanged();
        StatusMessage = $"Added new role: {newItem.Name}";
        OnPropertyChanged(nameof(CanDeleteSelectedRole));
    }

    [RelayCommand]
    private void DeleteRole(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        var item = Roles.FirstOrDefault(role => string.Equals(role.Key, key, StringComparison.OrdinalIgnoreCase));
        if (item == null)
        {
            return;
        }

        Roles.Remove(item);
        SelectedRole = Roles.FirstOrDefault();
        MarkSettingsChanged();
        StatusMessage = $"Deleted role: {key}";
        OnPropertyChanged(nameof(CanDeleteSelectedRole));
    }
}

