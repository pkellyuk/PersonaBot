using Automaton.Cli.Pages;
using Automaton.Cli.Shell;
using Terminal.Gui;

namespace Automaton.Cli.Tests;

/// <summary>Existing action scenarios now exercise visible buttons/menus, using their internal keys only to find menu entries.</summary>
internal static class UiActionTestDriver
{
    internal static void ActionOrKey(Key key)
    {
        var page = Application.Top.Subviews.OfType<ContentHost>().SingleOrDefault()?.Current as ListPageBase;
        if (page != null && !page.HasActiveDialog && TryAction(page, key)) return;
        Application.Top.ProcessKey(new(key, new()));
    }

    internal static bool TryAction(ListPageBase page, Key key)
    {
        if (page.HasActiveDialog) return false;
        if (key == (Key)'r' || key == Key.R) { Click(page.Root.Subviews.OfType<Button>().Single(button => button.Text.ToString() == "Refresh")); return true; }
        var entries = PageActions.For(page.Id);
        var index = entries.ToList().FindIndex(action => action.Key == key ||
            (uint)key <= 127 && char.ToLowerInvariant((char)(uint)action.Key) == char.ToLowerInvariant((char)(uint)key));
        if (index < 0 || key == Key.Enter) return false;
        Click(page.Root.Subviews.OfType<Button>().Single(button => button.Text.ToString() == "Actions"));
        var dialog = page.Root.Subviews.OfType<Dialog>().Single();
        var list = dialog.Subviews.SelectMany(view => new[] { view }.Concat(view.Subviews)).OfType<ListView>().Single();
        list.SetFocus();
        for (var i = 0; i < entries.Count && list.SelectedItem != index; i++)
            list.ProcessKey(new(list.SelectedItem < index ? Key.CursorDown : Key.CursorUp, new()));
        list.ProcessKey(new(Key.Enter, new()));
        return true;
    }

    internal static void ChooseShell(string title)
    {
        var menu = Application.Top.Subviews.OfType<Automaton.Cli.Shell.StatusBar>().Single().Subviews.OfType<Button>().Single(button => button.Text.ToString() == "Menu");
        Click(menu);
        var dialog = Application.Top.Subviews.OfType<ShellActionMenu>().Single();
        var list = dialog.Subviews.SelectMany(view => new[] { view }.Concat(view.Subviews)).OfType<ListView>().Single();
        var entries = list.Source.ToList().Cast<object>().Select(item => item.ToString()).ToList(); var index = entries.IndexOf(title);
        if (index < 0) throw new InvalidOperationException($"Missing menu entry '{title}'.");
        list.SetFocus();
        for (var i = 0; i < entries.Count && list.SelectedItem != index; i++)
            list.ProcessKey(new(list.SelectedItem < index ? Key.CursorDown : Key.CursorUp, new()));
        list.ProcessKey(new(Key.Enter, new()));
    }

    internal static async Task ChooseAsync(ListPageBase page, string choice)
    {
        static IEnumerable<View> Find(View root) => root.Subviews.SelectMany(view => new[] { view }.Concat(Find(view)));
        var end = DateTime.UtcNow.AddSeconds(5);
        ListView? list = null;
        while (list == null && DateTime.UtcNow < end)
        {
            for (var i = 0; i < 8; i++) Application.MainLoop?.MainIteration();
            list = page.Root.Subviews.OfType<Dialog>().SelectMany(dialog => Find(dialog).OfType<ListView>())
                .SingleOrDefault(candidate => candidate.Source?.ToList().Cast<object>().Any(item => item.ToString() == choice) == true);
            if (list == null) await Task.Delay(5);
        }
        if (list == null) throw new InvalidOperationException($"Missing choice '{choice}'.");
        var entries = list.Source.ToList().Cast<object>().Select(item => item.ToString()).ToList(); var target = entries.IndexOf(choice);
        if (!list.HasFocus) throw new InvalidOperationException("Choice list must initially receive focus.");
        for (var i = 0; i < entries.Count && list.SelectedItem != target; i++) Application.Top.ProcessKey(new(list.SelectedItem < target ? Key.CursorDown : Key.CursorUp, new()));
        if (list.SelectedItem != target) throw new InvalidOperationException($"Choice '{choice}' could not be selected using arrow keys.");
        Application.Top.ProcessKey(new(Key.Enter, new()));
        for (var i = 0; i < 8; i++) Application.MainLoop?.MainIteration();
    }

    internal static async Task ConfirmAsync(ListPageBase page, string title)
    {
        static IEnumerable<View> Find(View root) => root.Subviews.SelectMany(view => new[] { view }.Concat(Find(view)));
        void Pump() { for (var i = 0; i < 8; i++) Application.MainLoop?.MainIteration(); }
        var end = DateTime.UtcNow.AddSeconds(5);
        Dialog? dialog = null;
        while (dialog == null && DateTime.UtcNow < end)
        {
            Pump(); dialog = page.Root.Subviews.OfType<Dialog>().SingleOrDefault(candidate => Find(candidate).OfType<Button>().Any(button => button.Text.ToString() == title));
            if (dialog == null) await Task.Delay(5);
        }
        if (dialog == null) throw new InvalidOperationException($"Missing confirmation button '{title}'.");
        var buttons = Find(dialog).OfType<Button>().ToArray();
        if (!buttons.Single(button => button.Text.ToString() == "Cancel").HasFocus) throw new InvalidOperationException("Confirmation must initially focus Cancel.");
        var selected = buttons.Single(button => button.Text.ToString() == title);
        for (var i = 0; i < 100 && !selected.HasFocus; i++) { Application.Top.ProcessKey(new(Key.Tab, new())); Pump(); }
        if (!selected.HasFocus) throw new InvalidOperationException($"Confirmation '{title}' is not reachable using Tab.");
        Application.Top.ProcessKey(new(Key.Enter, new())); Pump();
    }

    private static void Click(Button button) { button.SetFocus(); button.ProcessKey(new(Key.Enter, new())); }
}
