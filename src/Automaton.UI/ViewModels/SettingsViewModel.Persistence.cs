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
    [RelayCommand]
    private async Task SaveAsync()
    {
        AutomatonDebug.Log("[SETTINGS]->[SAVING] Save button pressed");
        Console.WriteLine("[SETTINGS]->[SAVING] Save button pressed");

        // Validate all providers first
        var validationErrors = ValidateSettings();
        if (validationErrors.Any())
        {
            AutomatonDebug.Log($"[SETTINGS]->[VALIDATING]->[FAILED] Save validation failed: {string.Join("; ", validationErrors)}");
            Console.WriteLine($"[SettingsViewModel] Save validation failed: {string.Join("; ", validationErrors)}");
            StatusMessage = $"Validation failed: {string.Join("; ", validationErrors)}";
            AppErrorReporter.ReportMessage("Settings validation failed", StatusMessage, string.Join(Environment.NewLine, validationErrors));
            return;
        }

        IsSaving = true;
        SaveProgressMessage = "Starting save...";
        StatusMessage = "Saving...";
        AutomatonDebug.Log("[SETTINGS]->[SAVING]->[START] Save started");
        Console.WriteLine("[SettingsViewModel] Save started");

        try
        {
            CheckSettingsResult(RunSettingsStep("[SETTINGS]->[SYSTEM_PROMPT]->[SAVING]", "Save system prompt template", () =>
                _settingsService.SaveSystemPromptTemplate(SystemPromptTemplate)));
            CheckSettingsResult(RunSettingsStep("[SETTINGS]->[SYSTEM_PROMPT]->[LOADING]", "Reload system prompt template", () =>
                _appSettings.SystemPromptTemplate = _settingsService.LoadSystemPromptTemplate()));
            CheckSettingsResult(RunSettingsStep("[SETTINGS]->[DREAM_PROMPT]->[SAVING]", "Save dream prompt template", () =>
                _settingsService.SaveDreamPromptTemplate(DreamPromptTemplate)));
            CheckSettingsResult(RunSettingsStep("[SETTINGS]->[DREAM_PROMPT]->[LOADING]", "Reload dream prompt template", () =>
                _appSettings.DreamPromptTemplate = _settingsService.LoadDreamPromptTemplate()));

            _config.Theme = SelectedTheme;
            _config.PermissionOverride = PermissionOverride.Normalize(SelectedPermissionOverride);
            AutomatonDebug.Log($"[SETTINGS]->[PERMISSIONS]->[SAVING] global permission override = {_config.PermissionOverride}");
            _config.Director.SystemPrompt = string.Equals(
                DirectorSystemPrompt?.Trim(),
                Automaton.AI.Director.DirectorConversationService.SystemPrompt,
                StringComparison.Ordinal)
                ? string.Empty
                : DirectorSystemPrompt?.Trim() ?? string.Empty;
            ApplyDirectorModelSettings();
            ApplyVpsSettings();
            ApplyGroupChatSettings();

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

            // The editor shows only some of a role's fields. Rebuilding each role from those alone
            // dropped the rest - temperature, mode, permission - on every save, so they are
            // carried over from what was loaded (by the key it was loaded under, in case of a rename).
            var savedAgents = new Dictionary<string, AgentConfig>(_config.Agents, StringComparer.OrdinalIgnoreCase);
            _config.Agents.Clear();
            foreach (var item in Roles)
            {
                savedAgents.TryGetValue(item.LoadedKey ?? item.Key, out var saved);
                var ownProvider = item.HasOwnModel ? item.ProviderChoice.Trim() : null;
                _config.Agents[item.Key] = new AgentConfig
                {
                    Name = string.IsNullOrWhiteSpace(item.Name) ? item.Key : item.Name.Trim(),
                    Description = string.IsNullOrWhiteSpace(item.Description) ? null : item.Description.Trim(),
                    SystemPrompt = string.IsNullOrWhiteSpace(item.SystemPrompt) ? null : item.SystemPrompt.Trim(),
                    InvokeWhen = item.InvocationOption?.Key ?? AgentInvocationMode.Manual,
                    Disable = !item.IsEnabled,
                    Provider = ownProvider,
                    Model = ownProvider == null || string.IsNullOrWhiteSpace(item.Model) ? null : item.Model.Trim(),
                    Mode = saved?.Mode,
                    Temperature = saved?.Temperature,
                    Permission = saved?.Permission
                };
                AutomatonDebug.Log($"[SETTINGS]->[ROLES]->[SAVING] role '{item.Key}' on {(ownProvider == null ? "the chat's model" : $"{ownProvider}:{item.Model?.Trim() ?? "(its default)"}")}");
            }
            _config.DefaultAgent = "build";

            // Update MCP servers from UI
            _config.McpServers = BuildMcpServerConfigs();

            CheckSettingsResult(RunSettingsStep("[SETTINGS]->[PROVIDERS]->[ROLES]->[SAVING]", "Save provider and role config", () =>
                _configService.SaveConfig(_config)));
            AfterGroupChatSettingsSaved();

            _deviceIdentity.DeviceName = string.IsNullOrWhiteSpace(DeviceName)
                ? _deviceIdentity.DeviceName
                : DeviceName.Trim();
            CheckSettingsResult(RunSettingsStep("[SETTINGS]->[DEVICE]->[SAVING]", "Save device identity", () =>
                _deviceIdentityService.Save(_deviceIdentity)));

            _connectionConfig.Mode = SelectedConnectionMode;
            _connectionConfig.Auth.SharedKey = string.IsNullOrWhiteSpace(SharedKey) ? null : SharedKey.Trim();
            _connectionConfig.Master.ListenPort = MasterPort;
            _connectionConfig.Master.CertificateThumbprint = string.IsNullOrWhiteSpace(MasterCertificateThumbprint)
                ? null
                : MasterCertificateThumbprint.Trim();
            _connectionConfig.Master.WebUiEnabled = MasterWebUiEnabled;
            _connectionConfig.Master.GuestLinkBase = string.IsNullOrWhiteSpace(MasterGuestLinkBase)
                ? null
                : MasterGuestLinkBase.Trim().TrimEnd('/');
            _connectionConfig.Slave.Server = string.IsNullOrWhiteSpace(SlaveServer) ? null : SlaveServer.Trim();
            _connectionConfig.Slave.Port = SlavePort;
            CheckSettingsResult(RunSettingsStep("[SETTINGS]->[CONNECTION]->[SAVING]", "Save connection settings", () =>
                _connectionConfigService.Save(_connectionConfig)));

            if (_connectionRuntimeCoordinator != null)
            {
                if (_connectionRuntimeCoordinator.HasConfigChanged())
                {
                    CheckSettingsResult(await RunSettingsStepAsync("[SETTINGS]->[CONNECTION]->[APPLYING]", "Apply connection runtime config", async () =>
                        await _connectionRuntimeCoordinator.ApplyCurrentConfigAsync()));
                    CheckSettingsResult(LoadConnectionRuntimeStatus());
                }
                else
                {
                    AutomatonDebug.Log("[SETTINGS]->[CONNECTION]->[SKIPPING] Connection config unchanged, skipping restart");
                    Console.WriteLine("[SettingsViewModel] Connection config unchanged, skipping restart");
                }
            }
            
            // Save app settings from a fresh copy so unrelated UI state written by
            // other windows/timers is not overwritten by an older Settings page load.
            var appSettingsToSave = _settingsService.LoadSettings();
            appSettingsToSave.MicrophoneDeviceId = SelectedMicrophoneDeviceId;
            appSettingsToSave.SpeechToTextProvider = SelectedSttProvider?.Provider;

            // Save Whisper tuning and push it to the factory, then rebuild the live
            // service through the arbiter. Pushing options at the factory alone only
            // affected services created afterwards - the one already capturing kept
            // the options it was constructed with until the app restarted.
            appSettingsToSave.WhisperServerUrl = string.IsNullOrWhiteSpace(WhisperServerUrl) ? null : WhisperServerUrl;
            appSettingsToSave.WhisperVadSensitivity = Math.Clamp(WhisperVadSensitivity, 0.0, 1.0);
            appSettingsToSave.WhisperSilenceTimeoutMs = Math.Clamp(WhisperSilenceTimeoutMs, 200, 5000);
            appSettingsToSave.WhisperMinSpeechMs = Math.Clamp(WhisperMinSpeechMs, 100, 3000);
            appSettingsToSave.WhisperPrompt = string.IsNullOrWhiteSpace(WhisperPrompt) ? null : WhisperPrompt;
            appSettingsToSave.WhisperAutoSubmitOnSilence = WhisperAutoSubmitOnSilence;
            appSettingsToSave.WhisperAutoSubmitSilenceMs = Math.Clamp(WhisperAutoSubmitSilenceMs, 500, 10000);

            VoiceRecognitionServiceFactory.SetWhisperOptions(new WhisperOptions
            {
                ServerUrl = appSettingsToSave.WhisperServerUrl ?? WhisperOptions.DefaultServerUrl,
                VadSensitivity = appSettingsToSave.WhisperVadSensitivity,
                SilenceTimeoutMs = appSettingsToSave.WhisperSilenceTimeoutMs,
                MinSpeechMs = appSettingsToSave.WhisperMinSpeechMs,
                Prompt = appSettingsToSave.WhisperPrompt,
                AutoSubmitOnSilence = appSettingsToSave.WhisperAutoSubmitOnSilence,
                AutoSubmitSilenceMs = appSettingsToSave.WhisperAutoSubmitSilenceMs
            });

            MicrophoneArbiter.Instance.ApplyFactorySettings();


            // Save TTS settings
            appSettingsToSave.TextToSpeechProvider = SelectedTtsProvider?.Provider;
            appSettingsToSave.KittenTtsVoice = KittenTtsVoices.Normalize(SelectedKittenTtsVoice);
            appSettingsToSave.TtsVolume = TtsVolume;
            appSettingsToSave.TtsRate = TtsRate;
            
            // Save syslog settings using the validated port from the UI.
            _ = TryGetSyslogServerPort(out var syslogPort);
            appSettingsToSave.SyslogEnabled = SyslogEnabled;
            appSettingsToSave.SyslogServerIp = string.IsNullOrWhiteSpace(SyslogServerIp) ? null : SyslogServerIp;
            appSettingsToSave.SyslogServerPort = syslogPort;
            appSettingsToSave.SyslogMinimumSeverity = SyslogMinimumSeverity;
            appSettingsToSave.SyslogAsyncLogging = SyslogAsyncLogging;
            appSettingsToSave.SyslogIncludeTimestamp = SyslogIncludeTimestamp;
            appSettingsToSave.SyslogIncludeSeverity = SyslogIncludeSeverity;
            appSettingsToSave.SyslogIncludeHostname = SyslogIncludeHostname;
            appSettingsToSave.SyslogIncludeThreadId = SyslogIncludeThreadId;
            appSettingsToSave.FullPermissionMode = FullPermissionMode;
            appSettingsToSave.SystemPromptTemplate = string.IsNullOrWhiteSpace(SystemPromptTemplate)
                || string.Equals(SystemPromptTemplate, Services.SystemPromptTemplate.Default, StringComparison.Ordinal)
                    ? null
                    : SystemPromptTemplate;
            appSettingsToSave.DreamPromptTemplate = string.IsNullOrWhiteSpace(DreamPromptTemplate)
                || string.Equals(DreamPromptTemplate, Services.DreamPromptTemplate.Default, StringComparison.Ordinal)
                    ? null
                    : DreamPromptTemplate;
            
            // Save font settings
            appSettingsToSave.FontFamily = SelectedFontFamily == "Default (Segoe UI)" ? null : SelectedFontFamily;
            appSettingsToSave.FontSize = FontSize > 0 ? FontSize : 0;
            
            CheckSettingsResult(RunSettingsStep("[SETTINGS]->[APP]->[SAVING]", "Save app settings", () =>
                _settingsService.SaveSettings(appSettingsToSave)));
            CheckSettingsResult(RunSettingsStep("[SETTINGS]->[SYSTEM_PROMPT]->[LOADING]", "Reload saved system prompt", () =>
                appSettingsToSave.SystemPromptTemplate = _settingsService.LoadSystemPromptTemplate()));
            _appSettings = appSettingsToSave;
            AutomatonDebug.Log($"[SETTINGS]->[APP]->[SAVING] Save wrote ui_settings with syslog ip={_appSettings.SyslogServerIp ?? "<null>"} port={_appSettings.SyslogServerPort}");
            Console.WriteLine($"[SettingsViewModel] Save wrote ui_settings with syslog ip={_appSettings.SyslogServerIp ?? "<null>"} port={_appSettings.SyslogServerPort}");
            
            // Apply syslog settings at runtime
            CheckSettingsResult(RunSettingsStep("[SETTINGS]->[SYSLOG]->[APPLYING]", "Apply syslog runtime settings", () =>
                AutomatonDebug.UpdateConfig(new SyslogConfig
            {
                SyslogEnabled = SyslogEnabled,
                SyslogServerIp = SyslogServerIp,
                SyslogServerPort = syslogPort,
                SyslogMinimumSeverity = SyslogMinimumSeverity,
                SyslogAsyncLogging = SyslogAsyncLogging,
                SyslogIncludeTimestamp = SyslogIncludeTimestamp,
                SyslogIncludeSeverity = SyslogIncludeSeverity,
                SyslogIncludeHostname = SyslogIncludeHostname,
                SyslogIncludeThreadId = SyslogIncludeThreadId
            })));
            AutomatonDebug.Log("[SETTINGS]->[SYSLOG]->[APPLYING] Save applied syslog runtime config");
            Console.WriteLine("[SettingsViewModel] Save applied syslog runtime config");
            
            HasUnsavedChanges = false;
            StatusMessage = "Settings saved successfully!";
            AutomatonDebug.Log("[SETTINGS]->[SAVING]->[OK] Save completed successfully");
            Console.WriteLine("[SettingsViewModel] Save completed successfully");
            OnProviderChanged();
            SystemPromptChanged?.Invoke(this, EventArgs.Empty);
            OnMicrophoneChanged();
            TextToSpeechChanged?.Invoke(this, EventArgs.Empty);
            McpServersChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            SaveProgressMessage = $"Save failed: {ex.Message}";
            AutomatonDebug.LogError($"[SETTINGS]->[SAVING]->[FAILED] Save failed: {ex.Message}");
            Console.WriteLine($"[SettingsViewModel] Save failed: {ex}");
            StatusMessage = $"Error saving settings: {ex.Message}";
            AppErrorReporter.Report("Failed to save settings", ex, StatusMessage);
        }
        finally
        {
            IsSaving = false;
            SaveProgressMessage = string.Empty;
        }
    }

    [RelayCommand]
    private void ResetChanges()
    {
        _suppressSettingsChangeTracking = true;
        try
        {
            CheckSettingsResult(LoadInitialSettingsState());
            CheckSettingsResult(LoadDeviceIdentity());
            CheckSettingsResult(LoadConnectionSettings());
            CheckSettingsResult(LoadProviders());
            CheckSettingsResult(LoadRoles());
            CheckSettingsResult(RunSettingsStep("[SETTINGS]->[DIRECTOR_MODEL]->[LOADING]", "Load the Director model", LoadDirectorModelSettings));
            CheckSettingsResult(LoadMcpServers());
            CheckSettingsResult(LoadMicrophoneDevices());
            CheckSettingsResult(LoadSttProviders());
            CheckSettingsResult(LoadTtsProviders());
            CheckSettingsResult(LoadSyslogSettings());
            CheckSettingsResult(LoadVpsSettings());
            CheckSettingsResult(LoadGroupChatSettings());
            CheckSettingsResult(LoadConnectionRuntimeStatus());
        }
        finally
        {
            CompleteSettingsLoad();
        }

        StatusMessage = "Changes reset";
    }


    private List<string> ValidateSettings()
    {
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(DeviceName))
        {
            errors.Add("Device name is required");
        }

        if (SelectedConnectionMode == ConnectionMode.Master && !CanEnableMasterMode)
        {
            errors.Add("Master mode is only available on desktop");
        }

        if (SelectedConnectionMode != ConnectionMode.None && string.IsNullOrWhiteSpace(SharedKey))
        {
            errors.Add("Shared key is required for master/slave mode");
        }

        if (SelectedConnectionMode == ConnectionMode.Master)
        {
            if (MasterPort <= 0)
            {
                errors.Add("Master port must be greater than 0");
            }
        }

        if (SelectedConnectionMode == ConnectionMode.Slave)
        {
            if (string.IsNullOrWhiteSpace(SlaveServer))
            {
                errors.Add("Slave server is required");
            }

            if (SlavePort <= 0)
            {
                errors.Add("Slave port must be greater than 0");
            }

            return errors;
        }

        foreach (var item in Providers)
        {
            if (!item.IsEnabled)
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(item.Name))
            {
                errors.Add($"Provider '{item.Key}': Name is required");
            }

            if (string.IsNullOrWhiteSpace(item.Type))
            {
                errors.Add($"Provider '{item.Key}': Type is required");
            }

            foreach (var parameter in item.RequestParameters)
            {
                if (string.IsNullOrWhiteSpace(parameter.Name))
                {
                    errors.Add($"Provider '{item.Name}': request parameter name is required");
                    continue;
                }

                try
                {
                    _ = parameter.ToJsonElement();
                }
                catch (JsonException ex)
                {
                    errors.Add($"Provider '{item.Name}': request parameter '{parameter.Name}' is invalid JSON ({ex.Message})");
                }
                catch (FormatException ex)
                {
                    errors.Add($"Provider '{item.Name}': request parameter '{parameter.Name}' has an invalid value ({ex.Message})");
                }
            }

            if (string.IsNullOrWhiteSpace(item.ApiKey))
            {
                errors.Add($"Provider '{item.Name}': API Key is required");
            }

            if (string.IsNullOrWhiteSpace(item.BaseUrl))
            {
                errors.Add($"Provider '{item.Name}': Base URL is required");
            }
        }

        if (Providers.Any() && Providers.All(provider => !provider.IsDefault))
        {
            errors.Add("Choose a default provider");
        }

        errors.AddRange(ValidateMcpServers());

        foreach (var item in Roles.Where(role => role.IsEnabled))
        {
            if (string.IsNullOrWhiteSpace(item.Name))
            {
                errors.Add("Enabled roles must have a name");
            }

            if (string.IsNullOrWhiteSpace(item.SystemPrompt))
            {
                errors.Add($"Role '{item.Name}': System prompt is required");
            }
        }

        // Validate syslog settings
        if (SyslogEnabled)
        {
            if (string.IsNullOrWhiteSpace(SyslogServerIp))
            {
                errors.Add("Syslog server IP is required when logging is enabled");
            }
            else if (!IsValidIpAddress(SyslogServerIp))
            {
                errors.Add("Syslog server IP must be a valid IP address");
            }

            if (!TryGetSyslogServerPort(out var syslogPort) || syslogPort <= 0 || syslogPort > 65535)
            {
                errors.Add("Syslog port must be between 1 and 65535");
            }

            if (string.IsNullOrWhiteSpace(SyslogMinimumSeverity))
            {
                errors.Add("Syslog minimum severity is required when logging is enabled");
            }
        }

        return errors;
    }
}

