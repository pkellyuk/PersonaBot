using System;
using System.Linq;
using System.Threading.Tasks;
using Automaton.Cli.Services;
using Automaton.Cli.Shell;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Terminal.Gui;

namespace Automaton.Cli.Pages;

/// <summary>
/// Settings page: hosts the (formerly modal) <see cref="SettingsDialog"/> form
/// inline so the shell has no modal dialog for editing settings. The form is
/// rebuilt fresh each time the page is opened; Save applies changes through the
/// registered handler and closes back to the chat page.
/// </summary>
internal sealed class SettingsPage : IShellPage
{
    private SettingsDialog? _form;
    private Func<(AppConfig Config, ConnectionConfig Connection, SyslogConfig Syslog, string ConfigPath, DeviceIdentity? DeviceIdentity)>? _snapshotProvider;
    private Func<SettingsDialogResult, Task>? _applyHandler;

    public SettingsPage()
    {
        Root = new View
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(),
            CanFocus = false
        };
    }

    public string Id => "settings";

    public string Title => "Settings";

    public View Root { get; }

    /// <summary>Raised after Save/Close so the shell can navigate back to chat.</summary>
    public event Action? CloseRequested;

    /// <summary>
    /// Registers the snapshot provider (loads fresh config on every open) and
    /// the apply handler (persists + applies a saved result).
    /// </summary>
    public void Configure(
        Func<(AppConfig Config, ConnectionConfig Connection, SyslogConfig Syslog, string ConfigPath, DeviceIdentity? DeviceIdentity)> snapshotProvider,
        Func<SettingsDialogResult, Task> applyHandler)
    {
        _snapshotProvider = snapshotProvider;
        _applyHandler = applyHandler;
    }

    public void OnNavigatedTo() => RebuildForm();

    public void OnNavigatedFrom()
    {
    }

    public void FocusContent()
    {
        var focusable = Root.Subviews.FirstOrDefault(v => v.CanFocus);
        focusable?.SetFocus();
    }

    public bool HandleDialogKeys(View.KeyEventEventArgs args) => false;

    public void HandleGlobalKeyFallback(View.KeyEventEventArgs args)
    {
    }

    public void HandleShellCommand(ShellCommand command)
    {
    }

    public void SignalInputLoopEnd()
    {
    }

    private void RebuildForm()
    {
        if (_snapshotProvider == null || _applyHandler == null)
        {
            return;
        }

        if (_form != null)
        {
            _form.Closed -= HandleFormClosed;
        }

        var snapshot = _snapshotProvider();
        var form = new SettingsDialog(snapshot.Config, snapshot.Connection, snapshot.Syslog, snapshot.ConfigPath, snapshot.DeviceIdentity, CliPromptTemplates.BeginEdit());
        _form = form;
        form.Closed += HandleFormClosed;

        Root.RemoveAll();
        Root.Add(form.BuildView());
        Root.SetNeedsDisplay();
    }

    private async void HandleFormClosed()
    {
        var form = _form;
        var apply = _applyHandler;
        if (form?.Result is { Saved: true } result && apply != null)
        {
            try
            {
                await apply(result);
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"[SettingsPage] apply failed: {ex.Message}");
                form.ShowError(ex.Message);
                return;
            }
        }

        CloseRequested?.Invoke();
    }
}
