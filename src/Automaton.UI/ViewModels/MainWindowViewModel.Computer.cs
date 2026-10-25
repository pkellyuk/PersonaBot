using System;
using System.IO;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using Automaton.Core.Services;
using Automaton.Core.Services.ComputerUse;
using Automaton.Core.Services.ComputerUse.VirtualBox;
using Automaton.UI.Services;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;

namespace Automaton.UI.ViewModels;

public partial class MainWindowViewModel
{
    // ============================================================================
    // COMPUTER PANE (XVPS.md §4.5)
    //
    // The model's own computer - the VirtualBox VPS - shown above the message box: its screen
    // live, where the model last aimed, and Start / Stop / Reset. Opened from the VPS button in
    // the status bar, and by itself when the model takes the VPS's screen. One machine, so one
    // pane state for every chat. Windows only; elsewhere the button never shows.
    // ============================================================================

    /// <summary>Four pictures a second to watch: each costs about 10 ms now it is raw pixels.</summary>
    private static readonly TimeSpan VpsFrameInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>While Operator drives the VPS from the pane: ten a second, so his own clicks and typing show at once.</summary>
    private static readonly TimeSpan VpsOperatorFrameInterval = TimeSpan.FromMilliseconds(100);

    // The screen last shown; a picture of the same screen is not redrawn.
    private string? _vpsShownHash;
    private static readonly TimeSpan ResetConfirmWindow = TimeSpan.FromSeconds(5);

    private object? _vpsWatcher;
    private object? _vps;
    private object? _vpsHandover;
    private int _vpsFrameInFlight;
    private DateTime _resetArmedUntilUtc = DateTime.MinValue;

    /// <summary>VirtualBox and the VPS machine exist on this computer.</summary>
    [ObservableProperty]
    private bool _isVpsAvailable;

    /// <summary>The pane is shown.</summary>
    [ObservableProperty]
    private bool _isComputerPaneOpen;

    /// <summary>The pane shows the screen, not just its header.</summary>
    [ObservableProperty]
    private bool _isComputerPaneExpanded = true;

    [ObservableProperty]
    private string _vpsStateText = "unknown";

    [ObservableProperty]
    private bool _isVpsRunning;

    /// <summary>A Start, Stop or Reset pressed here is still going.</summary>
    [ObservableProperty]
    private bool _isVpsBusy;

    [ObservableProperty]
    private string _vpsBusyText = string.Empty;

    /// <summary>A computer-use session is driving the VPS.</summary>
    [ObservableProperty]
    private bool _isModelOnVps;

    [ObservableProperty]
    private Bitmap? _vpsScreen;

    [ObservableProperty]
    private double _vpsScreenWidth = 1280;

    [ObservableProperty]
    private double _vpsScreenHeight = 800;

    [ObservableProperty]
    private bool _hasVpsPointer;

    /// <summary>Left and top of the pointer marker, in VPS screen pixels (the marker is 36 across).</summary>
    [ObservableProperty]
    private double _vpsPointerLeft;

    [ObservableProperty]
    private double _vpsPointerTop;

    [ObservableProperty]
    private string _vpsPointerLabel = string.Empty;

    [ObservableProperty]
    private string _resetVpsButtonText = "Reset to clean";

    public bool CanStartVps => IsVpsAvailable && !IsVpsBusy && !IsVpsRunning;

    public bool CanStopOrResetVps => IsVpsAvailable && !IsVpsBusy && IsVpsRunning;

    /// <summary>Operator has the VPS in a VirtualBox window; the model's input there is refused.</summary>
    [ObservableProperty]
    private bool _isOperatorOnVps;

    /// <summary>Operator has control at the desk itself (not from his phone).</summary>
    [ObservableProperty]
    private bool _isDeskInControl;

    /// <summary>The phone in control, by name; empty when it is the desk or nobody.</summary>
    [ObservableProperty]
    private string _vpsControllerName = string.Empty;

    public bool IsPhoneInControl => IsOperatorOnVps && !IsDeskInControl;

    /// <summary>Also offered while a phone has control: the desk just takes it.</summary>
    public bool CanTakeVpsControl => IsVpsAvailable && !IsVpsBusy && !IsDeskInControl;

    public bool CanGiveVpsBack => IsOperatorOnVps && !IsVpsBusy;

    partial void OnIsDeskInControlChanged(bool value)
    {
        OnPropertyChanged(nameof(CanTakeVpsControl));
        OnPropertyChanged(nameof(IsPhoneInControl));
    }

    partial void OnIsOperatorOnVpsChanged(bool value)
    {
        OnPropertyChanged(nameof(IsPhoneInControl));
        OnPropertyChanged(nameof(CanTakeVpsControl));
        OnPropertyChanged(nameof(CanGiveVpsBack));
    }

    /// <summary>The screen is in its own window (VpsScreenWindow) rather than the pane.</summary>
    [ObservableProperty]
    private bool _isVpsPoppedOut;

    /// <summary>
    /// The speaker button (XVPSAUDIO): the VPS's sound plays at the desk. Off until clicked, and
    /// off again when the pane closes.
    /// </summary>
    [ObservableProperty]
    private bool _isVpsSoundOn;

    private const string VpsSoundListener = "the Computer pane";
    private VpsSoundPlayer? _vpsSoundPlayer;
    private EventHandler<VpsAudioChunk>? _vpsSoundHandler;

    partial void OnIsVpsSoundOnChanged(bool value)
    {
        AutomatonDebug.Log($"[MainWindowViewModel] OnIsVpsSoundOnChanged: {value}");
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var audio = _serviceProvider?.GetService<VpsAudioStream>();
        if (audio == null)
        {
            AutomatonDebug.LogWarning("[MainWindowViewModel] OnIsVpsSoundOnChanged: no VPS sound on this computer");
            return;
        }

        if (!value)
        {
            StopVpsSound(audio);
            return;
        }

        if (_vpsSoundPlayer != null)
        {
            return;
        }

        try
        {
            var player = new VpsSoundPlayer(VpsAudioStream.SampleRate, VpsAudioStream.Channels);
            _vpsSoundPlayer = player;
            _vpsSoundHandler = (_, chunk) => player.Add(chunk.Pcm);
            audio.ChunkReady += _vpsSoundHandler;
            audio.SetListening(VpsSoundListener, true);
            AutomatonDebug.Log("[MainWindowViewModel] OnIsVpsSoundOnChanged: the VPS's sound plays here");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[MainWindowViewModel] OnIsVpsSoundOnChanged: could not play the VPS's sound: {ex.GetType().Name}: {ex.Message}");
            StopVpsSound(audio);
            Dispatcher.UIThread.Post(() => IsVpsSoundOn = false);
        }
    }

    private void StopVpsSound(VpsAudioStream audio)
    {
        audio.SetListening(VpsSoundListener, false);
        if (_vpsSoundHandler != null)
        {
            audio.ChunkReady -= _vpsSoundHandler;
            _vpsSoundHandler = null;
        }

        _vpsSoundPlayer?.Dispose();
        _vpsSoundPlayer = null;
        AutomatonDebug.Log("[MainWindowViewModel] StopVpsSound: the VPS's sound no longer plays here");
    }

    public bool ShowVpsScreen => IsComputerPaneExpanded && IsVpsRunning && VpsScreen != null && !IsVpsPoppedOut;

    public bool ShowVpsPlaceholder => IsComputerPaneExpanded && !ShowVpsScreen;

    public string VpsPlaceholderText => IsVpsPoppedOut && IsVpsRunning
        ? "The screen is in its own window. Pop back in to show it here."
        : IsVpsBusy
        ? VpsBusyText
        : IsVpsRunning ? "Waiting for the VPS's screen…" : $"The VPS is {VpsStateText}. Start it to see its screen.";

    public string VpsButtonTip => IsVpsAvailable
        ? $"The model's own computer (VPS) is {VpsStateText}. Click to {(IsComputerPaneOpen ? "hide" : "show")} it."
        : "No VPS on this computer";

    partial void OnIsVpsAvailableChanged(bool value) => RaiseComputerPaneDerived();

    partial void OnIsVpsBusyChanged(bool value) => RaiseComputerPaneDerived();

    partial void OnIsVpsRunningChanged(bool value) => RaiseComputerPaneDerived();

    partial void OnVpsStateTextChanged(string value) => RaiseComputerPaneDerived();

    partial void OnVpsBusyTextChanged(string value) => RaiseComputerPaneDerived();

    partial void OnVpsScreenChanged(Bitmap? value) => RaiseComputerPaneDerived();

    partial void OnIsComputerPaneOpenChanged(bool value)
    {
        UpdateVpsFramesWanted();
        RaiseComputerPaneDerived();
    }

    partial void OnIsVpsPoppedOutChanged(bool value)
    {
        UpdateVpsFramesWanted();
        RaiseComputerPaneDerived();
    }

    partial void OnIsComputerPaneExpandedChanged(bool value)
    {
        UpdateVpsFramesWanted();
        RaiseComputerPaneDerived();
    }

    private void RaiseComputerPaneDerived()
    {
        OnPropertyChanged(nameof(CanTakeVpsControl));
        OnPropertyChanged(nameof(CanGiveVpsBack));
        OnPropertyChanged(nameof(CanStartVps));
        OnPropertyChanged(nameof(CanStopOrResetVps));
        OnPropertyChanged(nameof(ShowVpsScreen));
        OnPropertyChanged(nameof(ShowVpsPlaceholder));
        OnPropertyChanged(nameof(VpsPlaceholderText));
        OnPropertyChanged(nameof(VpsButtonTip));
    }

    /// <summary>Starts watching the VPS, when this computer has one. Called once from the constructor.</summary>
    private void InitializeComputerPane()
    {
        AutomatonDebug.Log("[MainWindowViewModel] InitializeComputerPane: Entry");
        if (!OperatingSystem.IsWindows())
        {
            AutomatonDebug.Log("[MainWindowViewModel] InitializeComputerPane: Exit - not Windows, no VPS");
            return;
        }

        try
        {
            StartVpsWatcher();
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[MainWindowViewModel] InitializeComputerPane: could not start watching the VPS: {ex.Message}");
        }
    }

    [SupportedOSPlatform("windows")]
    private void StartVpsWatcher()
    {
        var vps = _serviceProvider?.GetService<VirtualBoxVps>();
        if (vps == null)
        {
            AutomatonDebug.Log("[MainWindowViewModel] StartVpsWatcher: Exit - computer use is not registered here, so no VPS");
            return;
        }

        _vps = vps;
        var handover = _serviceProvider?.GetService<VpsHandover>();
        _vpsHandover = handover;
        vps.OperatorControlChanged += (_, _) => Dispatcher.UIThread.Post(() => OnVpsControlChanged(vps, handover));
        if (handover != null)
        {
            // Control can also move between the desk and a phone without the VPS's own flag changing.
            handover.HolderChanged += (_, _) => Dispatcher.UIThread.Post(() => OnVpsControlChanged(vps, handover));
        }

        // The one watcher every viewer shares (XADVPS.md): the phones' viewer may have started it already.
        var watcher = _serviceProvider?.GetService<VpsScreenWatcher>() ?? new VpsScreenWatcher(vps, VpsFrameInterval);
        watcher.StateChanged += (_, state) => Dispatcher.UIThread.Post(() => OnVpsStateChanged(state));
        watcher.FrameCaptured += OnVpsFrameCaptured;
        _vpsWatcher = watcher;
        if (watcher.State != null)
        {
            OnVpsStateChanged(watcher.State);
        }

        ComputerUseViewFeed.SessionStarted += OnComputerUseSessionStartedForPane;
        ComputerUseViewFeed.SessionEnded += OnComputerUseSessionEndedForPane;
        ComputerUseViewFeed.VpsPointerAimed += OnVpsPointerAimed;

        watcher.Start();
        AutomatonDebug.Log($"[MainWindowViewModel] StartVpsWatcher: Exit - watching '{vps.Name}'");
    }

    /// <summary>Operator took or gave back control, or it moved between the desk and a phone.</summary>
    [SupportedOSPlatform("windows")]
    private void OnVpsControlChanged(VirtualBoxVps vps, VpsHandover? handover)
    {
        IsOperatorOnVps = vps.OperatorHasControl;
        var phone = IsOperatorOnVps ? handover?.HolderDeviceId : null;
        IsDeskInControl = IsOperatorOnVps && phone == null;
        VpsControllerName = phone == null ? string.Empty : handover?.HolderName ?? "a phone";
        UpdateVpsFramesWanted();

        AutomatonDebug.Log($"[MainWindowViewModel] OnVpsControlChanged: {(!IsOperatorOnVps ? "the model has the VPS again" : IsDeskInControl ? "Operator has the VPS at the desk" : $"'{VpsControllerName}' has the VPS")}");
        StatusText = !IsOperatorOnVps
            ? "The VPS is the model's again."
            : IsDeskInControl
                ? "You have the VPS: click and type on its picture in the Computer pane. The model can look but not touch until you press Give back."
                : $"{VpsControllerName} has the VPS. Take control to have it here, or Give back for the model.";
    }

    private void OnVpsStateChanged(string? state)
    {
        AutomatonDebug.Log($"[MainWindowViewModel] OnVpsStateChanged: '{state ?? "(no VPS)"}'");
        IsVpsAvailable = state != null;
        IsVpsRunning = string.Equals(state, "running", StringComparison.OrdinalIgnoreCase);
        VpsStateText = DescribeVpsState(state);
        if (!IsVpsRunning)
        {
            HasVpsPointer = false;
            var old = VpsScreen;
            VpsScreen = null;
            old?.Dispose();
        }
    }

    private static string DescribeVpsState(string? state) => (state ?? string.Empty).ToLowerInvariant() switch
    {
        "" => "not set up",
        "running" => "running",
        "poweroff" => "off",
        "aborted" => "off",
        "saved" => "off (state saved)",
        "paused" => "paused",
        "starting" => "starting",
        "stopping" => "shutting down",
        "restoring" => "being restored",
        "restoringsnapshot" => "being reset",
        "settingup" => "being set up",
        _ => state!
    };

    [SupportedOSPlatform("windows")]
    private void OnVpsFrameCaptured(object? sender, VpsScreenFrame frame)
    {
        // Drop a frame rather than queue them when the UI thread is behind.
        if (Interlocked.Exchange(ref _vpsFrameInFlight, 1) == 1)
        {
            return;
        }

        // The same screen as last time (and still showing): nothing to redraw.
        if (frame.Hash == _vpsShownHash && VpsScreen != null)
        {
            Interlocked.Exchange(ref _vpsFrameInFlight, 0);
            return;
        }

        Bitmap bitmap;
        try
        {
            var pinned = System.Runtime.InteropServices.GCHandle.Alloc(frame.Bgra, System.Runtime.InteropServices.GCHandleType.Pinned);
            try
            {
                // Opaque: the fourth byte is not alpha. The bitmap takes its own copy.
                bitmap = new Bitmap(
                    Avalonia.Platform.PixelFormat.Bgra8888,
                    Avalonia.Platform.AlphaFormat.Opaque,
                    pinned.AddrOfPinnedObject(),
                    new Avalonia.PixelSize(frame.Width, frame.Height),
                    new Avalonia.Vector(96, 96),
                    frame.Width * 4);
            }
            finally
            {
                pinned.Free();
            }

            _vpsShownHash = frame.Hash;
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref _vpsFrameInFlight, 0);
            AutomatonDebug.Log($"[MainWindowViewModel] OnVpsFrameCaptured: could not decode a frame: {ex.Message}");
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                if (!IsVpsRunning || !(IsComputerPaneOpen || IsVpsPoppedOut))
                {
                    bitmap.Dispose();
                    return;
                }

                var old = VpsScreen;
                VpsScreenWidth = frame.Width;
                VpsScreenHeight = frame.Height;
                VpsScreen = bitmap;
                old?.Dispose();
            }
            finally
            {
                Interlocked.Exchange(ref _vpsFrameInFlight, 0);
            }
        });
    }

    private void OnComputerUseSessionStartedForPane(object? sender, ComputerUseSessionEventArgs e)
    {
        if (!e.OnVps)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            AutomatonDebug.Log($"[MainWindowViewModel] OnComputerUseSessionStartedForPane: the model took the VPS's screen ('{e.Reason}'); opening the Computer pane");
            IsModelOnVps = true;
            IsComputerPaneOpen = true;
            IsComputerPaneExpanded = true;
            PokeVpsWatcher();
        });
    }

    private void OnComputerUseSessionEndedForPane(object? sender, ComputerUseSessionEventArgs e)
    {
        if (!e.OnVps)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            AutomatonDebug.Log($"[MainWindowViewModel] OnComputerUseSessionEndedForPane: the model let go of the VPS ('{e.Reason}')");
            IsModelOnVps = false;
            HasVpsPointer = false;
        });
    }

    private void OnVpsPointerAimed(object? sender, ComputerUsePointerEventArgs e)
    {
        // "Appear" places the desktop ghost where Operator's own pointer is; on the VPS that is only
        // the session's starting guess, so the marker waits for a real aim.
        if (e.Action == ComputerUsePointerAction.Appear)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            VpsPointerLeft = e.Target.X - 18;
            VpsPointerTop = e.Target.Y - 18;
            VpsPointerLabel = string.IsNullOrWhiteSpace(e.Label) ? e.Action.ToString().ToLowerInvariant() : $"{e.Action.ToString().ToLowerInvariant()} {e.Label}";
            HasVpsPointer = true;
        });
    }

    private void UpdateVpsFramesWanted()
    {
        if (!OperatingSystem.IsWindows() || _vpsWatcher is not VpsScreenWatcher watcher)
        {
            return;
        }

        var wanted = IsVpsPoppedOut || (IsComputerPaneOpen && IsComputerPaneExpanded);
        watcher.SetDemand("the Computer pane", wanted ? IsDeskInControl ? VpsOperatorFrameInterval : VpsFrameInterval : null);
        if (!wanted)
        {
            // Nobody is looking, so nobody is listening either.
            IsVpsSoundOn = false;
            var old = VpsScreen;
            VpsScreen = null;
            old?.Dispose();
        }
    }

    private void PokeVpsWatcher()
    {
        if (OperatingSystem.IsWindows() && _vpsWatcher is VpsScreenWatcher watcher)
        {
            watcher.Poke();
        }
    }

    [RelayCommand]
    private void ToggleComputerPane()
    {
        IsComputerPaneOpen = !IsComputerPaneOpen;
        AutomatonDebug.Log($"[MainWindowViewModel] ToggleComputerPane: open={IsComputerPaneOpen}");
        if (IsComputerPaneOpen)
        {
            IsComputerPaneExpanded = true;
            PokeVpsWatcher();
        }
    }

    /// <summary>Shows the VPS's screen in its own window; the pane keeps its header and buttons.</summary>
    [RelayCommand]
    private void PopOutVpsScreen()
    {
        AutomatonDebug.Log("[MainWindowViewModel] PopOutVpsScreen: Entry");
        IsVpsPoppedOut = true;
        IsComputerPaneOpen = true;
        Views.VpsScreenWindow.ShowFor(this);
        PokeVpsWatcher();
    }

    /// <summary>Closes the window; its Closed handler puts the screen back in the pane.</summary>
    [RelayCommand]
    private void PopVpsBackIn()
    {
        AutomatonDebug.Log("[MainWindowViewModel] PopVpsBackIn: Entry");
        Views.VpsScreenWindow.CloseIfOpen();
        IsVpsPoppedOut = false;
    }

    /// <summary>Called when the pop-out window closes, by Pop back in or its own close button.</summary>
    public void OnVpsScreenWindowClosed()
    {
        IsVpsPoppedOut = false;
        IsComputerPaneExpanded = true;
    }

    [RelayCommand]
    private void ToggleComputerPaneExpanded()
    {
        IsComputerPaneExpanded = !IsComputerPaneExpanded;
        AutomatonDebug.Log($"[MainWindowViewModel] ToggleComputerPaneExpanded: expanded={IsComputerPaneExpanded}");
    }

    [RelayCommand]
    private Task StartVpsAsync() => RunVpsActionAsync("Starting the VPS…", "start", ct =>
    {
        if (!OperatingSystem.IsWindows() || _vps is not VirtualBoxVps vps)
        {
            throw new PlatformNotSupportedException("There is no VPS on this computer.");
        }

        vps.EnsureRunning(ct);
        return "The VPS is running.";
    });

    [RelayCommand]
    private Task StopVpsAsync() => RunVpsActionAsync("Shutting the VPS down…", "stop", ct =>
    {
        if (!OperatingSystem.IsWindows() || _vps is not VirtualBoxVps vps)
        {
            throw new PlatformNotSupportedException("There is no VPS on this computer.");
        }

        ReleaseOperatorQuietly("Operator stopped the VPS");
        EndModelSessionOnVps("Operator stopped the VPS");
        vps.Stop(force: false, ct);
        return "The VPS is off.";
    });

    /// <summary>Two clicks: the first arms it for a few seconds, the second resets.</summary>
    [RelayCommand]
    private Task ResetVpsAsync()
    {
        if (DateTime.UtcNow > _resetArmedUntilUtc)
        {
            _resetArmedUntilUtc = DateTime.UtcNow + ResetConfirmWindow;
            ResetVpsButtonText = "Click again to reset";
            AutomatonDebug.Log("[MainWindowViewModel] ResetVpsAsync: armed; waiting for the second click");
            DispatcherTimer.RunOnce(() =>
            {
                if (DateTime.UtcNow >= _resetArmedUntilUtc)
                {
                    ResetVpsButtonText = "Reset to clean";
                }
            }, ResetConfirmWindow);
            return Task.CompletedTask;
        }

        _resetArmedUntilUtc = DateTime.MinValue;
        ResetVpsButtonText = "Reset to clean";
        return RunVpsActionAsync("Resetting the VPS to clean…", "reset", ct =>
        {
            if (!OperatingSystem.IsWindows() || _vps is not VirtualBoxVps vps)
            {
                throw new PlatformNotSupportedException("There is no VPS on this computer.");
            }

            ReleaseOperatorQuietly("Operator reset the VPS");
            EndModelSessionOnVps("Operator reset the VPS");
            vps.RestoreSnapshot(VirtualBoxVps.CleanSnapshotName, ct);
            return "The VPS is back to clean.";
        });
    }

    /// <summary>
    /// Take control: a VirtualBox window on the VPS for Operator, and the model's mouse and keyboard
    /// there refused until Give back (XVPS.md §4.4). Starts the VPS if it is off.
    /// </summary>
    [RelayCommand]
    private Task TakeVpsControlAsync() => RunVpsActionAsync("Opening the VPS for you…", "take control of", ct =>
    {
        if (!OperatingSystem.IsWindows() || _vpsHandover is not VpsHandover handover)
        {
            throw new PlatformNotSupportedException("There is no VPS on this computer.");
        }

        handover.TakeControl(ct);
        return "You have the VPS: click and type on its picture. Press Give back when you are done.";
    });

    /// <summary>Give back: closes the window and tells the chat working on the VPS that it can carry on.</summary>
    [RelayCommand]
    private Task GiveVpsBackAsync() => RunVpsActionAsync("Giving the VPS back…", "give back", ct =>
    {
        if (!OperatingSystem.IsWindows() || _vpsHandover is not VpsHandover handover)
        {
            throw new PlatformNotSupportedException("There is no VPS on this computer.");
        }

        handover.GiveBack();
        return "The VPS is the model's again.";
    });

    /// <summary>Ends Operator's control before Stop or Reset, without telling the chat it has the VPS back.</summary>
    private void ReleaseOperatorQuietly(string why)
    {
        if (OperatingSystem.IsWindows() && _vpsHandover is VpsHandover handover)
        {
            handover.ReleaseQuietly(why);
        }
    }

    /// <summary>
    /// Ends the model's computer-use session when it is on the VPS, before the machine goes away
    /// under it - as the vps tool does. Its next cu_* call then says control was released.
    /// </summary>
    private void EndModelSessionOnVps(string reason)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var session = _serviceProvider?.GetService<ComputerUseSession>();
        if (session == null || !session.IsOnVps)
        {
            return;
        }

        AutomatonDebug.Log($"[MainWindowViewModel] EndModelSessionOnVps: ending the model's VPS session - {reason}");
        session.End(reason);
    }

    private async Task RunVpsActionAsync(string busyText, string what, Func<CancellationToken, string> action)
    {
        AutomatonDebug.Log($"[MainWindowViewModel] RunVpsActionAsync: Entry - {what}");
        if (_vps == null)
        {
            AutomatonDebug.Log($"[MainWindowViewModel] RunVpsActionAsync: Exit - no VPS here, cannot {what}");
            return;
        }

        if (IsVpsBusy)
        {
            AutomatonDebug.Log($"[MainWindowViewModel] RunVpsActionAsync: Exit - already busy with '{VpsBusyText}', ignoring {what}");
            return;
        }

        IsVpsBusy = true;
        VpsBusyText = busyText;
        StatusText = busyText;
        try
        {
            var done = await Task.Run(() =>
            {
                PokeVpsWatcher();
                return action(CancellationToken.None);
            });
            StatusText = done;
            AutomatonDebug.Log($"[MainWindowViewModel] RunVpsActionAsync: Exit - {what} done");
        }
        catch (Exception ex)
        {
            StatusText = $"Could not {what} the VPS: {ex.Message}";
            AutomatonDebug.LogError($"[MainWindowViewModel] RunVpsActionAsync: {what} failed: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            IsVpsBusy = false;
            VpsBusyText = string.Empty;
            PokeVpsWatcher();
        }
    }

    // ---- Operator's own input on the pane's picture, while he has control (forwarded by ChatView) ----

    /// <summary>Pointer at a VPS pixel with these buttons held (1 left, 2 right, 4 middle).</summary>
    public void SendVpsOperatorPointer(double x, double y, int buttons)
    {
        if (!OperatingSystem.IsWindows() || !IsDeskInControl || _vps is not VirtualBoxVps vps)
        {
            return;
        }

        vps.OperatorConsole?.Pointer(ClampX(x), ClampY(y), buttons);
    }

    /// <summary>The wheel at a VPS pixel; positive notches scroll up.</summary>
    public void SendVpsOperatorWheel(double x, double y, int buttons, int notchesUp)
    {
        if (!OperatingSystem.IsWindows() || !IsDeskInControl || _vps is not VirtualBoxVps vps)
        {
            return;
        }

        vps.OperatorConsole?.Wheel(ClampX(x), ClampY(y), buttons, notchesUp);
    }

    /// <summary>Typed text: each character on the guest's UK layout. Characters it has no key for are skipped.</summary>
    public void SendVpsOperatorText(string text)
    {
        if (!OperatingSystem.IsWindows() || !IsDeskInControl || _vps is not VirtualBoxVps vps || string.IsNullOrEmpty(text))
        {
            return;
        }

        var console = vps.OperatorConsole;
        foreach (var character in text)
        {
            if (!char.IsControl(character))
            {
                console?.Type(character);
            }
        }
    }

    /// <summary>A key or combination such as "enter", "ctrl+c". True when it was sent, so the view marks the key handled.</summary>
    public bool SendVpsOperatorKeys(string combination)
    {
        if (!OperatingSystem.IsWindows() || !IsDeskInControl || _vps is not VirtualBoxVps vps || string.IsNullOrWhiteSpace(combination))
        {
            return false;
        }

        return vps.OperatorConsole?.Keys(combination) ?? false;
    }

    private int ClampX(double x) => (int)Math.Clamp(Math.Round(x), 0, Math.Max(0, VpsScreenWidth - 1));

    private int ClampY(double y) => (int)Math.Clamp(Math.Round(y), 0, Math.Max(0, VpsScreenHeight - 1));
}
