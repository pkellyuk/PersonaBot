using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows.Input;
using Automaton.Core.Services;
using Automaton.Core.Voice;
using Automaton.UI.Services.LiveVoice;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Automaton.UI.ViewModels;

/// <summary>
/// The Director page's microphone and speakers pickers. The choice is saved at once into the live
/// voice settings (<see cref="LiveVoiceConfig.MicrophoneId"/>, <see cref="LiveVoiceConfig.SpeakersId"/>),
/// so it also applies to a chat's Live button, and takes effect the next time voice starts. Each
/// list has its own refresh, for a device plugged in while the page is open.
/// </summary>
public partial class DirectorViewModel
{
    private IConfigService? _configService;
    private bool _loadingAudioDevices;
    private bool _savingAudioDevice;

    public ObservableCollection<AudioDeviceChoice> MicrophoneChoices { get; } = new();

    public ObservableCollection<AudioDeviceChoice> SpeakerChoices { get; } = new();

    [ObservableProperty]
    private AudioDeviceChoice? _selectedMicrophone;

    [ObservableProperty]
    private AudioDeviceChoice? _selectedSpeakers;

    [ObservableProperty]
    private string _audioDevicesStatus = "Used by the Director's voice and the chat Live button. A change applies the next time voice starts.";

    public bool CanChooseAudioDevices => _configService != null;

    public ICommand RefreshMicrophonesCommand => _refreshMicrophonesCommand ??= new RelayCommand(() => RefreshAudioDevices(capture: true));

    public ICommand RefreshSpeakersCommand => _refreshSpeakersCommand ??= new RelayCommand(() => RefreshAudioDevices(capture: false));

    private ICommand? _refreshMicrophonesCommand;
    private ICommand? _refreshSpeakersCommand;

    /// <summary>Called once after construction with the app's config; fills both lists from the saved choice.</summary>
    public void InitialiseAudioDevices(IConfigService? configService)
    {
        AutomatonDebug.Log($"DirectorViewModel.InitialiseAudioDevices: Entry - config {(configService == null ? "missing" : "supplied")}");
        _configService = configService;
        OnPropertyChanged(nameof(CanChooseAudioDevices));
        if (configService == null)
        {
            AudioDevicesStatus = "Device choice is unavailable: no settings service.";
            return;
        }

        RefreshAudioDevices(capture: true);
        RefreshAudioDevices(capture: false);

        // The chat's status bar has pickers over the same two settings; follow a change made there.
        AudioDevicePickers.Saved += capture =>
        {
            if (!_savingAudioDevice)
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(() => RefreshAudioDevices(capture));
            }
        };
        AutomatonDebug.Log("DirectorViewModel.InitialiseAudioDevices: Exit");
    }

    /// <summary>Lists the devices again, keeping the saved choice selected (or showing it as missing).</summary>
    private void RefreshAudioDevices(bool capture)
    {
        var kind = capture ? "microphone" : "output";
        AutomatonDebug.Log($"DirectorViewModel.RefreshAudioDevices: Entry - {kind}");
        var saved = ReadSavedDeviceId(capture);
        var choices = AudioDevices.List(capture);
        var target = capture ? MicrophoneChoices : SpeakerChoices;

        AudioDeviceChoice? selected;
        _loadingAudioDevices = true;
        try
        {
            target.Clear();
            foreach (var choice in choices)
            {
                target.Add(choice);
            }

            selected = target.FirstOrDefault(choice => string.Equals(choice.Id, saved ?? string.Empty, StringComparison.OrdinalIgnoreCase));
            if (selected == null)
            {
                // The saved device is unplugged: keep showing it, so the choice is not lost by looking.
                selected = new AudioDeviceChoice(saved!, "Chosen device (not connected - the Windows default is used)");
                target.Add(selected);
                AutomatonDebug.LogWarning($"DirectorViewModel.RefreshAudioDevices: the saved {kind} {saved} is not connected");
            }

            if (capture)
            {
                SelectedMicrophone = selected;
            }
            else
            {
                SelectedSpeakers = selected;
            }
        }
        finally
        {
            _loadingAudioDevices = false;
        }

        AudioDevicesStatus = $"Found {choices.Count - 1} {kind}{(choices.Count - 1 == 1 ? string.Empty : "s")}. A change applies the next time voice starts.";
        AutomatonDebug.Log($"DirectorViewModel.RefreshAudioDevices: Exit - {choices.Count - 1} {kind}(s), selected '{selected?.Name}'");
    }

    private string? ReadSavedDeviceId(bool capture)
    {
        try
        {
            var live = _configService?.LoadOrCreateConfig().LiveVoice;
            return capture ? live?.MicrophoneId : live?.SpeakersId;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"DirectorViewModel.ReadSavedDeviceId: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    partial void OnSelectedMicrophoneChanged(AudioDeviceChoice? value) => SaveDeviceChoice(capture: true, value);

    partial void OnSelectedSpeakersChanged(AudioDeviceChoice? value) => SaveDeviceChoice(capture: false, value);

    /// <summary>Saves into a freshly loaded config with only the one field touched, as the other live voice settings are.</summary>
    private void SaveDeviceChoice(bool capture, AudioDeviceChoice? value)
    {
        if (_loadingAudioDevices || value == null || _configService == null)
        {
            return;
        }

        var kind = capture ? "microphone" : "output";
        try
        {
            var config = _configService.LoadOrCreateConfig();
            config.LiveVoice ??= new LiveVoiceConfig();
            if (capture)
            {
                config.LiveVoice.MicrophoneId = value.Id;
            }
            else
            {
                config.LiveVoice.SpeakersId = value.Id;
            }

            _configService.SaveConfig(config);
            _savingAudioDevice = true;
            try
            {
                AudioDevicePickers.RaiseSaved(capture);
            }
            finally
            {
                _savingAudioDevice = false;
            }

            AudioDevicesStatus = $"{(capture ? "Microphone" : "Output")}: {value.Name}. Applies the next time voice starts.";
            AutomatonDebug.Log($"DirectorViewModel.SaveDeviceChoice: {kind} -> '{value.Name}' ({(string.IsNullOrEmpty(value.Id) ? "default" : value.Id)})");
        }
        catch (Exception ex)
        {
            AudioDevicesStatus = $"Could not save the {kind}: {ex.Message}";
            AutomatonDebug.LogError($"DirectorViewModel.SaveDeviceChoice: {kind} failed - {ex.GetType().Name}: {ex.Message}");
        }
    }
}
