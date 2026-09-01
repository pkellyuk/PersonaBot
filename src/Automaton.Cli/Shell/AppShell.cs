using System;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Automaton.Cli.Pages;
using Automaton.Cli.Shell.Navigation;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Terminal.Gui;
using TAttribute = Terminal.Gui.Attribute;
using TuiApplication = Terminal.Gui.Application;

namespace Automaton.Cli.Shell;

/// <summary>
/// The CLI shell (spec §3.1/§3.6). Owns the top-level layout — tree pane on the
/// left, <see cref="ContentHost"/> (active page) on the right, <see cref="StatusBar"/>
/// at the bottom — plus the persistent tree, the help overlay and the global key
/// routing. Page-level concerns (transcript, composer, queue, ...) live in the
/// <see cref="ChatPage"/> hosted by the content host.
/// </summary>
internal sealed class AppShell : IDisposable
{
    private const int TreePaneMinWidth = 20;
    private const int TreePaneMaxWidth = 48;
    private const int TreePaneDefaultWidth = 28;
    private const int TreeRefreshIntervalMs = 5000;
    private const int NarrowTerminalWidthThreshold = 60;
    private static bool _tuiInitialized;

    private Toplevel? _top;
    private TreePane? _treePane;
    private ContentHost? _contentHost;
    private StatusBar? _statusBar;
    private Dialog? _helpDialog;
    private Timer? _treeRefreshTimer;
    private RemoteTreeCache? _remoteTreeCache;
    private RemoteSessionService? _eventRemoteSessions;
    private DeviceTopologyService? _eventTopology;
    private ShellNavigator? _navigator;
    private bool _treeVisible = true;
    private bool _treeAutoHidden;
    private int _treePaneWidth = TreePaneDefaultWidth;
    private bool _disposed;
    private bool _initialized;
    private Exception? _backgroundException;
    private Func<ProjectsTreeSelection, Task>? _projectsTreeHandler;
    private string? _themeName;

    /// <summary>The chat page hosted by the shell (the default page).</summary>
    public ChatPage Chat { get; }

    /// <summary>Inbox page (alerts from calendar watches / background checks).</summary>
    public InboxPage Inbox { get; }

    /// <summary>Goals page (per-project goals stored via set_goals).</summary>
    public GoalsPage Goals { get; }

    /// <summary>Calendar page (pending tasks and watches).</summary>
    public CalendarPage Calendar { get; }

    /// <summary>Models page (provider/model overview and active selection).</summary>
    public ModelsPage Models { get; }

    /// <summary>Devices page (discovered/connected peers).</summary>
    public DevicePage Devices { get; }

    /// <summary>Settings page (read-only config summary).</summary>
    public SettingsPage Settings { get; }

    /// <summary>Providers page (hosts the provider form — the last modal is gone).</summary>
    public ProviderPage Provider { get; }

    /// <summary>Raised after the user resizes the tree pane (so the app can persist it).</summary>
    public event Action<int>? TreePaneWidthChanged;

    public AppShell()
    {
        Chat = new ChatPage();
        Inbox = new InboxPage();
        Goals = new GoalsPage();
        Calendar = new CalendarPage();
        Models = new ModelsPage();
        Devices = new DevicePage();
        Settings = new SettingsPage();
        Provider = new ProviderPage();
    }

    /// <summary>
    /// Wires the page data sources (called by the app once services resolve)
    /// and refreshes every page so content is ready when first shown.
    /// </summary>
    public void AttachPageServices(
        InboxService inbox,
        CalendarService calendar,
        DeviceTopologyService topology,
        Core.Services.ConnectionRuntimeStatusService runtimeStatus)
    {
        Inbox.Service = inbox;
        Calendar.Service = calendar;
        Devices.Topology = topology;
        Devices.RuntimeStatus = runtimeStatus;
        Inbox.Refresh();
        Goals.Refresh();
        Calendar.Refresh();
        Devices.Refresh();

        // The tree's Inbox leaf carries an unread-count badge; attach the service
        // so the periodic refresh keeps it current (marshaled onto the UI thread,
        // this method runs on the conversation-loop worker).
        TuiApplication.MainLoop?.Invoke(() => _treePane?.AttachInbox(inbox));
    }

    /// <summary>
    /// Subscribes the shell to topology/session change events so the tree and the
    /// Devices page update immediately (not just on the 5 s tick). Handlers fire
    /// on socket threads and are marshaled onto the TUI main loop.
    /// </summary>
    public void AttachRemoteEvents(
        Core.Services.RemoteSessionService? remoteSessions,
        Core.Services.DeviceTopologyService? topology)
    {
        if (_eventRemoteSessions != null)
        {
            _eventRemoteSessions.SessionsChanged -= OnRemoteSessionsChanged;
        }

        if (_eventTopology != null)
        {
            _eventTopology.TopologyChanged -= OnRemoteTopologyChanged;
        }

        _eventRemoteSessions = remoteSessions;
        _eventTopology = topology;

        if (remoteSessions != null)
        {
            remoteSessions.SessionsChanged += OnRemoteSessionsChanged;
        }

        if (topology != null)
        {
            topology.TopologyChanged += OnRemoteTopologyChanged;
        }
    }

    private void OnRemoteSessionsChanged(object? sender, EventArgs e)
    {
        RunOnUiThread(() => RefreshRemoteUiUnsafe());
    }

    private void OnRemoteTopologyChanged(object? sender, EventArgs e)
    {
        RunOnUiThread(() => RefreshRemoteUiUnsafe());
    }

    private void RefreshRemoteUiUnsafe()
    {
        try
        {
            _treePane?.Refresh();
            Devices.Refresh();
            _top?.SetNeedsDisplay();
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[TREE] event-driven refresh failed: {ex.Message}");
        }
    }

    /// <summary>Navigates the content host to the page registered under <paramref name="pageId"/>.</summary>
    public void Navigate(string pageId)
    {
        if (_navigator == null || _contentHost == null)
        {
            return;
        }

        RunOnUiThread(() =>
        {
            try
            {
                var page = _navigator.Navigate(pageId);
                _contentHost.Show(page);
                _top?.SetNeedsDisplay();
            }
            catch (InvalidOperationException ex)
            {
                Chat.AddErrorMessage($"Unknown page '{pageId}': {ex.Message}");
            }
        });
    }

    /// <summary>Initializes the TUI, builds the shell layout and runs the main loop.</summary>
    public async Task RunAsync(Func<Task> appLoop)
    {
        if (_initialized)
        {
            throw new InvalidOperationException("The Automaton shell is already running.");
        }

        InitializeUi();
        _initialized = true;

        var workerTask = Task.Run(async () =>
        {
            try
            {
                await appLoop();
            }
            catch (Exception ex)
            {
                _backgroundException = ex;
                Chat.AddErrorMessage(ex.Message);
            }
            finally
            {
                RequestStop();
            }
        });

        try
        {
            TuiApplication.Run();
        }
        finally
        {
            Chat.SignalInputLoopEnd();
            await workerTask;

            try
            {
                TuiApplication.Shutdown();
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError("Exception in RunAsync(): " + ex.Message + ex.InnerException + ex.StackTrace);
            }
        }

        if (_backgroundException != null)
        {
            ExceptionDispatchInfo.Capture(_backgroundException).Throw();
        }
    }

    /// <summary>Stops the TUI main loop and wakes the page's input loop.</summary>
    public void RequestStop()
    {
        if (_disposed || !_initialized)
        {
            return;
        }

        Chat.SignalInputLoopEnd();
        RunOnUiThread(() => TuiApplication.RequestStop());
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _treeRefreshTimer?.Dispose();
        _treeRefreshTimer = null;

        if (_eventRemoteSessions != null)
        {
            _eventRemoteSessions.SessionsChanged -= OnRemoteSessionsChanged;
            _eventRemoteSessions = null;
        }

        if (_eventTopology != null)
        {
            _eventTopology.TopologyChanged -= OnRemoteTopologyChanged;
            _eventTopology = null;
        }

        if (_remoteTreeCache != null)
        {
            _remoteTreeCache.Changed -= OnRemoteTreeCacheChanged;
            _remoteTreeCache.Dispose();
            _remoteTreeCache = null;
        }

        _disposed = true;
        Chat.Dispose();
        GC.SuppressFinalize(this);
    }

    internal void InitializeUi()
    {
        if (!_tuiInitialized)
        {
            // Use the NetDriver on all platforms for better terminal compatibility
            // Curses driver on Linux can cause terminal corruption issues
            TuiApplication.UseSystemConsole = true;
            TuiApplication.Init();
            _tuiInitialized = true;
        }

        ApplyTheme();

        _top = TuiApplication.Top;
        _top.KeyPress += OnTopLevelKeyPress;

        _statusBar = new StatusBar
        {
            X = 0,
            Y = Pos.AnchorEnd(1),
            Width = Dim.Fill(),
            Height = 1
        };
        _statusBar.PermissionToggleRequested += () => Chat.HandleShellCommand(ShellCommand.TogglePermissionMode);
        _statusBar.AutomationToggleRequested += () => Chat.HandleShellCommand(ShellCommand.ToggleAutomationMode);

        _contentHost = new ContentHost
        {
            X = _treePaneWidth,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(1),
            CanFocus = false
        };

        _treePane = new TreePane
        {
            X = 0,
            Y = 0,
            Width = Dim.Sized(_treePaneWidth),
            Height = Dim.Fill(1),
            CanFocus = true
        };
        _treePane.NodeActivated += OnProjectsTreeActivated;

        _helpDialog = CreateHelpDialog();

        _navigator = new ShellNavigator();
        _navigator.Register(Chat);
        _navigator.Register(Inbox);
        _navigator.Register(Goals);
        _navigator.Register(Calendar);
        _navigator.Register(Models);
        _navigator.Register(Devices);
        _navigator.Register(Settings);
        _navigator.Register(Provider);

        Chat.InitializeUi();
        _contentHost.Show(_navigator.Navigate("chat"));

        Chat.StatusChanged += status => RunOnUiThread(() =>
        {
            _statusBar?.SetStatus(status);
            _statusBar?.SetModes(Chat.FullPermissionMode, Chat.AutomationEnabled);
        });
        Chat.FocusTreeRequested += FocusTreePane;
        Settings.CloseRequested += () => Navigate("chat");
        Provider.CloseRequested += () => Navigate("chat");
        Inbox.CloseRequested += () => Navigate("chat");
        Goals.CloseRequested += () => Navigate("chat");
        Calendar.CloseRequested += () => Navigate("chat");
        Models.CloseRequested += () => Navigate("chat");
        Devices.CloseRequested += () => Navigate("chat");
        Models.ConfigureRequested += () => Navigate("providers");

        _top.Add(_statusBar, _treePane, _contentHost, _helpDialog);

        _treeRefreshTimer = new Timer(OnTreeRefreshTick, null, TreeRefreshIntervalMs, TreeRefreshIntervalMs);
        CheckNarrowTerminal();
        _initialized = true;
    }

    /// <summary>
    /// Registers the handler invoked when the user connects to a device from the
    /// Devices page (press 'c' on a row). The handler receives the device id and
    /// display name; the app switches the chat to that remote session.
    /// </summary>
    public void SetDevicesConnectHandler(Action<string, string?> handler)
    {
        Devices.ConnectRequested += (deviceId, deviceName) =>
        {
            AutomatonDebug.Log($"[DEVICES] connect requested: {deviceId}");
            handler?.Invoke(deviceId, deviceName);
        };
    }

    /// <summary>Focuses the persistent tree pane (used by the Projects button and /projects).</summary>
    public void FocusTreePane()
    {
        RunOnUiThread(() =>
        {
            if (_treePane == null)
            {
                return;
            }

            if (!_treeVisible)
            {
                _treeVisible = true;
                ApplyTreeVisibilityUnsafe();
            }

            _treePane.FocusTree();
            _top?.SetNeedsDisplay();
        });
    }

    /// <summary>Focuses the active page's content.</summary>
    private void FocusContent()
    {
        RunOnUiThread(() =>
        {
            _contentHost?.Current?.FocusContent();
            _top?.SetNeedsDisplay();
        });
    }

    /// <summary>Cycles focus between the tree pane and the content area (Tab / F6).</summary>
    private void CycleFocus()
    {
        RunOnUiThread(() =>
        {
            if (_treePane == null)
            {
                return;
            }

            if (_treePane.IsFocused())
            {
                FocusContent();
            }
            else
            {
                FocusTreePane();
            }

            _top?.SetNeedsDisplay();
        });
    }

    /// <summary>Toggles the persistent tree pane visibility (t key, spec §3.1 narrow terminals).</summary>
    private void ToggleTreeVisibility()
    {
        RunOnUiThread(() =>
        {
            _treeAutoHidden = false; // the user is in control from here on
            _treeVisible = !_treeVisible;
            ApplyTreeVisibilityUnsafe();
            _top?.SetNeedsDisplay();
        });
    }

    /// <summary>
    /// Narrow-terminal behaviour (spec §3.1): when the terminal is too narrow to
    /// show both the tree and usable content, auto-hide the tree; restore it once
    /// the terminal is wide again — unless the user has explicitly toggled.
    /// Checked on the periodic tree-refresh tick (gui.cs v1 has no resize event).
    /// </summary>
    private void CheckNarrowTerminal()
    {
        var width = _top?.Frame.Width ?? 0;
        if (width <= 0 || _treePane == null)
        {
            return;
        }

        var narrow = width < NarrowTerminalWidthThreshold;
        if (narrow && _treeVisible && !_treeAutoHidden)
        {
            _treeAutoHidden = true;
            _treeVisible = false;
            ApplyTreeVisibilityUnsafe();
            _top?.SetNeedsDisplay();
        }
        else if (!narrow && !_treeVisible && _treeAutoHidden)
        {
            _treeAutoHidden = false;
            _treeVisible = true;
            ApplyTreeVisibilityUnsafe();
            _top?.SetNeedsDisplay();
        }
    }

    private void ApplyTreeVisibilityUnsafe()
    {
        if (_treePane == null || _contentHost == null)
        {
            return;
        }

        _treePane.Visible = _treeVisible;
        // When the tree is hidden, the content host takes the full width.
        _contentHost.X = _treeVisible ? _treePaneWidth : 0;
    }

    /// <summary>
    /// Sets the persistent tree pane width (clamped to 20-48) and re-lays out.
    /// Used to restore the saved width at startup.
    /// </summary>
    public void SetTreePaneWidth(int width)
    {
        _treePaneWidth = Math.Clamp(width, TreePaneMinWidth, TreePaneMaxWidth);
        RunOnUiThread(ApplyTreePaneLayout);
    }

    private void AdjustTreePaneWidth(int delta)
    {
        var next = Math.Clamp(_treePaneWidth + delta, TreePaneMinWidth, TreePaneMaxWidth);
        if (next == _treePaneWidth)
        {
            return;
        }

        _treePaneWidth = next;
        ApplyTreePaneLayout();
        TreePaneWidthChanged?.Invoke(next);
    }

    private void ApplyTreePaneLayout()
    {
        if (_treePane != null)
        {
            _treePane.Width = Dim.Sized(_treePaneWidth);
        }
        if (_contentHost != null)
        {
            _contentHost.X = _treeVisible ? _treePaneWidth : 0;
        }
        _top?.SetNeedsDisplay();
    }

    private void ToggleHelpDialog()
    {
        RunOnUiThread(() =>
        {
            if (_helpDialog == null)
            {
                return;
            }

            _helpDialog.Visible = !_helpDialog.Visible;
            if (_helpDialog.Visible)
            {
                _top?.BringSubviewToFront(_helpDialog);
                _helpDialog.SetFocus();
            }
            else
            {
                FocusContent();
            }

            _top?.SetNeedsDisplay();
        });
    }

    private static Dialog CreateHelpDialog()
    {
        var helpText = string.Join(Environment.NewLine,
            "Automaton CLI — keybindings",
            "",
            "Tree pane:",
            "  ↑/↓            move selection",
            "  ←/→ or +/-     collapse / expand",
            "  Enter          open node (thread, device, page)",
            "  r              refresh tree",
            "  n              new thread under project",
            "",
            "Global:",
            "  Tab / F6       cycle focus (tree ↔ content)",
            "  t              toggle tree visibility",
            "  - / +          narrow / widen tree pane (20-48)",
            "  m              switch model (provider — model)",
            "  e              cycle reasoning effort (low→medium→high→xhigh→off)",
            "  p              toggle permission (ask / full)",
            "  a              toggle automation (start / stop)",
            "  ?              this help",
            "  Ctrl+Q         quit",
            "  Alt+1..7       pages: chat, inbox, goals, calendar, models, devices, settings",
            "  Esc            cancel current model run / dismiss",
            "",
            "Workspace pages:",
            "  Esc            back to chat   r refresh",
            "  Inbox:   m mark read   a archive",
            "  Goals:   c complete   x cancel   d delete   n new goal",
            "  Calendar:c complete   x cancel",
            "  Models:  s set active c configure provider",
            "  Devices: c connect to the selected device",
            "",
            "Content pane (existing keys unchanged):",
            "  PgUp/PgDn      scroll transcript",
            "  Ctrl+C/A/V/X   clipboard",
            "  F4             dismiss code preview",
            "  F9             toggle code preview",
            "",
            "Slash commands: /clear /compact /showcontext /settings",
            "  /connection /devices /session /projects /quit");

        var dialog = new Dialog("Help", 72, 20)
        {
            ColorScheme = Colors.Dialog,
            CanFocus = true,
            Modal = false,
            Visible = false
        };

        var label = new Label(helpText)
        {
            X = 1,
            Y = 1,
            Width = Dim.Fill(1),
            Height = Dim.Fill(1),
            ColorScheme = Colors.Dialog
        };
        dialog.Add(label);
        dialog.KeyPress += args =>
        {
            if (args.KeyEvent.Key == Key.Esc || args.KeyEvent.Key == Key.Q)
            {
                args.Handled = true;
                dialog.Visible = false;
                dialog.SuperView?.SetNeedsDisplay();
            }
        };
        return dialog;
    }

    /// <summary>
    /// Handles activation of a node in the persistent tree pane. Runs the
    /// registered handler off the UI thread so the switch cannot deadlock the
    /// main loop.
    /// </summary>
    private void OnProjectsTreeActivated(ProjectsTreeSelection selection)
    {
        AutomatonDebug.Log("[TREE] OnProjectsTreeActivated: entry");

        if (selection == null)
        {
            AutomatonDebug.LogError("[TREE] OnProjectsTreeActivated: selection is null, discarding");
            return;
        }

        // Workspace pages are shell navigation, not conversation switches. Keep
        // this on the shell path so an active/busy chat or switch gate cannot block
        // opening Devices -> Overview / Connect (or any other workspace page).
        if (selection.IsTopLevel && !string.IsNullOrWhiteSpace(selection.TopLevelAction))
        {
            Navigate(selection.TopLevelAction);
            AutomatonDebug.Log($"[TREE] OnProjectsTreeActivated: opened page {selection.TopLevelAction}");
            return;
        }

        if (_projectsTreeHandler == null)
        {
            AutomatonDebug.Log("[TREE] OnProjectsTreeActivated: no handler registered, discarding activation");
            return;
        }

        AutomatonDebug.Log($"[TREE] OnProjectsTreeActivated: project={selection.ProjectId}, thread={selection.ThreadId}, device={selection.RemoteDeviceId}, newThread={selection.IsCreateNewThread}, topLevel={selection.TopLevelAction}");

        var handler = _projectsTreeHandler;
        _ = Task.Run(async () =>
        {
            try
            {
                await handler(selection);
                AutomatonDebug.Log("[TREE] OnProjectsTreeActivated: handler completed");
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"[TREE] OnProjectsTreeActivated: handler failed: {ex.Message}");
            }
        });

        AutomatonDebug.Log("[TREE] OnProjectsTreeActivated: exit");
    }

    /// <summary>
    /// Periodic tree refresh so newly created threads and device
    /// connect/disconnect events show up without a manual refresh.
    /// </summary>
    private void OnTreeRefreshTick(object? state)
    {
        if (_treePane == null)
        {
            return;
        }

        if (_disposed || !_initialized)
        {
            AutomatonDebug.Log("[TREE] OnTreeRefreshTick: console disposed or not initialized, skipping refresh");
            return;
        }

        TuiApplication.MainLoop.Invoke(() =>
        {
            try
            {
                // Ask every connected peer for tree deltas first, so the rebuild
                // below renders their latest chats (mirrors the desktop's polling).
                _remoteTreeCache?.PollConnectedDevices();
                _treePane.Refresh();
                CheckNarrowTerminal();
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"[TREE] OnTreeRefreshTick: refresh failed: {ex.Message}");
            }
        });
    }

    /// <summary>
    /// Registers the handler invoked when a node is activated in the persistent
    /// left-hand tree pane (thread, remote device, or "+ New Thread").
    /// </summary>
    public void SetProjectsTreeHandler(Func<ProjectsTreeSelection, Task> handler)
    {
        AutomatonDebug.Log("[TREE] SetProjectsTreeHandler: entry");

        if (handler == null)
        {
            AutomatonDebug.LogError("[TREE] SetProjectsTreeHandler: handler is null, ignoring");
            return;
        }

        _projectsTreeHandler = handler;
        AutomatonDebug.Log("[TREE] SetProjectsTreeHandler: exit, handler registered");
    }

    /// <summary>
    /// Supplies the tree pane with the remote/topology services it needs to show
    /// remote sessions and discovered devices, then performs an initial refresh.
    /// </summary>
    public void AttachTreeServices(
        Core.Services.RemoteSessionService? remoteSessionService,
        Core.Services.DeviceTopologyService? deviceTopologyService)
    {
        AutomatonDebug.Log($"[TREE] AttachTreeServices: entry, remoteSessions={remoteSessionService != null}, topology={deviceTopologyService != null}");

        if (_treePane == null)
        {
            AutomatonDebug.Log("[TREE] AttachTreeServices: tree pane not built yet, nothing to attach");
            return;
        }

        // Own the remote tree cache here: it feeds the peer's chat threads into the
        // tree and must live as long as the shell. Event handlers fire on socket
        // threads, so the Changed handler marshals the refresh onto the main loop.
        _remoteTreeCache?.Dispose();
        _remoteTreeCache = new RemoteTreeCache(remoteSessionService, deviceTopologyService);
        _remoteTreeCache.Changed += OnRemoteTreeCacheChanged;

        TuiApplication.MainLoop.Invoke(() =>
        {
            try
            {
                _treePane.AttachData(remoteSessionService, deviceTopologyService, _remoteTreeCache);
                _remoteTreeCache?.PollConnectedDevices();
                AutomatonDebug.Log("[TREE] AttachTreeServices: tree data attached and refreshed");
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"[TREE] AttachTreeServices: refresh failed: {ex.Message}");
            }
        });

        AutomatonDebug.Log("[TREE] AttachTreeServices: exit");
    }

    private void OnRemoteTreeCacheChanged()
    {
        RunOnUiThread(() => RefreshRemoteUiUnsafe());
    }

    /// <summary>Top-level key routing: page dialogs first, then shell global keys, then page fallbacks.</summary>
    private void OnTopLevelKeyPress(View.KeyEventEventArgs args)
    {
        var page = _contentHost?.Current;

        if (page != null && page.HandleDialogKeys(args))
        {
            return;
        }

        // Global shell keys (keyboard-first navigation, spec §3.2).
        if (args.KeyEvent.IsCtrl && (args.KeyEvent.Key & Key.Q) == Key.Q)
        {
            args.Handled = true;
            Chat.AddSystemMessage("Quitting...");
            RequestStop();
            return;
        }

        if (KeyUtils.MatchesSpecialKey(args.KeyEvent, Key.Tab) || KeyUtils.MatchesSpecialKey(args.KeyEvent, Key.F6))
        {
            args.Handled = true;
            CycleFocus();
            return;
        }

        if (KeyUtils.MatchesSpecialKey(args.KeyEvent, Key.t) || KeyUtils.MatchesSpecialKey(args.KeyEvent, Key.T))
        {
            args.Handled = true;
            ToggleTreeVisibility();
            return;
        }

        if (KeyUtils.MatchesSpecialKey(args.KeyEvent, Key.m) || KeyUtils.MatchesSpecialKey(args.KeyEvent, Key.M))
        {
            args.Handled = true;
            page?.HandleShellCommand(ShellCommand.ShowModelPicker);
            return;
        }

        if (KeyUtils.MatchesSpecialKey(args.KeyEvent, Key.e) || KeyUtils.MatchesSpecialKey(args.KeyEvent, Key.E))
        {
            args.Handled = true;
            page?.HandleShellCommand(ShellCommand.CycleReasoningEffort);
            return;
        }

        if (KeyUtils.MatchesSpecialKey(args.KeyEvent, Key.p) || KeyUtils.MatchesSpecialKey(args.KeyEvent, Key.P))
        {
            args.Handled = true;
            page?.HandleShellCommand(ShellCommand.TogglePermissionMode);
            return;
        }

        if (KeyUtils.MatchesSpecialKey(args.KeyEvent, Key.a) || KeyUtils.MatchesSpecialKey(args.KeyEvent, Key.A))
        {
            args.Handled = true;
            page?.HandleShellCommand(ShellCommand.ToggleAutomationMode);
            return;
        }

        if (args.KeyEvent.Key == (Key)'-')
        {
            args.Handled = true;
            AdjustTreePaneWidth(-4);
            return;
        }

        if (args.KeyEvent.Key == (Key)'=' || args.KeyEvent.Key == (Key)'+')
        {
            args.Handled = true;
            AdjustTreePaneWidth(4);
            return;
        }

        if (KeyUtils.MatchesSpecialKey(args.KeyEvent, (Key)'?'))
        {
            args.Handled = true;
            ToggleHelpDialog();
            return;
        }

        if (args.KeyEvent.IsAlt)
        {
            var altKey = (Key)((uint)args.KeyEvent.Key & ~((uint)Key.AltMask | (uint)Key.CtrlMask | (uint)Key.ShiftMask));
            if (altKey >= Key.D1 && altKey <= Key.D7)
            {
                args.Handled = true;
                // Alt+1..7: desktop-parity workspace page shortcuts.
                var pageId = altKey switch
                {
                    Key.D1 => "chat",
                    Key.D2 => "inbox",
                    Key.D3 => "goals",
                    Key.D4 => "calendar",
                    Key.D5 => "models",
                    Key.D6 => "devices",
                    Key.D7 => "settings",
                    _ => "chat"
                };
                Navigate(pageId);
                return;
            }
        }

        page?.HandleGlobalKeyFallback(args);
    }

    /// <summary>
    /// Sets the theme name (from <c>AppConfig.Theme</c>) before the UI initializes.
    /// The palette itself is applied in <see cref="InitializeUi"/> via
    /// <see cref="CliTheme.Apply"/>.
    /// </summary>
    public void SetTheme(string? themeName)
    {
        _themeName = themeName;
    }

    /// <summary>
    /// Re-applies the current theme (used after a settings save changed it) and
    /// redraws the whole shell.
    /// </summary>
    public void ReapplyTheme(string? themeName = null)
    {
        if (themeName != null)
        {
            _themeName = themeName;
        }

        RunOnUiThread(() =>
        {
            ApplyTheme();
            _top?.SetNeedsDisplay();
        });
    }

    private void ApplyTheme()
    {
        CliTheme.Apply(_themeName);
    }

    private void RunOnUiThread(Action action)
    {
        if (_disposed || !_initialized)
        {
            return;
        }

        TuiApplication.MainLoop?.Invoke(action);
    }
}
