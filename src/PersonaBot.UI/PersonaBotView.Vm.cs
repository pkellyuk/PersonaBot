using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace PersonaBot;

/// <summary>
/// Stop, Start and Restart for the Linux computer, in the desktop's header. Stopping saves the open chat
/// and shuts the guest down cleanly (as closing the app does) while PersonaBot stays open; Start boots it
/// again and reconnects the chats; Restart does both.
/// </summary>
public sealed partial class PersonaBotView
{
    private readonly Button _vmStart = VmButton(UiIcons.Play, Loc.Text("Start this computer"), filled: true);
    private readonly Button _vmStop = VmButton(UiIcons.Stop, Loc.Text("Shut this computer down (your chats are saved)"), filled: true);
    private readonly Button _vmRestart = VmButton(UiIcons.Restart, Loc.Text("Restart this computer"));
    private bool _vmChanging;

    /// <summary>One of the start, shut down and restart icons at the right of the desktop's header (disabled until the machine allows it).</summary>
    private static Button VmButton(string icon, string tip, bool filled = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(icon);
        ArgumentException.ThrowIfNullOrWhiteSpace(tip);
        var button = UiKit.IconButton(icon, tip, small: true, filled: filled);
        button.IsEnabled = false;
        return button;
    }

    /// <summary>The three buttons, for the right of the desktop's header.</summary>
    private Control BuildVmControls()
    {
        Trace.WriteLine($"PersonaBotView.BuildVmControls enter: preview={_preview}");
        _vmStart.Click += async (_, _) => await StartVmAsync();
        _vmStop.Click += (_, _) => ConfirmVmChange(restart: false);
        _vmRestart.Click += (_, _) => ConfirmVmChange(restart: true);
        // One group: "VM" then the three buttons, in a faint outline.
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(new TextBlock { Text = Loc.Text("VM"), FontSize = 11, FontWeight = FontWeight.Bold, Foreground = Brush("#A9B5CC"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 4, 0) });
        row.Children.Add(_vmStart); row.Children.Add(_vmStop); row.Children.Add(_vmRestart);
        UpdateVmButtons();
        Trace.WriteLine("PersonaBotView.BuildVmControls exit");
        return new Border
        {
            Child = row, Padding = new Thickness(6, 3), CornerRadius = new CornerRadius(8), Background = Brush("#0F172A"),
            BorderBrush = Brush("#2A3853"), BorderThickness = new Thickness(1), VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0), IsVisible = !_preview
        };
    }

    private void UpdateVmButtons()
    {
        var busy = _booting || _closing || _vmChanging;
        _refreshSafeMode?.Invoke();
        UpdateTagsButton();
        UpdateSplash();
        UpdateDesktopCursor();
        MachineStateChanged?.Invoke();
        var couldStart = _vmStart.IsEnabled; var couldStop = _vmStop.IsEnabled;
        _vmStart.IsEnabled = !busy && _vm == null;
        _vmStop.IsEnabled = _vmRestart.IsEnabled = !busy && _vm != null;
        if (couldStart != _vmStart.IsEnabled || couldStop != _vmStop.IsEnabled)
        {
            Trace.WriteLine($"PersonaBotView.UpdateVmButtons: start={_vmStart.IsEnabled}, stop/restart={_vmStop.IsEnabled} (booting={_booting}, closing={_closing}, changing={_vmChanging}, running={_vm != null})");
        }
    }

    /// <summary>Shutting down or restarting always asks first; it says so plainly when a bot's task would be stopped.</summary>
    private void ConfirmVmChange(bool restart)
    {
        Trace.WriteLine($"PersonaBotView.ConfirmVmChange: restart={restart}, working={_run != null}");
        // Whole sentences for each case, so each can be translated naturally.
        string text;
        if (_run != null)
            text = restart
                ? Loc.Format("{0} is working. Restarting the Linux computer stops its task. Your chats are saved, and you can send another message afterwards.", _persona.Name)
                : Loc.Format("{0} is working. Shutting down the Linux computer stops its task. Your chats are saved, and you can send another message afterwards.", _persona.Name);
        else
            text = restart
                ? Loc.Text("Restarting the Linux computer closes its open windows and anything not saved inside it. Your chats are saved and files in the home folders stay. " +
                    "It takes about a minute and a half to come back.")
                : Loc.Text("Shutting down the Linux computer closes its open windows and anything not saved inside it. Your chats are saved and files in the home folders stay. " +
                    "Press ▶ to start it again.");
        var form = new StackPanel { Spacing = 12 };
        form.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        var confirm = Button(_run != null ? (restart ? Loc.Text("Stop the task and restart") : Loc.Text("Stop the task and shut down")) : (restart ? Loc.Text("Restart") : Loc.Text("Shut down")), () =>
        {
            Trace.WriteLine($"PersonaBotView.ConfirmVmChange: confirmed, restart={restart}, working={_run != null}");
            CloseModal();
            _ = restart ? RestartVmAsync() : StopVmAsync();
        });
        UiKit.Kind(confirm, restart ? ButtonKind.Primary : ButtonKind.Destroy);
        buttons.Children.Add(confirm);
        buttons.Children.Add(Button(Loc.Text("Cancel"), () => { Trace.WriteLine($"PersonaBotView.ConfirmVmChange: cancelled, restart={restart}"); CloseModal(); }));
        form.Children.Add(buttons);
        ShowModal(restart ? Loc.Text("Restart the Linux computer?") : Loc.Text("Shut down the Linux computer?"), form);
    }

    private async Task RestartVmAsync()
    {
        Trace.WriteLine("PersonaBotView.RestartVmAsync enter");
        if (await StopVmAsync())
        {
            await StartVmAsync();
        }
        else
        {
            Trace.WriteLine("PersonaBotView.RestartVmAsync: the stop did not happen, so no start");
        }
        Trace.WriteLine("PersonaBotView.RestartVmAsync exit");
    }

    /// <summary>
    /// The machine stopped by itself (its kernel crashed, it shut itself down): the app catches up, as if it had been
    /// shut down, says why, and offers to start it again. Without this the view kept the last picture of a dead machine.
    /// </summary>
    private async Task MachineStoppedAsync(IGuestRuntime vm, string why)
    {
        ArgumentNullException.ThrowIfNull(vm);
        ArgumentException.ThrowIfNullOrWhiteSpace(why);
        Trace.WriteLine($"PersonaBotView.MachineStoppedAsync enter: {why}");
        // Only the machine that is on show, and not while the app is already stopping or starting it.
        if (!ReferenceEquals(_vm, vm) || _closing)
        {
            Trace.WriteLine($"PersonaBotView.MachineStoppedAsync exit: ignored (not the machine on show={!ReferenceEquals(_vm, vm)}, closing={_closing})");
            return;
        }
        for (var i = 0; i < 100 && (_booting || _vmChanging || _switchingChat); i++) await Task.Delay(200);
        if (!ReferenceEquals(_vm, vm) || _closing)
        {
            Trace.WriteLine($"PersonaBotView.MachineStoppedAsync exit: ignored after waiting (not the machine on show={!ReferenceEquals(_vm, vm)}, closing={_closing})");
            return;
        }
        if (!await StopVmAsync(unexpected: why))
        {
            Trace.TraceWarning($"PersonaBotView.MachineStoppedAsync exit: could not tidy up after the stop (booting={_booting}, changing={_vmChanging}, switching chat={_switchingChat})");
            return;
        }
        // The crash report written for this stop (the Windows app writes one into crashes\ beside the machine), else the console log.
        var log = _machine == null ? "guest-boot.log" : System.IO.Path.Combine(_machine.Folder, "guest-boot.log");
        var crashes = _machine == null ? null : System.IO.Path.Combine(_machine.Folder, "crashes");
        if (crashes != null && System.IO.Directory.Exists(crashes)
            && System.IO.Directory.GetDirectories(crashes).OrderByDescending(d => d, StringComparer.Ordinal).FirstOrDefault() is { } latest
            && DateTime.Now - System.IO.Directory.GetCreationTime(latest) < TimeSpan.FromMinutes(5))
        {
            log = latest;
            Trace.WriteLine($"PersonaBotView.MachineStoppedAsync: crash report in {latest}");
        }
        var form = new StackPanel { Spacing = 12 };
        form.Children.Add(new TextBlock { Text = Loc.Format("The Linux computer stopped by itself: {0}. Your chats are saved.", why), TextWrapping = TextWrapping.Wrap });
        form.Children.Add(new TextBlock { Text = (log.EndsWith(".log", StringComparison.OrdinalIgnoreCase) ? Loc.Text("What it said last is in ") : Loc.Text("What happened (its last words, the PC's view and Windows' logs) is in ")) + log, TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = Brush("#A9B5CC") });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        buttons.Children.Add(Button(Loc.Text("Start it again"), () => { Trace.WriteLine("PersonaBotView.MachineStoppedAsync: Start it again clicked"); CloseModal(); _ = StartVmAsync(); }, ButtonKind.Primary));
        buttons.Children.Add(Button(Loc.Text("Not now"), () => { Trace.WriteLine("PersonaBotView.MachineStoppedAsync: Not now clicked"); CloseModal(); }));
        form.Children.Add(buttons);
        ShowModal(Loc.Text("The Linux computer stopped"), form);
        Trace.WriteLine("PersonaBotView.MachineStoppedAsync exit");
    }

    /// <summary>
    /// Saves the open chat and shuts the guest down cleanly. False if it was not running or could not be saved.
    /// With <paramref name="unexpected"/>, the guest has already stopped by itself, for that reason.
    /// </summary>
    private async Task<bool> StopVmAsync(string? unexpected = null)
    {
        if (_vm == null || _booting || _closing || _vmChanging || _switchingChat)
        {
            Trace.WriteLine($"PersonaBotView.StopVmAsync: skipped (running={_vm != null}, booting={_booting}, closing={_closing}, changing={_vmChanging}, switching chat={_switchingChat})");
            return false;
        }
        Trace.WriteLine($"PersonaBotView.StopVmAsync enter{(unexpected != null ? ": it stopped by itself, " + unexpected : "")}");
        _vmChanging = true; UpdateVmButtons();
        try
        {
            ShowActivity(Loc.Text("Stopping…"));
            _pointerGesture?.Writer.TryComplete();
            _run?.Cancel();
            if (_runFinished != null)
            {
                Trace.WriteLine("PersonaBotView.StopVmAsync: waiting for the bot's run to finish");
                await _runFinished.Task;
            }
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            try
            {
                // The open chat, with no RAM checkpoint: the next start boots fresh and reopens it.
                var state = CaptureChat();
                state.SnapshotTag = null; state.CpuCount = _vm.CpuCount; state.MemoryMb = _vm.MemoryMb;
                if (!_preview) SaveVmSession(state);
                _savedSession = state;
                Trace.WriteLine($"PersonaBotView.StopVmAsync: chat {_chatStore?.ActiveId} saved, entries={_entries.Count}");
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException or Microsoft.Data.Sqlite.SqliteException)
            {
                Trace.TraceError($"PersonaBotView.StopVmAsync exit: chat could not be saved, machine left running: {ex}");
                SetStatus(Loc.Format("The chat could not be saved, so the Linux computer was left running: {0}", ex.Message));
                return false;
            }
            SetStatus(unexpected != null ? Loc.Text("The Linux computer stopped by itself; tidying up…") : Loc.Text("Shutting down the Linux computer…"));
            _desktopState.Text = Loc.TextFor("desktop state", "STOPPING"); _desktopState.Foreground = Brush("#FBBF24");
            _send.IsEnabled = false; _pause.IsEnabled = _freeze.IsEnabled = false;
            var vm = _vm;
            await StopClipboardAsync();
            ForgetBotScreen();
            _vm = null; _computer = null; _humanComputer = null;
            StopRecordingFor(Loc.Text("the Linux computer was stopped."));
            _tools?.Dispose(); _tools = null;
            _screen.ClearAiMarks();
            _chat?.Dispose(); _chat = null;
            Trace.WriteLine($"PersonaBotView.StopVmAsync: powering off {_machine?.Id}");
            await vm.DisposeAsync();
            _machineLease?.Dispose(); _machineLease = null;
            // ▶ and ↻ bring back the machine that was running, unless a switch chose another.
            _nextMachineId ??= _machine?.Id;
            _desktopState.Text = Loc.TextFor("desktop state", "STOPPED"); _desktopState.Foreground = Brush("#F87171");
            ShowActivity(unexpected != null ? Loc.Text("The Linux computer stopped by itself.") : Loc.Text("The Linux computer is off."));
            SetStatus(unexpected != null
                ? Loc.Format("The Linux computer stopped by itself: {0}. Your chats are saved; press ▶ to start it again.", unexpected)
                : Loc.Text("The Linux computer is off. Your chats are saved; press ▶ to start it again."));
            Trace.WriteLine("PersonaBotView.StopVmAsync exit: stopped");
            return true;
        }
        finally
        {
            _vmChanging = false; UpdateVmButtons(); UpdateSendEnabled();
        }
    }

    /// <summary>Boots the guest again and reconnects the open chat, as at start-up.</summary>
    private async Task StartVmAsync()
    {
        if (_vm != null || _booting || _closing || _vmChanging)
        {
            Trace.WriteLine($"PersonaBotView.StartVmAsync: skipped (running={_vm != null}, booting={_booting}, closing={_closing}, changing={_vmChanging})");
            return;
        }
        Trace.WriteLine($"PersonaBotView.StartVmAsync enter: next machine={_nextMachineId ?? _machine?.Id}");
        _vmChanging = true; UpdateVmButtons();
        try
        {
            _desktopState.Text = Loc.TextFor("desktop state", "STARTING"); _desktopState.Foreground = Brush("#FBBF24");
            ShowActivity(Loc.Text("Starting the Linux computer…"));
            _bootTask = BootAsync();
            await _bootTask;
            if (_vm != null)
            {
                _desktopState.Text = Loc.TextFor("desktop state", "LIVE"); _desktopState.Foreground = Brush("#34D399");
                // Control as it was left (On or Shared) shows instead.
                ShowControlState();
                // The machine plays at the app's volume (and is silent when muted).
                if (SoundMuted || SoundVolume < 0.999) _ = ApplyGuestSoundAsync("the machine started");
            }
            else
            {
                _desktopState.Text = Loc.TextFor("desktop state", "STOPPED"); _desktopState.Foreground = Brush("#F87171");
            }
        }
        finally
        {
            _vmChanging = false; UpdateVmButtons(); UpdateSendEnabled();
            Trace.WriteLine($"PersonaBotView.StartVmAsync exit: running={_vm != null}");
        }
    }
}
