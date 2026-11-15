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
    private readonly Button _vmStart = VmButton("▶", "Start this computer");
    private readonly Button _vmStop = VmButton("■", "Shut this computer down (your chats are saved)");
    private readonly Button _vmRestart = VmButton("↻", "Restart this computer");
    private bool _vmChanging;

    private static Button VmButton(string glyph, string tip)
    {
        var button = new Button
        {
            Content = new TextBlock { Text = glyph, FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
            Width = 30, Height = 26, Padding = new Thickness(0), CornerRadius = new CornerRadius(6), IsEnabled = false,
            Background = Brush("#1B263B"), BorderBrush = Brush("#2A3853"), BorderThickness = new Thickness(1)
        };
        ToolTip.SetTip(button, tip);
        return button;
    }

    /// <summary>The three buttons, for the right of the desktop's header.</summary>
    private Control BuildVmControls()
    {
        _vmStart.Click += async (_, _) => await StartVmAsync();
        _vmStop.Click += (_, _) => ConfirmVmChange(restart: false);
        _vmRestart.Click += (_, _) => ConfirmVmChange(restart: true);
        // One group: "VM" then the three buttons, in a faint outline.
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(new TextBlock { Text = "VM", FontSize = 11, FontWeight = FontWeight.Bold, Foreground = Brush("#A9B5CC"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 4, 0) });
        row.Children.Add(_vmStart); row.Children.Add(_vmStop); row.Children.Add(_vmRestart);
        UpdateVmButtons();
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
        UpdateTagsButton();
        UpdateSplash();
        UpdateDesktopCursor();
        MachineStateChanged?.Invoke();
        _vmStart.IsEnabled = !busy && _vm == null;
        _vmStop.IsEnabled = _vmRestart.IsEnabled = !busy && _vm != null;
    }

    /// <summary>Shutting down or restarting always asks first; it says so plainly when a bot's task would be stopped.</summary>
    private void ConfirmVmChange(bool restart)
    {
        Trace.WriteLine($"PersonaBotView.ConfirmVmChange: restart={restart}, working={_run != null}");
        var action = restart ? "Restarting" : "Shutting down";
        var text = _run != null
            ? $"{_persona.Name} is working. {action} the Linux computer stops its task. Your chats are saved, and you can send another message afterwards."
            : $"{action} the Linux computer closes its open windows and anything not saved inside it. Your chats are saved and files in the home folders stay."
              + (restart ? " It takes about a minute and a half to come back." : " Press ▶ to start it again.");
        var form = new StackPanel { Spacing = 12 };
        form.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        var confirm = Button(_run != null ? (restart ? "Stop the task and restart" : "Stop the task and shut down") : (restart ? "Restart" : "Shut down"), () =>
        {
            CloseModal();
            _ = restart ? RestartVmAsync() : StopVmAsync();
        });
        confirm.Background = Brush(restart ? "#2C5EE8" : "#B4232F"); confirm.Foreground = Brushes.White;
        buttons.Children.Add(confirm);
        buttons.Children.Add(Button("Cancel", CloseModal));
        form.Children.Add(buttons);
        ShowModal(restart ? "Restart the Linux computer?" : "Shut down the Linux computer?", form);
    }

    private async Task RestartVmAsync()
    {
        Trace.WriteLine("PersonaBotView.RestartVmAsync enter");
        if (await StopVmAsync()) await StartVmAsync();
        Trace.WriteLine("PersonaBotView.RestartVmAsync exit");
    }

    /// <summary>Saves the open chat and shuts the guest down cleanly. False if it was not running or could not be saved.</summary>
    private async Task<bool> StopVmAsync()
    {
        if (_vm == null || _booting || _closing || _vmChanging || _switchingChat) return false;
        Trace.WriteLine("PersonaBotView.StopVmAsync enter");
        _vmChanging = true; UpdateVmButtons();
        try
        {
            ShowActivity("Stopping…");
            _pointerGesture?.Writer.TryComplete();
            _run?.Cancel();
            if (_runFinished != null) await _runFinished.Task;
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            try
            {
                // The open chat, with no RAM checkpoint: the next start boots fresh and reopens it.
                var state = CaptureChat();
                state.SnapshotTag = null; state.CpuCount = _vm.CpuCount; state.MemoryMb = _vm.MemoryMb;
                if (!_preview) SaveVmSession(state);
                _savedSession = state;
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException or Microsoft.Data.Sqlite.SqliteException)
            {
                SetStatus("The chat could not be saved, so the Linux computer was left running: " + ex.Message);
                return false;
            }
            SetStatus("Shutting down the Linux computer…");
            _desktopState.Text = "STOPPING"; _desktopState.Foreground = Brush("#FBBF24");
            _send.IsEnabled = false; _pause.IsEnabled = _freeze.IsEnabled = false;
            var vm = _vm;
            _vm = null; _computer = null; _humanComputer = null;
            StopRecordingFor("the Linux computer was stopped.");
            _tools?.Session.Dispose(); _tools = null;
            _screen.ClearAiMarks();
            _chat?.Dispose(); _chat = null;
            await vm.DisposeAsync();
            _machineLease?.Dispose(); _machineLease = null;
            // ▶ and ↻ bring back the machine that was running, unless a switch chose another.
            _nextMachineId ??= _machine?.Id;
            _desktopState.Text = "STOPPED"; _desktopState.Foreground = Brush("#F87171");
            ShowActivity("The Linux computer is off.");
            SetStatus("The Linux computer is off. Your chats are saved; press ▶ to start it again.");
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
        if (_vm != null || _booting || _closing || _vmChanging) return;
        Trace.WriteLine("PersonaBotView.StartVmAsync enter");
        _vmChanging = true; UpdateVmButtons();
        try
        {
            _desktopState.Text = "STARTING"; _desktopState.Foreground = Brush("#FBBF24");
            ShowActivity("Starting the Linux computer…");
            _bootTask = BootAsync();
            await _bootTask;
            if (_vm != null)
            {
                _desktopState.Text = "LIVE"; _desktopState.Foreground = Brush("#34D399");
            }
            else
            {
                _desktopState.Text = "STOPPED"; _desktopState.Foreground = Brush("#F87171");
            }
        }
        finally
        {
            _vmChanging = false; UpdateVmButtons(); UpdateSendEnabled();
            Trace.WriteLine($"PersonaBotView.StartVmAsync exit: running={_vm != null}");
        }
    }
}
