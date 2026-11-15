using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace PersonaBot;

/// <summary>Independent computers and chat sessions. Selecting a tab never stops its predecessor.</summary>
public sealed class VmWorkspace : UserControl
{
    private sealed record Tab(PersonaBotView View, TabStripItem Item, TextBlock Label);
    private readonly Func<IPersonaBotPlatform> _platformFactory;
    private readonly List<Tab> _open = [];
    private readonly ObservableCollection<TabStripItem> _items = [];
    private readonly TabStrip _strip = new();
    private readonly ContentControl _selected = new();
    private readonly DockPanel _toolbar = new() { Margin = new Thickness(8, 4) };
    private readonly Button _exitFullscreen = new() { Content = "Exit fullscreen · F11", Margin = new Thickness(8), Padding = new Thickness(12, 6),
        Background = new SolidColorBrush(Color.Parse("#121A2B")), Foreground = Brushes.White, BorderBrush = Brushes.SlateGray, BorderThickness = new Thickness(1),
        HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, IsVisible = false, ZIndex = 100 };
    private readonly TextBlock _notice = new() { Margin = new Thickness(12, 4), Foreground = Brushes.Khaki, TextWrapping = TextWrapping.Wrap };
    private readonly bool _preview;
    private bool _fullscreen;
    public bool IsClosing { get; private set; }
    public event Action? ShutdownCompleted;
    public event Action<bool>? FullscreenChanged;

    public VmWorkspace(Func<IPersonaBotPlatform> platformFactory, bool preview = false)
    {
        _platformFactory = platformFactory;
        _preview = preview;
        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*") };
        var add = new Button { Content = "＋ VM", Margin = new Thickness(4, 0), IsEnabled = !preview };
        add.Click += (_, _) => ShowMachines(add);
        DockPanel.SetDock(add, Dock.Right); _toolbar.Children.Add(add);
        var fullscreen = new Button { Content = "Fullscreen · F11", Margin = new Thickness(4, 0) };
        fullscreen.Click += (_, _) => ToggleFullscreen();
        DockPanel.SetDock(fullscreen, Dock.Right); _toolbar.Children.Add(fullscreen);
        _strip.ItemsSource = _items;
        _strip.SelectionChanged += (_, _) => SelectTab();
        _toolbar.Children.Add(new ScrollViewer { Content = _strip, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled });
        root.Children.Add(_toolbar);
        Grid.SetRow(_notice, 1); root.Children.Add(_notice);
        Grid.SetRow(_selected, 2); root.Children.Add(_selected);
        Grid.SetRowSpan(_exitFullscreen, 3); root.Children.Add(_exitFullscreen);
        _exitFullscreen.Click += (_, _) => ToggleFullscreen();
        Content = root;
        string? initial = null;
        if (!preview && Settings.Load().SetupComplete)
        {
            var store = new MachineStore(_platformFactory().OriginalMachine);
            initial = store.DefaultId;
            MachineSessions.PreserveLegacyChatsFor(initial);
        }
        Open(initial);
    }

    private void Open(string? machineId)
    {
        if (IsClosing) return;
        if (machineId != null && _open.FirstOrDefault(t => t.View.CurrentMachine?.Id == machineId || t.Item.Tag as string == machineId) is { } existing)
        { _strip.SelectedItem = existing.Item; return; }
        var view = new PersonaBotView(_platformFactory(), _preview, machineId, machineTabs: !_preview);
        var label = new TextBlock { Text = machineId == null ? (_preview ? "Preview" : "Setup") : machineId,
            FontSize = 13, MaxWidth = 330, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        header.Children.Add(label);
        var item = new TabStripItem { Content = header, Tag = machineId };
        var tab = new Tab(view, item, label);
        var close = new Button { Content = "×", Padding = new Thickness(6, 0), Background = Brushes.Transparent };
        ToolTip.SetTip(close, "Save this tab's chats and shut down only this computer");
        close.Click += async (_, e) => { e.Handled = true; await CloseTabAsync(tab); };
        header.Children.Add(close);
        view.OpenMachineInTab = machine => Open(machine.Id);
        view.IsMachineTabOpen = id => _open.Any(t => t.View.CurrentMachine?.Id == id || t.Item.Tag as string == id);
        view.IsMachineRunning = id => _open.Any(t => t.View.CurrentMachine?.Id == id && t.View.HasRunningMachine);
        view.HasOtherRunningMachines = () => _open.Any(t => t != tab && t.View.HasRunningMachine);
        view.IsPersonaUsedInAnotherTab = id => _open.Any(t => t != tab && t.View.CurrentPersonaId == id && t.View.HasRunningMachine);
        view.MachineStateChanged += () => Dispatcher.UIThread.Post(UpdateLabels);
        _open.Add(tab); _items.Add(item); _strip.SelectedItem = item;
    }

    private void UpdateLabels()
    {
        foreach (var tab in _open)
        {
            if (tab.View.CurrentMachine is { } machine)
            {
                tab.Item.Tag = machine.Id;
                tab.Label.Text = $"{machine.Name} · {tab.View.MachineState}";
                ToolTip.SetTip(tab.Item, tab.Label.Text);
            }
        }
    }

    private void SelectTab()
    {
        foreach (var tab in _open) tab.View.SetDisplayActive(ReferenceEquals(_strip.SelectedItem, tab.Item));
        var selected = _open.FirstOrDefault(t => ReferenceEquals(t.Item, _strip.SelectedItem));
        _selected.Content = selected?.View;
        selected?.View.SetDesktopFullscreen(_fullscreen);
    }

    private void ShowMachines(Control anchor)
    {
        if (IsClosing || !Settings.Load().SetupComplete) { _notice.Text = "Finish setup before opening another computer."; return; }
        var platform = _platformFactory();
        var store = new MachineStore(platform.OriginalMachine);
        var menu = new ContextMenu();
        foreach (var machine in store.All)
        {
            var item = new MenuItem { Header = machine.Name, IsEnabled = platform.CannotRun(machine) == null };
            item.Click += (_, _) => { _notice.Text = ""; Open(machine.Id); };
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        foreach (var entry in MachineCatalog.Entries.Where(e => e.Offered && platform.CanInstall(e)))
        {
            var item = new MenuItem { Header = $"New {entry.Name} · {MachineCatalog.ArchitectureName(entry.Architecture)}" };
            item.Click += (_, _) =>
            {
                try { Open(store.Add(entry.Distribution, entry.Architecture).Id); _notice.Text = ""; }
                catch (Exception ex) { _notice.Text = ex.Message; }
            };
            menu.Items.Add(item);
        }
        menu.Open(anchor);
    }

    private async Task CloseTabAsync(Tab tab)
    {
        if (IsClosing || tab.View.IsClosing) return;
        try
        {
            tab.View.SetDesktopFullscreen(false);
            if (!await tab.View.ShutdownAsync()) return;
            _open.Remove(tab); _items.Remove(tab.Item);
            if (_items.Count > 0 && _strip.SelectedItem == null) _strip.SelectedIndex = 0;
            SelectTab();
        }
        catch (Exception ex) { _notice.Text = "This tab could not close: " + ex.Message; }
    }

    public void ToggleFullscreen()
    {
        _fullscreen = !_fullscreen;
        _toolbar.IsVisible = !_fullscreen;
        _notice.IsVisible = !_fullscreen;
        _exitFullscreen.IsVisible = _fullscreen;
        foreach (var tab in _open) tab.View.SetDesktopFullscreen(_fullscreen);
        FullscreenChanged?.Invoke(_fullscreen);
    }

    public void SelectNextTab(bool previous = false)
    {
        if (_items.Count > 0) _strip.SelectedIndex = (_strip.SelectedIndex + (previous ? _items.Count - 1 : 1)) % _items.Count;
    }

    public async Task<bool> ShutdownAsync()
    {
        if (IsClosing) return false;
        IsClosing = true;
        try
        {
            if (_fullscreen) ToggleFullscreen();
            foreach (var tab in _open.ToArray())
            {
                if (!tab.View.IsClosing && !await tab.View.ShutdownAsync()) { _strip.SelectedItem = tab.Item; return false; }
                _open.Remove(tab); _items.Remove(tab.Item);
            }
            ShutdownCompleted?.Invoke();
            return true;
        }
        catch (Exception ex) { _notice.Text = "A computer could not shut down: " + ex.Message; return false; }
        finally { IsClosing = false; SelectTab(); }
    }
}
