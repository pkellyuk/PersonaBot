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
/// A microphone and a speakers dropdown, saved straight into the live voice settings
/// (<see cref="LiveVoiceConfig.MicrophoneId"/>, <see cref="LiveVoiceConfig.SpeakersId"/>), which the
/// Director's voice and the chat Live button both read. A choice applies the next time voice starts.
///
/// The chat's status bar uses one of these; the Director page has its own pickers over the same two
/// settings. <see cref="Saved"/> tells every picker when either is changed, so they never disagree.
/// </summary>
public sealed partial class AudioDevicePickers : ObservableObject
{
    /// <summary>Raised after any picker saves a device, with whether it was the microphone.</summary>
    public static event Action<bool>? Saved;

    /// <summary>Tells every picker that <paramref name="capture"/>'s device was just saved.</summary>
    public static void RaiseSaved(bool capture)
    {
        Saved?.Invoke(capture);
    }

    private IConfigService? _configService;
    private bool _loading;
    private bool _saving;

    public ObservableCollection<AudioDeviceChoice> MicrophoneChoices { get; } = new();

    public ObservableCollection<AudioDeviceChoice> SpeakerChoices { get; } = new();

    [ObservableProperty]
    private AudioDeviceChoice? _selectedMicrophone;

    [ObservableProperty]
    private AudioDeviceChoice? _selectedSpeakers;

    /// <summary>Saying what the last change did, for the status line.</summary>
    public event Action<string>? StatusChanged;

    public bool IsAvailable => _configService != null;

    public ICommand RefreshCommand => _refreshCommand ??= new RelayCommand(Refresh);

    private ICommand? _refreshCommand;

    /// <summary>Called once with the app's config; fills both lists from the saved choice.</summary>
    public void Initialise(IConfigService? configService)
    {
        AutomatonDebug.Log($"AudioDevicePickers.Initialise: Entry - config {(configService == null ? "missing" : "supplied")}");
        if (configService == null)
        {
            AutomatonDebug.LogWarning("AudioDevicePickers.Initialise: Exit - no settings service, pickers stay empty");
            return;
        }

        // The device list is read from Windows' audio endpoints; elsewhere there is nothing to pick.
        if (!OperatingSystem.IsWindows())
        {
            AutomatonDebug.Log("AudioDevicePickers.Initialise: Exit - not Windows, pickers hidden");
            return;
        }

        if (_configService == null)
        {
            Saved += OnSavedElsewhere;
        }

        _configService = configService;
        OnPropertyChanged(nameof(IsAvailable));
        Refresh();
        AutomatonDebug.Log("AudioDevicePickers.Initialise: Exit");
    }

    /// <summary>Lists both kinds again - for a device plugged in since the last look.</summary>
    public void Refresh()
    {
        RefreshList(capture: true);
        RefreshList(capture: false);
    }

    private void OnSavedElsewhere(bool capture)
    {
        if (_saving)
        {
            return;
        }

        Avalonia.Threading.Dispatcher.UIThread.Post(() => RefreshList(capture));
    }

    /// <summary>Lists one kind again, keeping the saved choice selected (or showing it as missing).</summary>
    private void RefreshList(bool capture)
    {
        var kind = capture ? "microphone" : "output";
        if (_configService == null)
        {
            AutomatonDebug.Log($"AudioDevicePickers.RefreshList: {kind} skipped - not initialised");
            return;
        }

        var saved = ReadSavedDeviceId(capture);
        var choices = AudioDevices.List(capture);
        var target = capture ? MicrophoneChoices : SpeakerChoices;

        AudioDeviceChoice? selected;
        _loading = true;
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
                AutomatonDebug.LogWarning($"AudioDevicePickers.RefreshList: the saved {kind} {saved} is not connected");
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
            _loading = false;
        }

        AutomatonDebug.Log($"AudioDevicePickers.RefreshList: {choices.Count - 1} {kind}(s), selected '{selected?.Name}'");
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
            AutomatonDebug.LogError($"AudioDevicePickers.ReadSavedDeviceId: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    partial void OnSelectedMicrophoneChanged(AudioDeviceChoice? value) => Save(capture: true, value);

    partial void OnSelectedSpeakersChanged(AudioDeviceChoice? value) => Save(capture: false, value);

    /// <summary>Saves into a freshly loaded config with only the one field touched.</summary>
    private void Save(bool capture, AudioDeviceChoice? value)
    {
        if (_loading || value == null || _configService == null)
        {
            return;
        }

        var kind = capture ? "microphone" : "output";
        try
        {
            var config = _configService.LoadOrCreateConfig();
            config.LiveVoice ??= new LiveVoiceConfig();
            var current = capture ? config.LiveVoice.MicrophoneId : config.LiveVoice.SpeakersId;
            if (string.Equals(current ?? string.Empty, value.Id, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (capture)
            {
                config.LiveVoice.MicrophoneId = value.Id;
            }
            else
            {
                config.LiveVoice.SpeakersId = value.Id;
            }

            _configService.SaveConfig(config);
            AutomatonDebug.Log($"AudioDevicePickers.Save: {kind} -> '{value.Name}' ({(string.IsNullOrEmpty(value.Id) ? "default" : value.Id)})");
            StatusChanged?.Invoke($"{(capture ? "Microphone" : "Speakers")}: {value.Name}. Applies the next time voice starts.");

            _saving = true;
            try
            {
                RaiseSaved(capture);
            }
            finally
            {
                _saving = false;
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"AudioDevicePickers.Save: {kind} failed - {ex.GetType().Name}: {ex.Message}");
            StatusChanged?.Invoke($"Could not save the {kind}: {ex.Message}");
        }
    }
}
