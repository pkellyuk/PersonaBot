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
    private SettingsOperationResult LoadTtsProviders()
    {
        return RunSettingsStep("[SETTINGS]->[TTS]->[LOADING]", "Load text-to-speech providers", () =>
        {
            AvailableTtsProviders.Clear();
            foreach (var provider in TextToSpeechProviderInfo.GetAllProviders())
            {
                AvailableTtsProviders.Add(provider);
            }

            var savedProvider = _appSettings.TextToSpeechProvider;
            var providerToSelect = AvailableTtsProviders.FirstOrDefault(p =>
                p.Provider == (savedProvider ?? TextToSpeechProvider.WindowsSpeech))
                ?? AvailableTtsProviders.First();

            SelectedTtsProvider = providerToSelect;
            TtsApiKey = _appSettings.TextToSpeechApiKey ?? string.Empty;
            TtsVolume = _appSettings.TtsVolume;
            TtsRate = _appSettings.TtsRate;
        });
    }
    
    partial void OnSelectedTtsProviderChanged(TextToSpeechProviderInfo? value)
    {
        if (value != null)
        {
            MarkSettingsChanged();
            
            // Notify UI about visibility changes
            OnPropertyChanged(nameof(SelectedTtsProviderRequiresApiKey));
            
            // Create the appropriate TTS service
            TextToSpeechServiceFactory.SetProvider(value.Provider);
            TextToSpeechChanged?.Invoke(this, EventArgs.Empty);
            AutomatonDebug.Log($"[SettingsViewModel] TTS provider changed to: {value.Name}");
        }
    }
    
    partial void OnTtsApiKeyChanged(string value)
    {
        MarkSettingsChanged();
    }
    
    partial void OnTtsVolumeChanged(float value)
    {
        MarkSettingsChanged();
    }
    
    partial void OnTtsRateChanged(float value)
    {
        MarkSettingsChanged();
    }

    private SettingsOperationResult LoadSttProviders()
    {
        return RunSettingsStep("[SETTINGS]->[STT]->[LOADING]", "Load speech-to-text providers", () =>
        {
            AvailableSttProviders.Clear();
            foreach (var provider in SpeechToTextProviderInfo.GetAllProviders())
            {
                AvailableSttProviders.Add(provider);
            }

            var savedProvider = _appSettings.SpeechToTextProvider;
            var providerToSelect = AvailableSttProviders.FirstOrDefault(p =>
                p.Provider == (savedProvider ?? SpeechToTextProvider.Whisper))
                ?? AvailableSttProviders.First();

            SelectedSttProvider = providerToSelect;
            SttApiKey = _appSettings.SpeechToTextApiKey ?? string.Empty;

            WhisperServerUrl = string.IsNullOrWhiteSpace(_appSettings.WhisperServerUrl)
                ? WhisperOptions.DefaultServerUrl
                : _appSettings.WhisperServerUrl;
            WhisperVadSensitivity = _appSettings.WhisperVadSensitivity;
            WhisperSilenceTimeoutMs = _appSettings.WhisperSilenceTimeoutMs;
            WhisperMinSpeechMs = _appSettings.WhisperMinSpeechMs;
            WhisperPrompt = _appSettings.WhisperPrompt ?? string.Empty;
            WhisperAutoSubmitOnSilence = _appSettings.WhisperAutoSubmitOnSilence;
            WhisperAutoSubmitSilenceMs = _appSettings.WhisperAutoSubmitSilenceMs;
        });
    }

    partial void OnWhisperAutoSubmitOnSilenceChanged(bool value)
    {
        MarkSettingsChanged();
    }

    partial void OnWhisperAutoSubmitSilenceMsChanged(int value)
    {
        MarkSettingsChanged();
    }

    partial void OnWhisperServerUrlChanged(string value)
    {
        MarkSettingsChanged();
    }

    partial void OnWhisperVadSensitivityChanged(double value)
    {
        MarkSettingsChanged();
    }

    partial void OnWhisperSilenceTimeoutMsChanged(int value)
    {
        MarkSettingsChanged();
    }

    partial void OnWhisperMinSpeechMsChanged(int value)
    {
        MarkSettingsChanged();
    }

    partial void OnWhisperPromptChanged(string value)
    {
        MarkSettingsChanged();
    }

    partial void OnSelectedSttProviderChanged(SpeechToTextProviderInfo? value)
    {
        if (value != null)
        {
            MarkSettingsChanged();
            
            // Notify UI about visibility changes
            OnPropertyChanged(nameof(SelectedSttProviderRequiresApiKey));
            OnPropertyChanged(nameof(SelectedSttProviderRequiresDownload));
            OnPropertyChanged(nameof(ShowWhisperSettings));
            OnPropertyChanged(nameof(SelectedSttModelDownloaded));
            OnPropertyChanged(nameof(ShowDownloadButton));
            OnPropertyChanged(nameof(ShowModelDownloaded));
            
            // Create the appropriate voice service
            VoiceRecognitionServiceFactory.SetProvider(value.Provider);
            AutomatonDebug.Log($"[SettingsViewModel] STT provider changed to: {value.Name}");
        }
    }

    partial void OnSttApiKeyChanged(string value)
    {
        MarkSettingsChanged();
    }


    [RelayCommand]
    private async Task DownloadSttModelAsync()
    {
        if (SelectedSttProvider == null || !SelectedSttProvider.RequiresDownload) return;
        
        // Create and show the download dialog
        var dialogVm = new DownloadDialogViewModel(_modelDownloadService);
        dialogVm.Initialize(SelectedSttProvider);
        dialogVm.CloseRequested += OnDownloadDialogCloseRequested;
        dialogVm.DownloadCompleted += OnDownloadDialogCompleted;
        
        DownloadDialogViewModel = dialogVm;
        ShowDownloadDialog = true;
        
        // Start the download
        await _modelDownloadService.DownloadModelAsync(SelectedSttProvider);
    }
    
    private void OnDownloadDialogCloseRequested(object? sender, EventArgs e)
    {
        ShowDownloadDialog = false;
        if (DownloadDialogViewModel != null)
        {
            DownloadDialogViewModel.CloseRequested -= OnDownloadDialogCloseRequested;
            DownloadDialogViewModel.DownloadCompleted -= OnDownloadDialogCompleted;
            DownloadDialogViewModel = null;
        }
        RefreshDownloadState();
    }
    
    private void OnDownloadDialogCompleted(object? sender, EventArgs e)
    {
        // Keep dialog open to show completion status
        RefreshDownloadState();
    }
    
    private void RefreshDownloadState()
    {
        OnPropertyChanged(nameof(SelectedSttModelDownloaded));
        OnPropertyChanged(nameof(ShowDownloadButton));
        OnPropertyChanged(nameof(ShowModelDownloaded));
        OnPropertyChanged(nameof(IsModelDownloading));
    }

    partial void OnSelectedMicrophoneDeviceChanged(MicrophoneDevice? value)
    {
        if (value != null && SelectedMicrophoneDeviceId != value.Id)
        {
            SelectedMicrophoneDeviceId = value.Id;
            MarkSettingsChanged();
            OnMicrophoneChanged();
        }
    }

    private SettingsOperationResult LoadMicrophoneDevices()
    {
        return RunSettingsStep("[SETTINGS]->[AUDIO]->[MICROPHONE]->[LOADING]", "Load microphone devices", () =>
        {
            MicrophoneDevices.Clear();
            var voiceService = VoiceRecognitionServiceFactory.Create();

            MicrophoneDevices.Add(new MicrophoneDevice
            {
                Id = "default",
                Name = "Default Microphone"
            });

            foreach (var device in voiceService.AvailableDevices)
            {
                if (device.Id != "default" && !MicrophoneDevices.Any(d => d.Id == device.Id))
                {
                    MicrophoneDevices.Add(device);
                }
            }

            var savedDeviceId = _appSettings.MicrophoneDeviceId ?? "default";
            var deviceToSelect = MicrophoneDevices.FirstOrDefault(d => d.Id == savedDeviceId)
                               ?? MicrophoneDevices.FirstOrDefault(d => d.Id == "default");
            if (deviceToSelect != null)
            {
                SelectedMicrophoneDevice = deviceToSelect;
                SelectedMicrophoneDeviceId = deviceToSelect.Id;
            }
        });
    }
}

