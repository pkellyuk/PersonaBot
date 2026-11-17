using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace PersonaBot;

/// <summary>
/// The app's sound: one mute and one volume for everything PersonaBot plays, the bots' voices (the voice helper) and
/// the Linux computers' own sound (set inside each machine with pactl, as its sound comes through QEMU). A small
/// "Sound" pill right of the microphone picker holds both. Muted, the bots don't speak at all (their words still
/// show) and the machines are silent. Kept in the settings, and the same in every machine tab.
/// </summary>
public sealed partial class PersonaBotView
{
    /// <summary>The sound changed in one tab: every tab applies it (its voice is shared; its machine is its own).</summary>
    private static event Action<bool, double>? SoundChanged;

    /// <summary>The guests' shared PulseAudio socket (PersonaBot.Desktop's CloudSound.SharedSocket).</summary>
    private const string GuestSoundSocket = "/run/personabot-sound/native";

    private Button? _muteButton;
    private Slider? _volumeSlider;
    private bool _showingSound;
    private DispatcherTimer? _guestSoundDelay;

    /// <summary>Whether everything PersonaBot plays is muted.</summary>
    public bool SoundMuted => _settings.SoundMuted;

    /// <summary>The volume, 0–1, while not muted.</summary>
    private double SoundVolume => Math.Clamp(_settings.SoundVolume, 0, 1);

    /// <summary>The "Sound" pill: a mute button and a volume slider.</summary>
    private Control BuildSoundPill()
    {
        Trace.WriteLine($"PersonaBotView.BuildSoundPill enter: muted={SoundMuted}, volume={SoundVolume:P0}");
        _muteButton = new Button
        {
            Padding = new Thickness(8, 3), CornerRadius = new CornerRadius(20), MinHeight = 24, Background = Brushes.Transparent,
            BorderThickness = new Thickness(0), Cursor = new Cursor(StandardCursorType.Hand), VerticalAlignment = VerticalAlignment.Center
        };
        _muteButton.Resources["ButtonBackgroundPointerOver"] = Brush(SwitchHover);
        _muteButton.Resources["ButtonBackgroundPressed"] = Brush(SwitchHover);
        _muteButton.Click += (_, _) => SetSound(!SoundMuted, SoundVolume, "the mute button");
        _volumeSlider = new Slider
        {
            Minimum = 0, Maximum = 100, Value = SoundVolume * 100, Width = 96, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(2, -8, 10, -8), SmallChange = 5, LargeChange = 10
        };
        _volumeSlider.Resources["SliderThumbBackground"] = Brush(SwitchAccent);
        _volumeSlider.Resources["SliderThumbBackgroundPointerOver"] = Brush("#9BE7D6");
        _volumeSlider.Resources["SliderTrackValueFill"] = Brush(SwitchAccent);
        _volumeSlider.Resources["SliderTrackValueFillPointerOver"] = Brush(SwitchAccent);
        _volumeSlider.Resources["SliderTrackFill"] = Brush("#22324C");
        _volumeSlider.Resources["SliderTrackFillPointerOver"] = Brush("#2A3B57");
        _volumeSlider.PropertyChanged += (_, e) =>
        {
            if (e.Property != RangeBase.ValueProperty || _showingSound) return;
            // Moving the slider turns the sound back on.
            SetSound(muted: false, _volumeSlider.Value / 100, "the volume slider");
        };
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        row.Children.Add(_muteButton);
        row.Children.Add(_volumeSlider);
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Text = Loc.Text("Sound"), FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 1), Foreground = Brush("#C9D5E8") });
        stack.Children.Add(row);
        void Follow(bool muted, double volume) => Dispatcher.UIThread.Post(() => ApplySound(muted, volume, fromOtherTab: true));
        var pill = new Border
        {
            Child = stack, Background = Brush(SwitchBar), BorderBrush = Brush(SwitchEdge), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(18), Padding = new Thickness(3), VerticalAlignment = VerticalAlignment.Center
        };
        pill.AttachedToVisualTree += (_, _) => SoundChanged += Follow;
        pill.DetachedFromVisualTree += (_, _) => SoundChanged -= Follow;
        ShowSound();
        Voice?.SetVolume(SoundMuted ? 0 : (float)SoundVolume);
        Trace.WriteLine("PersonaBotView.BuildSoundPill exit");
        return pill;
    }

    /// <summary>The person changed the sound here: saved, applied, and passed to the other tabs.</summary>
    private void SetSound(bool muted, double volume, string how)
    {
        volume = Math.Clamp(volume, 0, 1);
        if (muted == SoundMuted && Math.Abs(volume - SoundVolume) < 0.005) return;
        Trace.WriteLine($"PersonaBotView.SetSound: {(muted ? "muted" : $"{volume:P0}")} by {how}");
        ApplySound(muted, volume, fromOtherTab: false);
        if (!_preview)
        {
            try { _settings.Save(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Trace.TraceWarning($"PersonaBotView.SetSound: couldn't save: {ex.Message}"); }
        }
        SoundChanged?.Invoke(muted, volume);
        SetStatus(muted ? "Sound muted: the bots won't speak, and the computers are silent." : $"Sound at {volume:P0}.");
    }

    /// <summary>Takes a sound setting: the pill, the bots' voices (at once), and this tab's machine (shortly, once the slider settles).</summary>
    private void ApplySound(bool muted, double volume, bool fromOtherTab)
    {
        _settings.SoundMuted = muted;
        _settings.SoundVolume = volume;
        ShowSound();
        Voice?.SetVolume(muted ? 0 : (float)volume);
        if (muted) StopSaying();
        _guestSoundDelay?.Stop();
        _guestSoundDelay = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(fromOtherTab ? 50 : 400) };
        _guestSoundDelay.Tick += (_, _) =>
        {
            _guestSoundDelay?.Stop();
            _ = ApplyGuestSoundAsync("the sound changed");
        };
        _guestSoundDelay.Start();
    }

    /// <summary>The pill as the setting is: the speaker struck through when muted, the slider at the volume.</summary>
    private void ShowSound()
    {
        if (_muteButton == null || _volumeSlider == null) return;
        _showingSound = true;
        try
        {
            UiKit.SetIcon(_muteButton, SoundMuted ? UiIcons.SpeakerOff : UiIcons.Speaker, small: true, colour: SoundMuted ? "#F87171" : SwitchAccent);
            ToolTip.SetTip(_muteButton, SoundMuted ? "Sound is muted. Click to turn it back on" : "Mute everything: the bots' voices and the computers' sound");
            _volumeSlider.Value = SoundVolume * 100;
            _volumeSlider.Opacity = SoundMuted ? 0.45 : 1;
            ToolTip.SetTip(_volumeSlider, Loc.Format("Volume {0}: the bots' voices and the computers' sound", SoundVolume.ToString("P0", CultureInfo.CurrentCulture)));
        }
        finally
        {
            _showingSound = false;
        }
    }

    /// <summary>
    /// Sets this tab's Linux computer's sound to the app's (its PipeWire, through pactl as the desktop user), on
    /// Debian and Ubuntu machines, which play their sound on this PC. Never cancelled (the guest's shell is shared);
    /// a machine without sound just says so in the trace.
    /// </summary>
    private async Task ApplyGuestSoundAsync(string why)
    {
        if (_vm == null || _closing || _booting || CurrentProfile.AccountStyle != GuestAccountStyle.Debian || !_settings.PlaySound)
        {
            Trace.WriteLine($"PersonaBotView.ApplyGuestSoundAsync: not applied ({why}; machine={_vm != null}, style={CurrentProfile.AccountStyle}, sound={_settings.PlaySound})");
            return;
        }
        var muted = SoundMuted;
        var percent = (int)Math.Round(SoundVolume * 100);
        var user = CurrentProfile.DesktopUser;
        var pactl = $"runuser -u {GuestShellText.Quote(user)} -- env PULSE_SERVER=unix:{GuestSoundSocket} pactl";
        var script = $"{pactl} set-sink-volume @DEFAULT_SINK@ {percent}% 2>&1; {pactl} set-sink-mute @DEFAULT_SINK@ {(muted ? 1 : 0)} 2>&1; echo PERSONABOT_SOUND_SET";
        try
        {
            var output = await _vm.Shell.ExecuteAsync(script, CancellationToken.None);
            Trace.WriteLine($"PersonaBotView.ApplyGuestSoundAsync: {(muted ? "muted" : percent + "%")} ({why}): {output.Replace('\n', ' ').Trim()}");
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException)
        {
            Trace.TraceWarning($"PersonaBotView.ApplyGuestSoundAsync: {ex.Message}");
        }
    }
}
