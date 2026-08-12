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
    partial void OnSelectedRoleChanged(RoleItem? value)
    {
        OnPropertyChanged(nameof(CanDeleteSelectedRole));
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

                    var item = new RoleItem
                    {
                        Key = agent.Key,
                        Name = agent.Value.Name ?? agent.Key,
                        Description = agent.Value.Description ?? string.Empty,
                        SystemPrompt = agent.Value.SystemPrompt ?? string.Empty,
                        InvocationOption = invocationOption,
                        IsEnabled = !agent.Value.Disable,
                        OnPropertyChange = role =>
                        {
                            if (_suppressRoleChangeTracking)
                            {
                                return;
                            }

                            MarkSettingsChanged();
                        }
                    };

                    Roles.Add(item);
                }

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
            OnPropertyChange = role =>
            {
                MarkSettingsChanged();
            }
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

