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
            throw new GuestStartupException(name, name + " stopped responding. Try again or inspect the disk with Rescue.",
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
            _startupActions.Children.Add(Button("Cancel startup", () => { _startupCancellation?.Cancel(); SetStatus("Stopping startup…"); }));
            return;
        }
        if (_rescueBusy)
        {
            _startupActions.Children.Add(Button("Cancel rescue", () => _rescueCancellation?.Cancel()));
            return;
        }
        if (_startupError == null || _vm != null) return;
        _startupActions.Children.Add(Button("Try again", async () => await StartVmAsync(), ButtonKind.Primary));
        if (_machine != null && _platform.SupportsRescue(_machine))
        {
            _startupActions.Children.Add(Button("Rescue: inspect disk", () => _rescueTask = RunRescueAsync(repair: false)));
            _startupActions.Children.Add(Button("Repair filesystem on a copy", () => _rescueTask = RunRescueAsync(repair: true)));
        }
        if (_rescueResult is { } result)
        {
            _startupActions.Children.Add(Button("View rescue report", () => ShowRecoveryReport(result.ReportPath)));
            if (result.RepairedDisk != null)
                _startupActions.Children.Add(Button("Review repaired disk", () => ConfirmRescueDisk(result)));
        }
        if (_machine != null)
            _startupActions.Children.Add(Button("View startup log", () => ShowRecoveryReport(Path.Combine(_machine.Folder, "guest-boot.log"))));
    }

    private void ShowRecoveryReport(string path)
    {
        string text;
        try { text = File.Exists(path) ? File.ReadAllText(path) : "No log was written. " + path; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { text = "The report could not be opened: " + ex.Message; }
        var form = new StackPanel { Spacing = 12 };
        form.Children.Add(new TextBox { Text = text.Length > 60000 ? text[^60000..] : text, IsReadOnly = true,
            AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 350 });
        form.Children.Add(Button("Close", CloseModal));
        ShowModal("Recovery report", form, 760);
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
        catch (OperationCanceledException) { _startupError = "Rescue was cancelled. The original disk is unchanged."; }
        catch (Exception ex) { _startupError = "Rescue could not complete: " + ex.Message + " The original disk is unchanged."; }
        finally
        {
            _rescueCancellation.Dispose(); _rescueCancellation = null;
            _rescueBusy = false; _vmChanging = false; UpdateVmButtons();
        }
    }

    private void ConfirmRescueDisk(RescueResult result)
    {
        var form = new StackPanel { Spacing = 12 };
        form.Children.Add(new TextBlock { Text = "Use this repaired disk for the next start? The original disk will be kept beside it as a backup. Filesystem repair can move damaged files into lost+found; review the rescue report first.", TextWrapping = TextWrapping.Wrap });
        form.Children.Add(Button("View report", () => ShowRecoveryReport(result.ReportPath)));
        form.Children.Add(Button("Use repaired disk", async () =>
        {
            CloseModal();
            if (_machine == null || _vm != null || _booting || _rescueBusy || _vmChanging) return;
            _vmChanging = true; UpdateVmButtons();
            try
            {
                await _platform.ApplyRescueAsync(_machine, _settings.ForMachine(_machine), result, _lifetime.Token);
                _startupError = "The repaired disk is ready. The original disk is preserved as a backup. Choose Try again.";
                _rescueResult = result with { RepairedDisk = null };
            }
            catch (Exception ex) { _startupError = "The repaired disk could not be applied: " + ex.Message; }
            finally { _vmChanging = false; UpdateVmButtons(); }
        }, ButtonKind.Primary));
        form.Children.Add(Button("Keep original disk", CloseModal));
        ShowModal("Use repaired disk?", form);
    }
}
