using Automaton.Core.Services;
using Automaton.Core.Voice;
using Automaton.UI.Services.LiveVoice;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Automaton.UI.ViewModels;

/// <summary>
/// Settings -> Live voice (LIVEVOICE.md §5): the audio setup, the echo mode, and the Echo check.
/// Each choice is saved the moment it changes, into a freshly loaded config with only
/// <c>liveVoice</c> touched, as the permission override is.
/// </summary>
public partial class SettingsViewModel
{
    [ObservableProperty]
    private string _liveVoiceAudioSetup = LiveVoiceConfig.Speakers;

    [ObservableProperty]
    private string _liveVoiceEchoCancellation = LiveVoiceConfig.Automatic;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunEchoCheckCommand))]
    private bool _isEchoCheckRunning;

    [ObservableProperty]
    private string _echoCheckReport = "Plays a short sentence through the speakers in each echo mode and measures how much of it the microphone hears. Takes about 30 seconds.";

    private bool _loadingLiveVoice;

    public IReadOnlyList<string> LiveVoiceAudioSetups => LiveVoiceConfig.AudioSetups;

    public IReadOnlyList<string> LiveVoiceEchoChoices => LiveVoiceConfig.EchoChoices;

    /// <summary>What "auto" and the setup currently resolve to, shown under the choices.</summary>
    public string LiveVoiceEchoInEffect
    {
        get
        {
            var config = new LiveVoiceConfig { AudioSetup = LiveVoiceAudioSetup, EchoCancellation = LiveVoiceEchoCancellation };
            return $"In effect: {EchoCheck.Describe(config.ResolveEchoCancellation())}";
        }
    }

    /// <summary>Called while the settings load, so the saved values show without being saved again.</summary>
    private void LoadLiveVoiceSettings()
    {
        var live = _config.LiveVoice ?? new LiveVoiceConfig();
        _loadingLiveVoice = true;
        try
        {
            LiveVoiceAudioSetup = LiveVoiceConfig.AudioSetups.Contains(live.AudioSetup) ? live.AudioSetup : LiveVoiceConfig.Speakers;
            LiveVoiceEchoCancellation = LiveVoiceConfig.EchoChoices.Contains(live.EchoCancellation) ? live.EchoCancellation : LiveVoiceConfig.Automatic;
        }
        finally
        {
            _loadingLiveVoice = false;
        }

        OnPropertyChanged(nameof(LiveVoiceEchoInEffect));
        AutomatonDebug.Log($"[SETTINGS]->[LIVEVOICE]->[LOADING] setup={LiveVoiceAudioSetup}, echo={LiveVoiceEchoCancellation}");
    }

    partial void OnLiveVoiceAudioSetupChanged(string value) => SaveLiveVoice(live => live.AudioSetup = value, $"audio setup {value}");

    partial void OnLiveVoiceEchoCancellationChanged(string value) => SaveLiveVoice(live => live.EchoCancellation = value, $"echo cancellation {value}");

    private void SaveLiveVoice(Action<LiveVoiceConfig> apply, string what)
    {
        OnPropertyChanged(nameof(LiveVoiceEchoInEffect));
        if (_loadingLiveVoice)
        {
            return;
        }

        var result = RunSettingsStep("[SETTINGS]->[LIVEVOICE]->[SAVING]", $"Save live voice {what}", () =>
        {
            var fresh = _configService.LoadOrCreateConfig();
            fresh.LiveVoice ??= new LiveVoiceConfig();
            apply(fresh.LiveVoice);
            _configService.SaveConfig(fresh);
            _config.LiveVoice ??= new LiveVoiceConfig();
            apply(_config.LiveVoice);
            AutomatonDebug.Log($"[SETTINGS]->[LIVEVOICE]->[SAVING] {what}");
        });
        CheckSettingsResult(result);
        StatusMessage = $"Live voice: {what}";
    }

    private bool CanRunEchoCheck() => !IsEchoCheckRunning;

    [RelayCommand(CanExecute = nameof(CanRunEchoCheck))]
    private async Task RunEchoCheck()
    {
        AutomatonDebug.Log("[SETTINGS]->[LIVEVOICE]->[ECHOCHECK] Entry");
        IsEchoCheckRunning = true;
        EchoCheckReport = "Starting…";
        try
        {
            var config = _config.LiveVoice ?? new LiveVoiceConfig();
            var results = await Task.Run(() => new EchoCheck().RunAsync(
                config,
                line => Dispatcher.UIThread.Post(() => EchoCheckReport = line),
                CancellationToken.None));

            var lines = results.Select(r => "• " + r.Describe()).ToList();
            var clean = results.Where(r => r.IsClean).Select(r => r.Mode).ToList();
            var recommended = clean.Contains(EchoCancellationMode.Windows) ? "windows"
                : clean.Contains(EchoCancellationMode.WebRtc) ? "webrtc"
                : clean.Contains(EchoCancellationMode.Off) ? "off"
                : null;
            lines.Add(recommended == null
                ? "No mode kept the echo out: try a headset, or turn the speakers down."
                : recommended == "off"
                    ? "Even without echo cancellation the mic barely hears the speakers (a headset?)."
                    : $"Recommended: {recommended} (\"auto\" picks {(LiveVoiceAudioSetup == LiveVoiceConfig.Headset ? "off for a headset" : "windows")}).");
            EchoCheckReport = string.Join(Environment.NewLine, lines);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[SETTINGS]->[LIVEVOICE]->[ECHOCHECK] failed {ex.GetType().Name}: {ex.Message}");
            EchoCheckReport = $"The echo check failed: {ex.Message}";
        }
        finally
        {
            IsEchoCheckRunning = false;
        }

        AutomatonDebug.Log("[SETTINGS]->[LIVEVOICE]->[ECHOCHECK] Exit");
    }
}
