using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace PersonaBot;

/// <summary>
/// Independent computers, one tab each (xandroid): every tab is a whole <see cref="PersonaBotView"/> with its own
/// machine, chats and bot, and selecting a tab never stops another. The tabs share one settings object, so a
/// preference changed in one tab isn't undone when another saves. The tab bar is styled with UiKit like the
/// rest of the app: each tab shows its machine with a status dot (green running, amber starting, grey stopped).
/// </summary>
public sealed class VmWorkspace : UserControl
{
    private sealed record Tab(PersonaBotView View, TabStripItem Item, TextBlock Label, Border Dot);
    private readonly Func<IPersonaBotPlatform> _platformFactory;
    private readonly List<Tab> _open = [];
    private readonly ObservableCollection<TabStripItem> _items = [];
    private readonly TabStrip _strip = new();
    private readonly ContentControl _selected = new();
    private readonly Border _tabBar;
    private readonly ContentControl _ownSlot = new();
    private ContentControl? _tabBarHost;
    private readonly Button _exitFullscreen = new() { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, IsVisible = false, ZIndex = 100, Margin = new Thickness(10) };
    private readonly TextBlock _notice = new() { Margin = new Thickness(12, 4), Foreground = Brushes.Khaki, TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly bool _preview;
    private readonly Settings? _settings;
    private bool _fullscreen;
    public bool IsClosing { get; private set; }
    public event Action? ShutdownCompleted;
    public event Action<bool>? FullscreenChanged;

    public VmWorkspace(Func<IPersonaBotPlatform> platformFactory, bool preview = false)
    {
        _platformFactory = platformFactory ?? throw new ArgumentNullException(nameof(platformFactory));
        _preview = preview;
        Trace.WriteLine($"VmWorkspace enter: preview={preview}");
        try { _settings = preview ? null : Settings.Load(); }
        catch (Exception ex) { Trace.TraceWarning("VmWorkspace: settings could not be read: " + ex.Message); }
        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*") };
        // The tab bar lives in the open tab's own slot, under its header; until a tab has a workspace (setup), here.
        root.Children.Add(_ownSlot);

        var add = new Button { IsEnabled = !preview };
        UiKit.Look(add, UiIcons.Plus, "VM", iconOnly: false, tip: "Open another computer in its own tab, or make a new one");
        add.Click += (_, _) =>
        {
            Trace.WriteLine($"VmWorkspace: + VM clicked, {_open.Count} tabs open");
            ShowMachines(add);
        };
        var fullscreen = new Button();
        UiKit.Look(fullscreen, UiIcons.Fullscreen, "Fullscreen", iconOnly: false, tip: "Fill the screen with this computer (F11); the chat floats over it");
        fullscreen.Click += (_, _) =>
        {
            Trace.WriteLine("VmWorkspace: Fullscreen clicked");
            ToggleFullscreen();
        };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        actions.Children.Add(add); actions.Children.Add(fullscreen);
        var bar = new DockPanel();
        DockPanel.SetDock(actions, Dock.Right); bar.Children.Add(actions);
        _strip.ItemsSource = _items;
        _strip.SelectionChanged += (_, _) => SelectTab();
        bar.Children.Add(new ScrollViewer { Content = _strip, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled });
        _tabBar = UiKit.Bar(bar);
        _tabBar.Margin = new Thickness(18, 10, 18, 0);
        _tabBar.HorizontalAlignment = HorizontalAlignment.Stretch;
        UiKit.QuietButtons(_tabBar);
        // Tabs: quiet until hovered; the open one lit like the chat list's open chat.
        var r = _tabBar.Resources;
        r["TabItemHeaderBackgroundUnselected"] = Brushes.Transparent; r["TabItemHeaderBackgroundUnselectedPointerOver"] = new SolidColorBrush(Color.Parse(UiKit.Hover));
        r["TabItemHeaderBackgroundSelected"] = new SolidColorBrush(Color.Parse("#1F3358")); r["TabItemHeaderBackgroundSelectedPointerOver"] = new SolidColorBrush(Color.Parse("#26406B"));
        r["TabItemHeaderForegroundUnselected"] = new SolidColorBrush(Color.Parse(UiKit.Text)); r["TabItemHeaderForegroundSelected"] = Brushes.White;
        r["TabItemHeaderSelectedPipeFill"] = new SolidColorBrush(Color.Parse("#2DD4BF"));
        Grid.SetRow(_notice, 1); root.Children.Add(_notice);
        Grid.SetRow(_selected, 2); root.Children.Add(_selected);

        UiKit.Look(_exitFullscreen, UiIcons.ExitFullscreen, "Exit fullscreen", iconOnly: false, tip: "Back to the normal layout (F11)");
        var exitFrame = UiKit.Bar(_exitFullscreen);
        exitFrame.HorizontalAlignment = HorizontalAlignment.Left; exitFrame.VerticalAlignment = VerticalAlignment.Top;
        exitFrame.Margin = new Thickness(10); exitFrame.ZIndex = 100; UiKit.QuietButtons(exitFrame);
        exitFrame.Bind(IsVisibleProperty, _exitFullscreen.GetObservable(IsVisibleProperty));
        _exitFullscreen.Margin = new Thickness(0);
        Grid.SetRowSpan(exitFrame, 3); root.Children.Add(exitFrame);
        _exitFullscreen.Click += (_, _) =>
        {
            Trace.WriteLine("VmWorkspace: Exit fullscreen clicked");
            ToggleFullscreen();
        };
        Content = root;
        string? initial = null;
        if (!preview && _settings?.SetupComplete == true)
        {
            var store = new MachineStore(_platformFactory().OriginalMachine);
            initial = store.DefaultId;
            Trace.WriteLine($"VmWorkspace: default machine {initial}, {store.All.Count()} machines known");
            MachineSessions.PreserveLegacyChatsFor(initial);
        }
        Open(initial);
        Trace.WriteLine($"VmWorkspace exit: first tab {initial ?? "(setup)"}");
    }

    private void ShowNotice(string text)
    {
        if (!string.IsNullOrEmpty(text)) Trace.WriteLine($"VmWorkspace.ShowNotice: {text}");
        _notice.Text = text;
        _notice.IsVisible = !string.IsNullOrEmpty(text) && !_fullscreen;
    }

    private void Open(string? machineId)
    {
        if (IsClosing)
        {
            Trace.WriteLine($"VmWorkspace.Open: closing, {machineId ?? "(setup)"} not opened");
            return;
        }
        if (machineId != null && _open.FirstOrDefault(t => t.View.CurrentMachine?.Id == machineId || t.Item.Tag as string == machineId) is { } existing)
        {
            Trace.WriteLine($"VmWorkspace.Open: {machineId} already has a tab, selecting it");
            _strip.SelectedItem = existing.Item;
            return;
        }
        Trace.WriteLine($"VmWorkspace.Open enter: {machineId ?? "(setup)"}, {_open.Count} tabs open");
        var view = new PersonaBotView(_platformFactory(), _preview, machineId, machineTabs: !_preview, sharedSettings: _settings);
        var dot = new Border { Width = 8, Height = 8, CornerRadius = new CornerRadius(4), Background = new SolidColorBrush(Color.Parse("#76839D")), VerticalAlignment = VerticalAlignment.Center };
        var label = new TextBlock
        {
            Text = machineId == null ? (_preview ? "Preview" : "Setup") : machineId, FontSize = 13, MaxWidth = 300,
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center
        };
        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        header.Children.Add(dot);
        header.Children.Add(label);
        var item = new TabStripItem { Content = header, Tag = machineId, Padding = new Thickness(12, 6, 6, 6), MinHeight = 34 };
        var tab = new Tab(view, item, label, dot);
        var close = new Button { Padding = new Thickness(5), MinHeight = 0, VerticalAlignment = VerticalAlignment.Center };
        UiKit.Look(close, UiIcons.Close, "Close", iconOnly: true, UiKit.Muted, tip: "Save this tab's chats and shut down only this computer");
        close.Padding = new Thickness(5); close.MinHeight = 0;
        close.Click += async (_, e) => { e.Handled = true; Trace.WriteLine($"VmWorkspace: close clicked on the {tab.View.CurrentMachine?.Id ?? machineId ?? "(setup)"} tab"); await CloseTabAsync(tab); };
        header.Children.Add(close);
        view.OpenMachineInTab = machine => Open(machine.Id);
        view.IsMachineTabOpen = id => _open.Any(t => t.View.CurrentMachine?.Id == id || t.Item.Tag as string == id);
        view.IsMachineRunning = id => _open.Any(t => t.View.CurrentMachine?.Id == id && t.View.HasRunningMachine);
        view.HasOtherRunningMachines = () => _open.Any(t => t != tab && t.View.HasRunningMachine);
        view.IsPersonaUsedInAnotherTab = id => _open.Any(t => t != tab && t.View.CurrentPersonaId == id && t.View.HasRunningMachine);
        view.MachineStateChanged += () => Dispatcher.UIThread.Post(UpdateLabels);
        view.WorkspaceShown += () => Dispatcher.UIThread.Post(PlaceTabBar);
        _open.Add(tab); _items.Add(item); _strip.SelectedItem = item;
        Trace.WriteLine($"VmWorkspace.Open exit: {machineId ?? "(setup)"} open, {_open.Count} tabs");
    }

    private void UpdateLabels()
    {
        foreach (var tab in _open)
        {
            if (tab.View.CurrentMachine is not { } machine) continue;
            tab.Item.Tag = machine.Id;
            var state = tab.View.MachineState;
            tab.Label.Text = machine.Name;
            tab.Dot.Background = new SolidColorBrush(Color.Parse(state switch { "Running" => "#34D399", "Starting" or "Closing" => "#FBBF24", _ => "#76839D" }));
            ToolTip.SetTip(tab.Item, $"{machine.Name} · {state}");
        }
    }

    /// <summary>The settings every tab shares (null in preview): the window reads and saves the mascot companion's switch here.</summary>
    public Settings? SharedSettings => _settings;

    /// <summary>The open tab's view (its persona is the one the mascot dresses as), or null before any.</summary>
    public PersonaBotView? ActiveView => _open.FirstOrDefault(t => ReferenceEquals(t.Item, _strip.SelectedItem))?.View;

    private void SelectTab()
    {
        foreach (var tab in _open) tab.View.SetDisplayActive(ReferenceEquals(_strip.SelectedItem, tab.Item));
        var selected = _open.FirstOrDefault(t => ReferenceEquals(t.Item, _strip.SelectedItem));
        Trace.WriteLine($"VmWorkspace.SelectTab: {(selected == null ? "no tab" : selected.View.CurrentMachine?.Id ?? selected.Item.Tag as string ?? "(setup)")} selected of {_open.Count}, fullscreen={_fullscreen}");
        _selected.Content = selected?.View;
        selected?.View.SetDesktopFullscreen(_fullscreen);
        PlaceTabBar();
    }

    /// <summary>Moves the one tab bar into the open tab's slot (under its header), or the workspace's own row before it has one.</summary>
    private void PlaceTabBar()
    {
        var selected = _open.FirstOrDefault(t => ReferenceEquals(t.Item, _strip.SelectedItem))?.View;
        var host = selected is { HasWorkspace: true } ? selected.TabBarSlot : _ownSlot;
        ShowTabBar(host);
        if (ReferenceEquals(host, _tabBarHost) && ReferenceEquals(host.Content, _tabBar)) return;
        try
        {
            // Release it from where it is now: that may be a closed tab (no longer in _open) or one off screen,
            // whose presenter would otherwise keep the bar as its visual child until it is shown again.
            if (_tabBarHost != null)
            {
                _tabBarHost.Content = null;
                _tabBarHost.Presenter?.UpdateChild();
            }
            // Under a header the bar lines up with the workspace's own margins; on its own it keeps the page margin.
            _tabBar.Margin = ReferenceEquals(host, _ownSlot) ? new Thickness(18, 10, 18, 0) : new Thickness(0, 0, 0, 12);
            host.Content = _tabBar;
            _tabBarHost = host;
            Trace.WriteLine($"VmWorkspace.PlaceTabBar: in {(ReferenceEquals(host, _ownSlot) ? "the workspace" : "the open tab")}");
        }
        catch (InvalidOperationException ex)
        {
            // Never let moving the tab bar stop a tab closing or the app shutting down.
            Trace.WriteLine($"VmWorkspace.PlaceTabBar: {ex.Message}");
        }
    }

    /// <summary>
    /// The bar shows unless the desktop is fullscreen, or setup isn't finished: onboarding has no machines to tab
    /// between, add or show fullscreen, so its "Setup" tab, "+ VM" and "Fullscreen" are only clutter. It appears with
    /// the first machine's workspace (which moves it into that tab).
    /// </summary>
    private void ShowTabBar(ContentControl host)
    {
        var onboarding = _settings is { SetupComplete: false } && ReferenceEquals(host, _ownSlot);
        var show = !_fullscreen && !onboarding;
        if (_tabBar.IsVisible == show) return;
        _tabBar.IsVisible = show;
        Trace.WriteLine($"VmWorkspace.ShowTabBar: {(show ? "shown" : onboarding ? "hidden during setup" : "hidden in fullscreen")}");
    }

    private void ShowMachines(Control anchor)
    {
        if (IsClosing || _settings?.SetupComplete != true)
        {
            Trace.WriteLine($"VmWorkspace.ShowMachines: not offered (closing={IsClosing}, setup complete={_settings?.SetupComplete == true})");
            ShowNotice("Finish setup before opening another computer.");
            return;
        }
        var platform = _platformFactory();
        var store = new MachineStore(platform.OriginalMachine);
        Trace.WriteLine($"VmWorkspace.ShowMachines enter: {store.All.Count()} machines");
        var menu = new ContextMenu();
        foreach (var machine in store.All)
        {
            var chosen = machine;
            menu.Items.Add(UiKit.MenuEntry(machine.Name, UiIcons.Machine, () => { ShowNotice(""); Open(chosen.Id); }, enabled: platform.CannotRun(machine) == null));
        }
        menu.Items.Add(new Separator());
        foreach (var entry in MachineCatalog.Entries.Where(e => e.Offered && platform.CanInstall(e)))
        {
            var picked = entry;
            menu.Items.Add(UiKit.MenuEntry($"New {entry.Name} · {MachineCatalog.ArchitectureName(entry.Architecture)}", UiIcons.Plus, () =>
            {
                Trace.WriteLine($"VmWorkspace.ShowMachines: new {picked.Distribution} {picked.Architecture} chosen");
                try { Open(store.Add(picked.Distribution, picked.Architecture).Id); ShowNotice(""); }
                catch (Exception ex) { Trace.TraceWarning($"VmWorkspace.ShowMachines: the new machine could not be added: {ex.Message}"); ShowNotice(ex.Message); }
            }));
        }
        menu.Open(anchor);
        Trace.WriteLine($"VmWorkspace.ShowMachines exit: {menu.Items.Count} menu items");
    }

    private async Task CloseTabAsync(Tab tab)
    {
        if (IsClosing || tab.View.IsClosing)
        {
            Trace.WriteLine($"VmWorkspace.CloseTabAsync: already closing (workspace={IsClosing}, tab={tab.View.IsClosing})");
            return;
        }
        Trace.WriteLine($"VmWorkspace.CloseTabAsync enter: {tab.View.CurrentMachine?.Id ?? "(setup)"}");
        try
        {
            tab.View.SetDesktopFullscreen(false);
            if (!await tab.View.ShutdownAsync())
            {
                Trace.WriteLine("VmWorkspace.CloseTabAsync exit: the tab stayed open (its shutdown was refused)");
                return;
            }
            _open.Remove(tab); _items.Remove(tab.Item);
            if (_items.Count > 0 && _strip.SelectedItem == null) _strip.SelectedIndex = 0;
            SelectTab();
            Trace.WriteLine($"VmWorkspace.CloseTabAsync exit: closed, {_open.Count} tabs left");
        }
        catch (Exception ex) { Trace.TraceError($"VmWorkspace.CloseTabAsync: the tab could not close: {ex}"); ShowNotice("This tab could not close: " + ex.Message); }
    }

    public void ToggleFullscreen()
    {
        _fullscreen = !_fullscreen;
        Trace.WriteLine($"VmWorkspace.ToggleFullscreen: {_fullscreen}");
        ShowTabBar(_tabBarHost ?? _ownSlot);
        _notice.IsVisible = !_fullscreen && !string.IsNullOrEmpty(_notice.Text);
        _exitFullscreen.IsVisible = _fullscreen;
        foreach (var tab in _open) tab.View.SetDesktopFullscreen(_fullscreen);
        FullscreenChanged?.Invoke(_fullscreen);
    }

    public void SelectNextTab(bool previous = false)
    {
        Trace.WriteLine($"VmWorkspace.SelectNextTab: previous={previous}, from {_strip.SelectedIndex} of {_items.Count}");
        if (_items.Count > 0) _strip.SelectedIndex = (_strip.SelectedIndex + (previous ? _items.Count - 1 : 1)) % _items.Count;
    }

    public async Task<bool> ShutdownAsync()
    {
        if (IsClosing)
        {
            Trace.WriteLine("VmWorkspace.ShutdownAsync: already closing");
            return false;
        }
        Trace.WriteLine($"VmWorkspace.ShutdownAsync enter: {_open.Count} tabs, fullscreen={_fullscreen}");
        IsClosing = true;
        try
        {
            if (_fullscreen) ToggleFullscreen();
            foreach (var tab in _open.ToArray())
            {
                Trace.WriteLine($"VmWorkspace.ShutdownAsync: shutting down {tab.View.CurrentMachine?.Id ?? "(setup)"}, already closing={tab.View.IsClosing}");
                if (!tab.View.IsClosing && !await tab.View.ShutdownAsync())
                {
                    Trace.WriteLine($"VmWorkspace.ShutdownAsync exit: {tab.View.CurrentMachine?.Id ?? "(setup)"} refused to shut down, staying open");
                    _strip.SelectedItem = tab.Item;
                    return false;
                }
                _open.Remove(tab); _items.Remove(tab.Item);
            }
            Trace.WriteLine("VmWorkspace.ShutdownAsync exit: every tab shut down");
            ShutdownCompleted?.Invoke();
            return true;
        }
        catch (Exception ex) { Trace.TraceError($"VmWorkspace.ShutdownAsync: a computer could not shut down: {ex}"); ShowNotice("A computer could not shut down: " + ex.Message); return false; }
        finally { IsClosing = false; SelectTab(); }
    }
}
