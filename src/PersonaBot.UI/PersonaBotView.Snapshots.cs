using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace PersonaBot;

/// <summary>
/// The snapshot manager (PERSONAS.md §2): the Snapshots button beside Settings lists the desktop's saved
/// RAM checkpoints and lets the operator take, restore, rename and delete them. Closing the app no longer
/// takes one (it shuts the VM down), so this is where snapshots come from now.
/// </summary>
public sealed partial class PersonaBotView
{
    private bool _snapshotBusy;
    private StackPanel? _snapshotList;
    private TextBlock? _snapshotMessage;

    /// <summary>The running machine's snapshots, for the VM window.</summary>
    private Control BuildSnapshotSection()
    {
        Trace.WriteLine("PersonaBotView.BuildSnapshotSection enter");
        var content = new StackPanel { Spacing = 12 };
        content.Children.Add(new TextBlock
        {
            Text = "A snapshot saves the whole Linux desktop, including open windows and memory, so you can come back to exactly that moment. "
                 + "Taking or restoring one pauses the desktop while its memory is written or read (a few minutes).",
            TextWrapping = TextWrapping.Wrap, Foreground = Brush("#A9B5CC")
        });
        if (_vm == null || !_vm.SupportsCheckpoints)
        {
            Trace.WriteLine($"PersonaBotView.BuildSnapshotSection exit: no snapshots (vm running={_vm != null}, supports checkpoints={_vm?.SupportsCheckpoints == true})");
            content.Children.Add(new TextBlock
            {
                Text = _vm == null ? "Start a machine to see its snapshots." : $"Snapshots aren't available on this machine ({_vm.Description}).",
                TextWrapping = TextWrapping.Wrap
            });
            return content;
        }
        var name = new TextBox { PlaceholderText = Loc.Text("Name, e.g. Logged in with a full basket"), HorizontalAlignment = HorizontalAlignment.Stretch };
        var take = Button(Loc.Text("Take snapshot"), async () => await TakeSnapshotAsync(name), ButtonKind.Primary);
        var takeRow = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(take, Dock.Right); take.Margin = new Thickness(8, 0, 0, 0);
        takeRow.Children.Add(take); takeRow.Children.Add(name);
        content.Children.Add(takeRow);
        _snapshotMessage = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = Brush("#FBBF24") };
        content.Children.Add(_snapshotMessage);
        _snapshotList = new StackPanel { Spacing = 8 };
        content.Children.Add(_snapshotList);
        _ = RefreshSnapshotListAsync();
        Trace.WriteLine("PersonaBotView.BuildSnapshotSection exit");
        return content;
    }

    /// <summary>Taking or restoring a snapshot changes the desktop under the AI, so the AI must be stopped first.</summary>
    private bool SnapshotAllowed()
    {
        if (_snapshotBusy)
        {
            Trace.WriteLine("PersonaBotView.SnapshotAllowed: no, another snapshot action is running");
            SnapshotMessage("Another snapshot action is still running."); return false;
        }
        if (_run != null)
        {
            Trace.WriteLine("PersonaBotView.SnapshotAllowed: no, a run is active");
            SnapshotMessage("Stop the AI first: a snapshot changes the desktop it is working on."); return false;
        }
        if (_vm == null)
        {
            Trace.WriteLine("PersonaBotView.SnapshotAllowed: no, the machine isn't running");
            SnapshotMessage("The testing computer isn't running."); return false;
        }
        Trace.WriteLine("PersonaBotView.SnapshotAllowed: yes");
        return true;
    }

    private void SnapshotMessage(string text) => Dispatcher.UIThread.Post(() => { if (_snapshotMessage != null) _snapshotMessage.Text = text; });

    private async Task RefreshSnapshotListAsync()
    {
        if (_snapshotList == null || _vm == null)
        {
            Trace.WriteLine($"PersonaBotView.RefreshSnapshotListAsync: skipped (list built={_snapshotList != null}, vm running={_vm != null})");
            return;
        }
        Trace.WriteLine("PersonaBotView.RefreshSnapshotListAsync enter");
        _snapshotList.Children.Clear();
        _snapshotList.Children.Add(new TextBlock { Text = Loc.Text("Loading…"), Foreground = Brush("#A9B5CC") });
        try
        {
            var snapshots = SnapshotStore.Describe(await _vm.ListCheckpointsAsync(_lifetime.Token));
            _snapshotList.Children.Clear();
            if (snapshots.Count == 0)
            {
                _snapshotList.Children.Add(new TextBlock { Text = Loc.Text("No snapshots yet."), Foreground = Brush("#A9B5CC") });
            }
            foreach (var snapshot in snapshots)
            {
                _snapshotList.Children.Add(SnapshotRow(snapshot));
            }
            Trace.WriteLine($"PersonaBotView.RefreshSnapshotListAsync exit: {snapshots.Count}");
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"PersonaBotView.RefreshSnapshotListAsync: snapshots could not be listed, {ex.GetType().Name}: {ex.Message}");
            _snapshotList.Children.Clear();
            SnapshotMessage("Snapshots could not be listed: " + ex.Message);
        }
    }

    private Control SnapshotRow(DesktopSnapshot snapshot)
    {
        var details = new StackPanel { Spacing = 2 };
        details.Children.Add(new TextBlock { Text = snapshot.Name, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
        details.Children.Add(new TextBlock
        {
            Text = $"{snapshot.Saved?.ToLocalTime().ToString("d MMM yyyy, HH:mm") ?? "date unknown"} · {snapshot.Size}" + (snapshot.Note.Length > 0 ? " · " + snapshot.Note : ""),
            FontSize = 12, Foreground = Brush("#A9B5CC"), TextWrapping = TextWrapping.Wrap
        });
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 6, 0, 0) };
        var restore = ConfirmingButton("Restore", "Click again to restore", async () => await RestoreSnapshotAsync(snapshot));
        var rename = Button(Loc.Text("Rename"), () => ShowRename(snapshot, details));
        UiKit.SetText(rename, "Rename", small: true);
        var delete = ConfirmingButton("Delete", "Click again to delete", async () => await DeleteSnapshotAsync(snapshot));
        actions.Children.Add(restore); actions.Children.Add(rename); actions.Children.Add(delete);
        details.Children.Add(actions);
        return new Border { Background = Brush("#1B263B"), BorderBrush = Brush("#2A3853"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 10), Child = details };
    }

    /// <summary>A button that needs a second click within 5 seconds, for actions that can't be undone.</summary>
    private Button ConfirmingButton(string label, string confirmLabel, Func<Task> action)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        ArgumentException.ThrowIfNullOrWhiteSpace(confirmLabel);
        ArgumentNullException.ThrowIfNull(action);
        // Danger until armed, then filled red while it waits for the second click.
        var button = UiKit.TextButton(label, ButtonKind.Danger, small: true);
        var armed = false;
        void Show(bool armedNow)
        {
            UiKit.Kind(button, armedNow ? ButtonKind.Destroy : ButtonKind.Danger);
            UiKit.SetText(button, armedNow ? confirmLabel : label, small: true);
        }
        button.Click += async (_, _) =>
        {
            if (!armed)
            {
                Trace.WriteLine($"PersonaBotView.ConfirmingButton: '{label}' armed, waiting for a second click");
                armed = true; Show(true);
                await Task.Delay(5000);
                armed = false; Show(false);
                return;
            }
            Trace.WriteLine($"PersonaBotView.ConfirmingButton: '{label}' confirmed");
            armed = false; Show(false);
            await action();
        };
        return button;
    }

    private void ShowRename(DesktopSnapshot snapshot, StackPanel details)
    {
        Trace.WriteLine($"PersonaBotView.ShowRename: {snapshot.Tag}");
        var box = new TextBox { Text = snapshot.Name };
        var note = new TextBox { Text = snapshot.Note, PlaceholderText = Loc.Text("Note (optional)") };
        var save = Button(Loc.Text("Save"), async () =>
        {
            Trace.WriteLine($"PersonaBotView.ShowRename: Save clicked for {snapshot.Tag}");
            try { SnapshotStore.Name(snapshot.Tag, box.Text ?? "", note.Text ?? ""); await RefreshSnapshotListAsync(); }
            catch (ArgumentException ex)
            {
                Trace.TraceWarning($"PersonaBotView.ShowRename: {snapshot.Tag} not renamed, {ex.Message}");
                SnapshotMessage(ex.Message);
            }
        }, ButtonKind.Primary);
        details.Children.Add(box); details.Children.Add(note); details.Children.Add(save);
        box.Focus();
    }

    private async Task TakeSnapshotAsync(TextBox nameBox)
    {
        ArgumentNullException.ThrowIfNull(nameBox);
        if (!SnapshotAllowed())
        {
            Trace.WriteLine("PersonaBotView.TakeSnapshotAsync: not allowed now, nothing taken");
            return;
        }
        var name = string.IsNullOrWhiteSpace(nameBox.Text) ? $"Snapshot {DateTime.Now:d MMM, HH:mm}" : nameBox.Text.Trim();
        var tag = SnapshotStore.NewTag();
        Trace.WriteLine($"PersonaBotView.TakeSnapshotAsync enter: '{name}' {tag}");
        _snapshotBusy = true; _send.IsEnabled = false;
        SnapshotMessage("Taking the snapshot… the desktop is paused while its memory is saved. This can take a few minutes.");
        SetStatus(Loc.Text("Taking a desktop snapshot…"));
        var watch = Stopwatch.StartNew();
        try
        {
            using var sync = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            sync.CancelAfter(TimeSpan.FromSeconds(30));
            await _vm!.Shell.SynchronizeAsync(sync.Token);
            Trace.WriteLine($"PersonaBotView.TakeSnapshotAsync: disks synchronised after {watch.Elapsed.TotalSeconds:F0}s, suspending to {tag}");
            await _vm.SuspendAsync(tag, _lifetime.Token);
            Trace.WriteLine($"PersonaBotView.TakeSnapshotAsync: checkpoint written after {watch.Elapsed.TotalSeconds:F0}s, resuming");
            await _vm.ResumeAsync();
            SnapshotStore.Name(tag, name);
            nameBox.Text = "";
            SnapshotMessage($"Saved '{name}' in {watch.Elapsed.TotalSeconds:F0} s.");
            SetStatus("Snapshot saved · " + _platform.MachineSummary(_vm));
            Trace.WriteLine($"PersonaBotView.TakeSnapshotAsync exit: {watch.Elapsed.TotalSeconds:F0}s");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !_lifetime.IsCancellationRequested)
        {
            Trace.TraceError($"PersonaBotView.TakeSnapshotAsync: {tag} failed after {watch.Elapsed.TotalSeconds:F0}s, {ex.GetType().Name}: {ex.Message}");
            SnapshotMessage("The snapshot could not be taken: " + ex.Message);
            SetStatus("Snapshot failed: " + ex.Message);
        }
        finally
        {
            _snapshotBusy = false; UpdateSendEnabled();
            await RefreshSnapshotListAsync();
        }
    }

    private async Task RestoreSnapshotAsync(DesktopSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (!SnapshotAllowed())
        {
            Trace.WriteLine($"PersonaBotView.RestoreSnapshotAsync: not allowed now, {snapshot.Tag} not restored");
            return;
        }
        Trace.WriteLine($"PersonaBotView.RestoreSnapshotAsync enter: '{snapshot.Name}' {snapshot.Tag}");
        _snapshotBusy = true; _send.IsEnabled = false;
        SnapshotMessage($"Restoring '{snapshot.Name}'… the desktop is paused while its memory is loaded.");
        SetStatus(Loc.Text("Restoring a desktop snapshot…"));
        try
        {
            await _vm!.RestoreCheckpointAsync(snapshot.Tag, _lifetime.Token);
            Trace.WriteLine($"PersonaBotView.RestoreSnapshotAsync: {snapshot.Tag} loaded, telling the bot");
            var when = snapshot.Saved?.ToLocalTime().ToString("d MMM yyyy, HH:mm") ?? "an earlier time";
            _chat?.QueueInstruction($"The operator restored the desktop snapshot '{snapshot.Name}' from {when}. Open windows, pages and files may differ from what you last saw. Call cu_begin and inspect a fresh cu_grid before acting.");
            AddMessage("PersonaBot", $"Desktop restored to the snapshot '{snapshot.Name}' ({when}).");
            SnapshotMessage($"Restored '{snapshot.Name}'.");
            SetStatus("Snapshot restored · " + _platform.MachineSummary(_vm));
            _ = RefreshScreenAsync();
            Trace.WriteLine("PersonaBotView.RestoreSnapshotAsync exit");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !_lifetime.IsCancellationRequested)
        {
            Trace.TraceError($"PersonaBotView.RestoreSnapshotAsync: {snapshot.Tag} failed, {ex.GetType().Name}: {ex.Message}");
            SnapshotMessage("The snapshot could not be restored: " + ex.Message);
            SetStatus("Restore failed: " + ex.Message);
        }
        finally
        {
            _snapshotBusy = false; UpdateSendEnabled();
        }
    }

    private async Task DeleteSnapshotAsync(DesktopSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (_snapshotBusy || _vm == null)
        {
            Trace.WriteLine($"PersonaBotView.DeleteSnapshotAsync: skipped {snapshot.Tag} (busy={_snapshotBusy}, vm running={_vm != null})");
            return;
        }
        Trace.WriteLine($"PersonaBotView.DeleteSnapshotAsync enter: {snapshot.Tag}");
        _snapshotBusy = true;
        SnapshotMessage($"Deleting '{snapshot.Name}'…");
        try
        {
            await _vm.DeleteCheckpointAsync(snapshot.Tag);
            SnapshotStore.Forget(snapshot.Tag);
            if (_savedSession?.SnapshotTag == snapshot.Tag) _savedSession.SnapshotTag = null;
            SnapshotMessage($"Deleted '{snapshot.Name}'.");
            Trace.WriteLine($"PersonaBotView.DeleteSnapshotAsync: {snapshot.Tag} deleted");
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"PersonaBotView.DeleteSnapshotAsync: {snapshot.Tag} not deleted, {ex.GetType().Name}: {ex.Message}");
            SnapshotMessage("The snapshot could not be deleted: " + ex.Message);
        }
        finally
        {
            _snapshotBusy = false;
            await RefreshSnapshotListAsync();
            Trace.WriteLine($"PersonaBotView.DeleteSnapshotAsync exit: {snapshot.Tag}");
        }
    }
}
