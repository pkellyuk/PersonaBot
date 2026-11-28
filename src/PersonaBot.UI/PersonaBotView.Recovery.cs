using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using System.IO;

namespace PersonaBot;

public sealed partial class PersonaBotView
{
    private CancellationTokenSource? _startupCancellation, _rescueCancellation;
    private string? _startupError;
    private bool _rescueBusy;
    private Task? _rescueTask;
    private RescueResult? _rescueResult;
    private StackPanel? _startupActions;

    private async Task StartupStageAsync(string name, TimeSpan timeout, Func<CancellationToken, Task> work, CancellationToken token)
    {
        SetStatus(name + "…");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(timeout);
        try { await work(limit.Token); }
        catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
        {
            throw new GuestStartupException(name, Loc.Format("{0} stopped responding. Try again or inspect the disk with Rescue.", name),
                _machine == null ? "" : Path.Combine(_machine.Folder, "guest-boot.log"), ex);
        }
    }

    private Control BuildStartupActions()
    {
        _startupActions = new StackPanel { Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center, MaxWidth = 540 };
        return _startupActions;
    }

    private void UpdateStartupActions()
    {
        if (_startupActions == null) return;
        _startupActions.Children.Clear();
        if (_booting)
        {
            _startupActions.Children.Add(Button(Loc.Text("Cancel startup"), () => { _startupCancellation?.Cancel(); SetStatus(Loc.Text("Stopping startup…")); }));
            return;
        }
        if (_rescueBusy)
        {
            _startupActions.Children.Add(Button(Loc.Text("Cancel rescue"), () => _rescueCancellation?.Cancel()));
            return;
        }
        if (_startupError == null || _vm != null) return;
        _startupActions.Children.Add(Button(Loc.Text("Try again"), async () => await StartVmAsync(), ButtonKind.Primary));
        if (_machine != null && _platform.SupportsRescue(_machine))
        {
            _startupActions.Children.Add(Button(Loc.Text("Rescue: inspect disk"), () => _rescueTask = RunRescueAsync(repair: false)));
            _startupActions.Children.Add(Button(Loc.Text("Repair filesystem on a copy"), () => _rescueTask = RunRescueAsync(repair: true)));
        }
        if (_rescueResult is { } result)
        {
            _startupActions.Children.Add(Button(Loc.Text("View rescue report"), () => ShowRecoveryReport(result.ReportPath)));
            if (result.RepairedDisk != null)
                _startupActions.Children.Add(Button(Loc.Text("Review repaired disk"), () => ConfirmRescueDisk(result)));
        }
        if (_machine != null)
            _startupActions.Children.Add(Button(Loc.Text("View startup log"), () => ShowRecoveryReport(Path.Combine(_machine.Folder, "guest-boot.log"))));
    }

    private void ShowRecoveryReport(string path)
    {
        string text;
        try { text = File.Exists(path) ? File.ReadAllText(path) : Loc.Format("No log was written. {0}", path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { text = Loc.Format("The report could not be opened: {0}", ex.Message); }
        var form = new StackPanel { Spacing = 12 };
        form.Children.Add(new TextBox { Text = text.Length > 60000 ? text[^60000..] : text, IsReadOnly = true,
            AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 350 });
        form.Children.Add(Button(Loc.Text("Close"), CloseModal));
        ShowModal(Loc.Text("Recovery report"), form, 760);
    }

    private async Task RunRescueAsync(bool repair)
    {
        if (_machine == null || _vm != null || _booting || _rescueBusy || _closing) return;
        _rescueBusy = true; _vmChanging = true; _rescueResult = null;
        _rescueCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        UpdateVmButtons();
        try
        {
            _rescueResult = await _platform.RescueAsync(_machine, _settings.ForMachine(_machine), repair, SetStatus, _rescueCancellation.Token);
            _startupError = _rescueResult.Summary;
            SetStatus(_rescueResult.Summary);
        }
        catch (OperationCanceledException) { _startupError = Loc.Text("Rescue was cancelled. The original disk is unchanged."); }
        catch (Exception ex) { _startupError = Loc.Format("Rescue could not complete: {0} The original disk is unchanged.", ex.Message); }
        finally
        {
            _rescueCancellation.Dispose(); _rescueCancellation = null;
            _rescueBusy = false; _vmChanging = false; UpdateVmButtons();
        }
    }

    private void ConfirmRescueDisk(RescueResult result)
    {
        var form = new StackPanel { Spacing = 12 };
        form.Children.Add(new TextBlock { Text = Loc.Text("Use this repaired disk for the next start? The original disk will be kept beside it as a backup. Filesystem repair can move damaged files into lost+found; review the rescue report first."), TextWrapping = TextWrapping.Wrap });
        form.Children.Add(Button(Loc.Text("View report"), () => ShowRecoveryReport(result.ReportPath)));
        form.Children.Add(Button(Loc.Text("Use repaired disk"), async () =>
        {
            CloseModal();
            if (_machine == null || _vm != null || _booting || _rescueBusy || _vmChanging) return;
            _vmChanging = true; UpdateVmButtons();
            try
            {
                await _platform.ApplyRescueAsync(_machine, _settings.ForMachine(_machine), result, _lifetime.Token);
                _startupError = Loc.Text("The repaired disk is ready. The original disk is preserved as a backup. Choose Try again.");
                _rescueResult = result with { RepairedDisk = null };
            }
            catch (Exception ex) { _startupError = Loc.Format("The repaired disk could not be applied: {0}", ex.Message); }
            finally { _vmChanging = false; UpdateVmButtons(); }
        }, ButtonKind.Primary));
        form.Children.Add(Button(Loc.Text("Keep original disk"), CloseModal));
        ShowModal(Loc.Text("Use repaired disk?"), form);
    }
}
