using System;
using System.ComponentModel;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Threading;
using Automaton.Core.Services;
using Automaton.UI.Surfaces;

namespace Automaton.UI.ViewModels;

/// <summary>
/// Permission prompts, mirrored to browsers.
/// </summary>
/// <remarks>
/// <para>
/// A tool that needs consent stops and asks. Until now it asked only on the
/// desktop, so a request raised while someone was working from a browser was
/// invisible - and because these block the turn, the conversation simply
/// stopped with no indication why. A remote device asking to control the
/// desktop is the sharpest case: the prompt appears on the master while the
/// person is elsewhere.
/// </para>
/// <para>
/// This mirrors the desktop's own dialog rather than replacing it. Both read
/// the same pending request and both answer it through
/// <see cref="MainWindowViewModel.ResolvePendingPermission"/>, so whichever is
/// answered first settles it and the other closes.
/// </para>
/// </remarks>
public partial class MainWindowViewModel
{
    private bool _webUiPermissionWired;

    /// <inheritdoc />
    public event EventHandler? PermissionChanged;

    private void StartWebUiPermissionWatch()
    {
        if (_webUiPermissionWired)
        {
            return;
        }

        _webUiPermissionWired = true;
        PropertyChanged += OnWebUiPermissionPropertyChanged;
        AutomatonDebug.Log("[WebUi] permission watch started");
    }

    private void OnWebUiPermissionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ShowPermissionDialog)
            or nameof(PermissionDialogTitle)
            or nameof(PermissionDialogMessage)
            or nameof(PermissionDialogDetails))
        {
            RaiseWebUiPermissionChanged();
        }
    }

    /// <inheritdoc />
    public string BuildPermissionJson()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            return Dispatcher.UIThread.Invoke(BuildPermissionJson);
        }

        return JsonSerializer.Serialize(new
        {
            @event = "PermissionRequest",
            show = ShowPermissionDialog,
            title = PermissionDialogTitle ?? "Permission request",
            message = PermissionDialogMessage ?? string.Empty,
            // The details carry what is actually being asked for - the command,
            // the path, the reason - and are the whole basis for deciding.
            details = PermissionDialogDetails ?? string.Empty,
        });
    }

    /// <inheritdoc />
    public async Task RespondToPermissionAsync(bool granted)
    {
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (!ShowPermissionDialog)
            {
                // Already answered, at the desktop or by another browser.
                AutomatonDebug.Log("[WebUi] permission answer ignored - nothing is pending");
                return;
            }

            AutomatonDebug.Log($"[WebUi] permission {(granted ? "granted" : "denied")} from a browser");

            // Never the full-permission variant. That is a standing grant for
            // everything afterwards, and it is not something to hand out from a
            // phone on the strength of one prompt.
            ResolvePendingPermission(granted, fullPermission: false);
        });
    }

    internal void RaiseWebUiPermissionChanged()
    {
        if (PermissionChanged is null)
        {
            return;
        }

        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(RaiseWebUiPermissionChanged);
            return;
        }

        try
        {
            PermissionChanged.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"[WebUi] permission notification failed: {ex.Message}");
        }
    }
}
