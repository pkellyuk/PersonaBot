using Automaton.Core.Models;
using Terminal.Gui;

namespace Automaton.Cli.Services;

internal sealed partial class SettingsDialog
{
    private RadioGroup? _permissionOverrideOptions;
    private int _originalPermissionSelection;

    private View BuildPermissionSettings()
    {
        var view = new View { Width = Dim.Fill(), Height = 12 };
        view.Add(new Label("Chat permission override") { X = 0, Y = 0, Width = Dim.Fill(), Height = 1 });
        _originalPermissionSelection = PermissionOverride.Choices.ToList().IndexOf(PermissionOverride.Normalize(_workingAppConfig.PermissionOverride));
        _permissionOverrideOptions = new RadioGroup(["Each chat decides (none)", "Always ask (ask)", "Allow chat tools (all)"])
        { X = 0, Y = 2, Width = Dim.Fill(), SelectedItem = _originalPermissionSelection, ColorScheme = Colors.Dialog };
        view.Add(_permissionOverrideOptions);
        view.Add(new Label("This profile's local and hosted chats.\nAll includes scheduled hosted chats.\nPeers decide their own permissions.\nBatch still needs --allow-tool.")
        { X = 0, Y = 6, Width = Dim.Fill(), Height = 4, ColorScheme = Colors.Dialog });
        return Scroll(view, 12);
    }

    private bool SavePermissionSettings()
    {
        if (_permissionOverrideOptions == null) return true;
        var selected = _permissionOverrideOptions.SelectedItem;
        if (selected < 0 || selected >= PermissionOverride.Choices.Count)
        { _mainStatusLabel!.Text = "Choose a chat permission policy."; return false; }
        // Keep unknown/case-varied legacy text intact on a no-op save.
        if (selected != _originalPermissionSelection)
            _workingAppConfig.PermissionOverride = PermissionOverride.Choices[selected];
        return true;
    }
}
