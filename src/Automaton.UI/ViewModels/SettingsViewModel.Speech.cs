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
            SelectedKittenTtsVoice = KittenTtsVoices.Normalize(_appSettings.KittenTtsVoice);
            TtsVolume = _appSettings.TtsVolume;
            TtsRate = _appSettings.TtsRate;
        });
    }
    
    partial void OnSelectedTtsProviderChanged(TextToSpeechProviderInfo? value)
    {
        if (value != null)
        {
            MarkSettingsChanged();
            OnPropertyChanged(nameof(ShowKittenTtsSettings));

            // Create the appropriate TTS service
            TextToSpeechServiceFactory.SetProvider(value.Provider);
            TextToSpeechChanged?.Invoke(this, EventArgs.Empty);
            AutomatonDebug.Log($"[SettingsViewModel] TTS provider changed to: {value.Name}");
        }
    }

    partial void OnSelectedKittenTtsVoiceChanged(string value)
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

            OnPropertyChanged(nameof(ShowWhisperSettings));

            
            // Create the appropriate voice service
            VoiceRecognitionServiceFactory.SetProvider(value.Provider);
            AutomatonDebug.Log($"[SettingsViewModel] STT provider changed to: {value.Name}");
        }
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

            // Asks the shared device owner rather than constructing a throwaway
            // recognition service just to read the device list off it.
            var devices = MicrophoneArbiter.Instance.AvailableDevices;

            MicrophoneDevices.Add(new MicrophoneDevice
            {
                Id = "default",
                Name = "Default Microphone"
            });

            foreach (var device in devices)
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

