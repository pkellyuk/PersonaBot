using System.Data.Common;
using System.Text.Json;
using Automaton.Core.Models;

namespace Automaton.Cli.Pages;

internal sealed partial class ChatPage
{
    private Func<string?>? _permissionOverrideReader;
    private string _settingsPermission = PermissionOverride.None;
    private bool _permissionReadFailed;
    private bool _peerOwnsPermissions;
    private Func<bool, Task>? _savePermissionMode;
    private bool _permissionModeSavePending;
    internal Task PermissionModeSaveCompletion { get; private set; } = Task.CompletedTask;
    internal void SetPermissionModeSaveHandler(Func<bool, Task> save) => _savePermissionMode = save;

    internal bool CanTogglePermission
    {
        get { lock (_lock) return !_peerOwnsPermissions && !_permissionReadFailed && !_permissionModeSavePending && _settingsPermission == PermissionOverride.None; }
    }

    internal string PermissionModeLabel
    {
        get
        {
            lock (_lock) return _peerOwnsPermissions ? "Perm: PEER" : _permissionReadFailed ? "Perm: ASK!" :
                _settingsPermission == PermissionOverride.All ? "Perm: ALL*" :
                _settingsPermission == PermissionOverride.Ask ? "Perm: ASK*" : _fullPermissionMode ? "Perm: FULL" : "Perm: ASK";
        }
    }

    private string PermissionStatusText => _peerOwnsPermissions ? "Permissions: PEER (owner decides)" :
        _permissionReadFailed ? "Permissions: ASK (settings unavailable)" :
        _settingsPermission == PermissionOverride.All ? "Permissions: ALL (Settings)" :
        _settingsPermission == PermissionOverride.Ask ? "Permissions: ASK (Settings)" :
        _fullPermissionMode ? "Permissions: FULL" : "Permissions: ASK";

    internal void ConfigurePermissionPolicy(Func<string?> reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        _permissionOverrideReader = reader; RefreshPermissionPolicy();
    }

    internal void RefreshPermissionPolicy()
    {
        var reader = _permissionOverrideReader;
        if (reader == null) return;
        string value; var failed = false;
        try { value = PermissionOverride.Normalize(reader()); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or DbException or InvalidOperationException)
        {
            // A failed read must not retain a previous ALL decision or allow a
            // chat's FULL flag to bypass a potentially stricter stored policy.
            value = PermissionOverride.Ask; failed = true;
        }
        lock (_lock) { _settingsPermission = value; _permissionReadFailed = failed; }
        UpdateUi();
    }

    internal void SetPeerPermissionOwner(bool peerOwnsPermissions)
    {
        lock (_lock) _peerOwnsPermissions = peerOwnsPermissions;
        RefreshPermissionPolicy(); UpdateUi();
    }

    internal void RestoreLocalPermissionMode(bool fullPermission)
    {
        lock (_lock) _peerOwnsPermissions = false;
        SetPermissionMode(fullPermission, announce: false);
        RefreshPermissionPolicy();
    }

    private async Task SavePermissionModeAsync(bool full)
    {
        try { await _savePermissionMode!(full).ConfigureAwait(false); }
        catch (Exception ex) { AddErrorMessage($"Permission mode was not changed: {ex.Message}"); }
        finally { lock (_lock) _permissionModeSavePending = false; UpdateUi(); }
    }
}
