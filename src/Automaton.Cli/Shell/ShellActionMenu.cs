using Terminal.Gui;

namespace Automaton.Cli.Shell;

/// <summary>A visible, keyboard-operated menu with exactly-once selection and close.</summary>
internal sealed class ShellActionMenu : Dialog
{
    private bool _closed;
    private readonly Action _close;
    private readonly ListView _list;
    private readonly IReadOnlyList<(string Title, Action Invoke)> _actions;
    private readonly Func<bool>? _canInvoke;

    internal ShellActionMenu(string title, IReadOnlyList<(string Title, Action Invoke)> actions, Action close, Func<bool>? canInvoke = null)
        : base(title)
    {
        _actions = actions; _close = close; _canInvoke = canInvoke;
        Width = Dim.Percent(90); Height = Dim.Percent(75); ColorScheme = Colors.Dialog;
        var choose = new Button("Choose") { IsDefault = true };
        var cancel = new Button("Close");
        choose.Clicked += Choose; cancel.Clicked += CloseMenu;
        AddButton(choose); AddButton(cancel);
        // These dialogs are overlays, not nested Application.Run loops. gui.cs
        // leaves native button positions at (0,0) until a run; place them here.
        choose.X = 0; choose.Y = Pos.AnchorEnd(1);
        cancel.X = Pos.Right(choose) + 1; cancel.Y = Pos.AnchorEnd(1);
        _list = new ListView(actions.Select(action => action.Title).ToList())
        { X = 0, Y = 0, Width = Dim.Fill(), Height = Dim.Fill(2), ColorScheme = Colors.Dialog };
        _list.OpenSelectedItem += _ => Choose(); Add(_list);
    }

    internal void FocusChoices() => _list.SetFocus();
    internal void CloseMenu()
    {
        if (_closed) return;
        _closed = true; _close();
    }
    private void Choose()
    {
        if (_closed || _canInvoke?.Invoke() == false || _list.SelectedItem < 0 || _list.SelectedItem >= _actions.Count) return;
        var action = _actions[_list.SelectedItem].Invoke;
        CloseMenu(); action();
    }
    public override bool ProcessKey(KeyEvent keyEvent)
    {
        if (keyEvent.Key == Key.Esc) { CloseMenu(); return true; }
        return base.ProcessKey(keyEvent);
    }
}
