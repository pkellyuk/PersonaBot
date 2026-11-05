using System;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Automaton.Cli.Pages;
using Automaton.Cli.Services;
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
internal sealed partial class AppShell : IDisposable
{
    private const int TreePaneMinWidth = 20;
    private const int TreePaneMaxWidth = 48;
    private const int TreePaneDefaultWidth = 28;
    private const int TreeRefreshIntervalMs = 5000;
    private const int NarrowTerminalWidthThreshold = 60;
    private static bool _tuiInitialized;
    private CliTerminalThemeOutput? _terminalThemeOutput;

    private Toplevel? _top;
    private TreePane? _treePane;
    private ContentHost? _contentHost;
    private StatusBar? _statusBar;
    private Dialog? _helpDialog;
    private Timer? _treeRefreshTimer;
    private MainLoop? _mainLoop;
    private RemoteTreeCache? _remoteTreeCache;
    private RemoteSessionService? _eventRemoteSessions;
    private DeviceTopologyService? _eventTopology;
    private ShellNavigator? _navigator;
    private bool _treeVisible = true;
    private bool _treeAutoHidden;
    private int _treePaneWidth = TreePaneDefaultWidth;
    private volatile bool _disposed;
    private bool _initialized;
    private bool _pageEventsAttached;
    private readonly CliUiRefreshCoalescer _remoteRefresh;
    private Exception? _backgroundException;
    private Func<ProjectsTreeSelection, CancellationToken, Task>? _projectsTreeHandler;
    private string? _themeName;
    private CancellationTokenSource? _lifetime;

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
    public ProjectsPage Projects { get; }
    public ChatsPage Chats { get; }
    public SearchPage Search { get; }
    public HistoryPage History { get; }
    public McpPage Mcp { get; }
    public WorkersPage Workers { get; }
    public CapabilitiesPage Capabilities { get; }
    public ChangeReviewPage Review { get; }
    private string _historyReturnPage = "chat";

    /// <summary>Raised after the user resizes the tree pane (so the app can persist it).</summary>
    public event Action<int>? TreePaneWidthChanged;

    private string? _selectedPeerId;

    public AppShell(string? selectedPeerId = null)
    {
        _selectedPeerId = selectedPeerId;
        _remoteRefresh = new(action => RunOnUiThread(action), poll =>
        {
            if (_disposed) return;
            try
            {
                if (poll) _remoteTreeCache?.PollConnectedDevices();
                RefreshRemoteUiUnsafe();
                if (poll) CheckNarrowTerminal();
            }
            catch (Exception ex) { AutomatonDebug.LogError($"[TREE] coalesced refresh failed: {ex.Message}"); }
        });
        Chat = new ChatPage();
        Inbox = new InboxPage();
        Goals = new GoalsPage();
        Calendar = new CalendarPage();
        Models = new ModelsPage();
        Devices = new DevicePage();
        Settings = new SettingsPage();
        Provider = new ProviderPage();
        Projects = new ProjectsPage();
        Chats = new ChatsPage();
        Search = new SearchPage();
        History = new HistoryPage();
        Mcp = new McpPage();
        Workers = new WorkersPage();
        Capabilities = new CapabilitiesPage();
        Review = new ChangeReviewPage();
    }

    internal void ConfigurePageRefreshHost(CliHostedWork work)
    {
        foreach (var page in new ListPageBase[] { Inbox, Goals, Calendar, Models, Devices, Projects, Chats, Search, History, Mcp, Workers, Capabilities, Review })
            page.RefreshHost = work.TryRun;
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
        if (!_pageEventsAttached)
        {
            _pageEventsAttached = true;
            CalendarService.Changed += OnCalendarChanged;
            SystemEvents.OnInboxItemAdded += OnInboxAdded;
            SystemEvents.OnInboxStatusChanged += OnInboxChanged;
        }
        Inbox.Refresh();
        Goals.Refresh();
        Calendar.Refresh();
        Devices.Refresh();

        // The tree's Inbox leaf carries an unread-count badge; attach the service
        // so the periodic refresh keeps it current (marshaled onto the UI thread,
        // this method runs on the conversation-loop worker).
        TuiApplication.MainLoop?.Invoke(() => _treePane?.AttachInbox(inbox));
    }

    private void OnCalendarChanged() => RunOnUiThread(Calendar.Refresh);
    private void OnInboxAdded(InboxItem _) => OnInboxChanged();
    private void OnInboxChanged() => RunOnUiThread(Inbox.Refresh);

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
        QueueRemoteRefresh();
    }

    private void OnRemoteTopologyChanged(object? sender, EventArgs e)
    {
        QueueRemoteRefresh();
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
                NavigateCore(pageId);
            }
            catch (InvalidOperationException ex)
            {
                Chat.AddErrorMessage($"Unknown page '{pageId}': {ex.Message}");
            }
        });
    }

    private void NavigateCore(string pageId)
    {
        SetTreeStatus(null);
        var page = _navigator!.Navigate(pageId);
        _contentHost!.Show(page);
        _top?.SetNeedsDisplay();
    }

    /// <summary>Initializes the TUI, builds the shell layout and runs the main loop.</summary>
    public Task RunAsync(Func<Task> appLoop) => RunAsync(_ => appLoop());

    public async Task RunAsync(Func<CancellationToken, Task> appLoop, CancellationToken cancellationToken = default)
    {
        if (_initialized)
        {
            throw new InvalidOperationException("The Automaton shell is already running.");
        }

        var callerContext = SynchronizationContext.Current;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var lifetimeToken = _lifetime.Token;
        InitializeUi();
        _initialized = true;
        using var stopRegistration = lifetimeToken.Register(() =>
        {
            SignalInputEnd();
            RunOnUiThread(() => TuiApplication.RequestStop());
        });

        var workerTask = Task.Run(async () =>
        {
            try
            {
                await appLoop(lifetimeToken);
            }
            catch (OperationCanceledException) when (lifetimeToken.IsCancellationRequested)
            {
                // Quit cancels the worker as well as the terminal input loop.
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
            // Init installs a terminal synchronization context. Its loop has
            // stopped now, so neither shutdown nor callers may await through it.
            SynchronizationContext.SetSynchronizationContext(callerContext);
            try
            {
                RequestStop();
                await AwaitWorkerShutdownAsync(workerTask, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            }
            finally
            {
                try { TuiApplication.Shutdown(); }
                finally { _terminalThemeOutput?.Dispose(); }
            }
        }

        if (_backgroundException != null)
        {
            ExceptionDispatchInfo.Capture(_backgroundException).Throw();
        }
    }

    internal static async Task AwaitWorkerShutdownAsync(Task worker, TimeSpan timeout)
    {
        try
        {
            await worker.WaitAsync(timeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Observe a late failure from a non-cooperative external operation.
            _ = worker.ContinueWith(task => AutomatonDebug.LogError($"CLI worker failed after shutdown: {task.Exception}"),
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            throw new TimeoutException("The CLI worker did not stop within the shutdown timeout. The turn may be incomplete.");
        }
    }

    /// <summary>Stops the TUI main loop and wakes the page's input loop.</summary>
    public void RequestStop()
    {
        if (_disposed || !_initialized)
        {
            return;
        }

        _treeActivationStop.Cancel();
        _lifetime?.Cancel();
        SignalInputEnd();
        RunOnUiThread(() => TuiApplication.RequestStop());
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        DetachTerminalPaste();
        _remoteRefresh.Stop();
        TuiApplication.RootMouseEvent -= OnRootMouseEvent;
        _navigationMenu?.CloseMenu();
        _treePane?.CloseActions();
        _treeActivationStop.Cancel();
        if (_pageEventsAttached)
        {
            CalendarService.Changed -= OnCalendarChanged;
            SystemEvents.OnInboxItemAdded -= OnInboxAdded;
            SystemEvents.OnInboxStatusChanged -= OnInboxChanged;
            _pageEventsAttached = false;
        }
        SignalInputEnd();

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

        Chat.Dispose();
        _terminalThemeOutput?.Dispose();
        var treeActivation = TreeActivationCompletion;
        if (treeActivation.IsCompleted) _treeActivationStop.Dispose();
        else _ = treeActivation.ContinueWith(_ => _treeActivationStop.Dispose(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        _lifetime?.Dispose();
        GC.SuppressFinalize(this);
    }

    private void SignalInputEnd()
    {
        if (_navigator == null) { Chat.SignalInputLoopEnd(); return; }
        foreach (var id in _navigator.PageIds) _navigator.Navigate(id).SignalInputLoopEnd();
    }

    internal void InitializeUi()
    {
        if (!_tuiInitialized)
        {
            // Use the NetDriver on all platforms for better terminal compatibility
            // Curses driver on Linux can cause terminal corruption issues
            TuiApplication.UseSystemConsole = true;
            TuiApplication.Init();
            if (TuiApplication.Driver?.GetType().Name == "NetDriver")
                _terminalThemeOutput = new CliTerminalThemeOutput();
            ConfigureTerminalPaste();
            _tuiInitialized = true;
        }

        ApplyTheme();

        _top = TuiApplication.Top;
        _top.KeyPress += OnTopLevelKeyPress;
        TuiApplication.RootMouseEvent += OnRootMouseEvent;
        Chat.CanUseBackgroundControls = () => !HasBlockingOverlay && _contentHost?.Current == Chat;

        _statusBar = new StatusBar
        {
            X = 0,
            Y = Pos.AnchorEnd(1),
            Width = Dim.Fill(),
            Height = 1
        };
        _statusBar.PermissionToggleRequested += () => { if (!HasBlockingOverlay) Chat.HandleShellCommand(ShellCommand.TogglePermissionMode); };
        _statusBar.AutomationToggleRequested += () => { if (!HasBlockingOverlay) Chat.HandleShellCommand(ShellCommand.ToggleAutomationMode); };
        _statusBar.MenuRequested += ShowNavigationMenu;

        _contentHost = new ContentHost
        {
            X = _treePaneWidth,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(1),
            CanFocus = false
        };

        _treePane = new TreePane(_selectedPeerId)
        {
            X = 0,
            Y = 0,
            Width = Dim.Sized(_treePaneWidth),
            Height = Dim.Fill(1),
            CanFocus = true
        };
        _treePane.NodeActivated += OnProjectsTreeActivated;
        _treePane.CanShowActions = () => !HasBlockingOverlay;
        _treePane.CanInvokeActions = () => !HasPageModal && _navigationMenu == null && _helpDialog?.Visible != true;
        _treePane.ActionStatus += SetTreeStatus;
        _treePane.WorkspaceActionRequested += OnWorkspaceTreeAction;
        _treePane.RemoteRenameRequested += node =>
        {
            if (HasBlockingOverlay) return;
            if (!Devices.ActionCompletion.IsCompleted) { SetTreeStatus("A remote device action is still pending."); return; }
            NavigateCore("devices"); Devices.RenameRemoteThread(node);
        };
        Devices.RemoteActionNotice += message => RunOnUiThread(() => Chat.AddSystemMessage(message));
        _treePane.RemoteCreateRequested += node =>
        {
            if (HasBlockingOverlay) return;
            if (!Devices.ActionCompletion.IsCompleted) { SetTreeStatus("A remote device action is still pending."); return; }
            NavigateCore("devices"); Devices.CreateRemoteThread(node);
        };
        Devices.RemoteChatCreated += (created, token) => RunOnUiThread(() =>
        {
            if (token.IsCancellationRequested || _disposed) return;
            OnProjectsTreeActivated(new ProjectsTreeSelection
            {
                ProjectId = created.Target.ProjectId, ProjectName = created.Target.ProjectName,
                RemoteDeviceId = created.Target.DeviceId, RemoteDeviceName = created.Target.DeviceName,
                RemoteStateId = created.AdvertisedId, RemoteStateName = created.Name,
                RemoteWorkingDirectory = created.WorkingDirectory
            });
        });
        _treePane.DeviceDetailsRequested += deviceId =>
        {
            if (HasBlockingOverlay) return;
            NavigateCore("devices");
            Devices.ShowDeviceDetails(deviceId);
        };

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
        _navigator.Register(Projects);
        _navigator.Register(Chats);
        _navigator.Register(Search);
        _navigator.Register(History);
        _navigator.Register(Mcp);
        _navigator.Register(Workers);
        _navigator.Register(Capabilities);
        _navigator.Register(Review);
        foreach (var page in new ListPageBase[] { Inbox, Goals, Calendar, Models, Devices, Projects, Chats, Search, History, Mcp, Workers, Capabilities, Review })
        {
            page.CanUseBackgroundControls = () => _contentHost?.Current == page && !HasBlockingOverlay;
            page.CanUseDialogControls = () => _contentHost?.Current == page && !Chat.HasModalUi && _navigationMenu == null &&
                _treePane?.HasActionsMenu != true && _helpDialog?.Visible != true;
        }

        Chat.InitializeUi();
        _contentHost.Show(_navigator.Navigate("chat"));

        Chat.StatusChanged += status => RunOnUiThread(() =>
        {
            _chatStatus = status;
            _statusBar?.SetStatus(_treeStatus ?? status);
            _statusBar?.SetModes(Chat.FullPermissionMode, Chat.AutomationEnabled, Chat.PermissionModeLabel, Chat.CanTogglePermission);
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
        Projects.CloseRequested += () => Navigate("chat");
        Chats.CloseRequested += () => Navigate("chat");
        Search.CloseRequested += () => Navigate("chat");
        History.CloseRequested += () => Navigate(_historyReturnPage);
        Mcp.CloseRequested += () => Navigate("chat");
        Workers.CloseRequested += () => Navigate("chat");
        Capabilities.CloseRequested += () => Navigate("chat");
        Review.CloseRequested += () => Navigate("chat");
        Search.HistoryRequested = request => ShowLocalHistory(request, "search");
        Chats.HistoryRequested = state => ShowLocalHistory(new(state), "chats");
        Projects.ShowChatsRequested = project => { Chats.SetProject(project); Navigate("chats"); };

        _top.Add(_statusBar, _treePane, _contentHost, _helpDialog);

        _mainLoop = TuiApplication.MainLoop;
        _treeRefreshTimer = new Timer(OnTreeRefreshTick, null, TreeRefreshIntervalMs, TreeRefreshIntervalMs);
        CheckNarrowTerminal();
        _initialized = true;
    }

    internal void ShowLocalHistory(CliHistoryRequest request, string returnPage = "chat", bool readOnly = false)
    {
        _historyReturnPage = returnPage;
        History.SetReadOnly(readOnly);
        History.SetRequest(request);
        Navigate("history");
    }

    /// <summary>
    /// Registers the handler invoked when the user connects to a device from the
    /// Devices page (Enter or Actions > Connect on a row). The handler receives the device id and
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

    /// <summary>Toggles the persistent tree pane visibility through the visible shell menu.</summary>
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

            SetHelpVisibleUnsafe(!_helpDialog.Visible);
        });
    }

    private void SetHelpVisibleUnsafe(bool visible)
    {
        if (_helpDialog == null) return;
        _helpDialog.Visible = visible;
        if (visible) { _top?.BringSubviewToFront(_helpDialog); _helpDialog.SetFocus(); }
        // Native Dialog.ProcessKey may update focus after its KeyPress callback.
        // Restore the active page after that dispatch has completed.
        else FocusContent();
        _top?.SetNeedsDisplay();
    }

    private Dialog CreateHelpDialog()
    {
        var helpText = string.Join(Environment.NewLine,
            "Automaton CLI — navigation and actions",
            "",
            "Navigation:",
            "  Tab / Shift+Tab move between controls",
            "  Arrow keys      choose a tree node, row or menu item",
            "  Enter           open the selection or press a button",
            "  F6              move between tree and content",
            "  Find            filter the tree; Enter moves to results",
            "  Escape          clear Find, dismiss a dialog or go back",
            "",
            "Pages and menus:",
            "  Select a destination in the tree and press Enter.",
            "  Use Actions for the selected row's available operations.",
            "  Choose an action with arrows, then press Enter.",
            "  Refresh updates the list; Back returns to chat.",
            "  Projects > Manage projects registers folders and creates chats.",
            "  Tools contains Chats, Search chats, MCP servers and Goals.",
            "  Settings has General, Providers, Model options, Prompts, Connection, Logging",
            "  and Device categories; Save applies the edited settings.",
            "",
            "Chat:",
            "  Tab to the model, permission, automation or Send/Cancel controls.",
            "  Enter sends; Ctrl+J inserts a new line in the composer.",
            "  PgUp/PgDn      scroll transcript",
            "  Ctrl+C/A/V/X   clipboard",
            "  Code blocks stay inline in the conversation.",
            "  Ctrl+Q         quit",
            "",
            "Slash commands: /clear /compact /showcontext /settings",
            "  /connection /devices /session /projects /chats /goals /tasks",
            "  /calendar /inbox /search [query] /search-peer [query]",
            "  /attach PATH /attachments /detach NUMBER|all",
            "  /mcp (local servers: configure, test, connect, disconnect, reconnect)",
            "  Menu > Tools and diagnostics: local checks and chat/run tool capabilities.",
            "  Menu > Local chat tools: switch standard/read-only review while idle.",
            "  /history [local chat] /refresh /quit");

        var dialog = new ShellHelpDialog(() => SetHelpVisibleUnsafe(false))
        {
            X = 1,
            Y = 1,
            Width = Dim.Fill(1),
            Height = Dim.Fill(1),
            ColorScheme = Colors.Dialog,
            CanFocus = true,
            Modal = false,
            Visible = false
        };

        var help = new TextView
        {
            Text = helpText,
            ReadOnly = true,
            WordWrap = true,
            AllowsTab = false,
            CanFocus = true,
            X = 1,
            Y = 1,
            Width = Dim.Fill(1),
            Height = Dim.Fill(1),
            ColorScheme = CliTheme.DialogTextScheme
        };
        dialog.Add(help);
        var close = new Button("Close");
        close.Clicked += () => SetHelpVisibleUnsafe(false);
        dialog.AddButton(close);
        close.X = 0; close.Y = Pos.AnchorEnd(1);
        help.Height = Dim.Fill(2);
        return dialog;
    }

    private sealed class ShellHelpDialog(Action close) : Dialog("Help")
    {
        public override bool ProcessKey(KeyEvent keyEvent)
        {
            if (keyEvent.Key == Key.Esc)
            { close(); return true; }
            return base.ProcessKey(keyEvent);
        }
    }

    /// <summary>
    /// Handles activation of a node in the persistent tree pane. Runs the
    /// registered handler off the UI thread so the switch cannot deadlock the
    /// main loop.
    /// </summary>
    private void OnProjectsTreeActivated(ProjectsTreeSelection selection)
    {
        AutomatonDebug.Log("[TREE] OnProjectsTreeActivated: entry");
        if (HasBlockingOverlay) return;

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
            if (selection.TopLevelAction == "goals") Goals.SetProject(selection.ProjectId);
            if (selection.TopLevelAction == "chats") Chats.SetProject(selection.ProjectId);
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

        BeginTreeActivation(selection, _projectsTreeHandler);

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

        QueueRemoteRefresh(poll: true);
    }

    /// <summary>
    /// Registers the handler invoked when a node is activated in the persistent
    /// left-hand tree pane (thread, remote device, or "+ New Thread").
    /// </summary>
    public void SetProjectsTreeHandler(Func<ProjectsTreeSelection, Task> handler)
        => SetProjectsTreeHandler((selection, _) => handler(selection));

    public void SetProjectsTreeHandler(Func<ProjectsTreeSelection, CancellationToken, Task> handler, IHostedWork? workHost = null)
    {
        AutomatonDebug.Log("[TREE] SetProjectsTreeHandler: entry");

        if (handler == null)
        {
            AutomatonDebug.LogError("[TREE] SetProjectsTreeHandler: handler is null, ignoring");
            return;
        }

        _projectsTreeHandler = handler;
        _treeActivationHost = workHost;
        AutomatonDebug.Log("[TREE] SetProjectsTreeHandler: exit, handler registered");
    }

    /// <summary>
    /// Supplies the tree pane with the remote/topology services it needs to show
    /// remote sessions and discovered devices, then performs an initial refresh.
    /// </summary>
    public void AttachTreeServices(
        Core.Services.RemoteSessionService? remoteSessionService,
        Core.Services.DeviceTopologyService? deviceTopologyService,
        string? selectedPeerId = null)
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
        _selectedPeerId = selectedPeerId ?? _selectedPeerId;
        _remoteTreeCache?.Dispose();
        _remoteTreeCache = new RemoteTreeCache(remoteSessionService, deviceTopologyService, selectedPeerId: _selectedPeerId);
        Devices.RemoteTrees = _remoteTreeCache;
        Devices.RemoteRenameHandler = remoteSessionService != null && deviceTopologyService != null
            ? new Services.CliPeerChatRename(new Services.CliPeerTreeTransport(remoteSessionService, deviceTopologyService)).RenameAsync : null;
        Devices.RemoteCreateHandler = remoteSessionService != null && deviceTopologyService != null
            ? new Services.CliPeerChatCreation(new Services.CliPeerTreeTransport(remoteSessionService, deviceTopologyService)).CreateAsync : null;
        _remoteTreeCache.Changed += OnRemoteTreeCacheChanged;

        TuiApplication.MainLoop.Invoke(() =>
        {
            try
            {
                _treePane.AttachData(remoteSessionService, deviceTopologyService, _remoteTreeCache, _selectedPeerId);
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
        QueueRemoteRefresh();
    }

    internal RemoteTreeCache? RemoteTrees => _remoteTreeCache;

    internal void RevealPeer(string peerId, string? chatId = null)
    {
        TuiApplication.MainLoop.Invoke(() =>
        {
            _treePane?.Refresh();
            if (chatId == null)
            {
                _treePane?.RevealPeer(peerId);
                FocusTreePane();
            }
            else
            {
                _treePane?.SetCurrent(new ProjectsTreeSelection { RemoteDeviceId = peerId, RemoteStateId = chatId });
                NavigateCore("chat");
            }
        });
    }

    private void QueueRemoteRefresh(bool poll = false)
    {
        if (_disposed || !_initialized || _mainLoop == null || !ReferenceEquals(_mainLoop, TuiApplication.MainLoop)) return;
        _remoteRefresh.Request(poll);
    }

    /// <summary>Top-level key routing: page dialogs first, then shell global keys, then page fallbacks.</summary>
    private void OnTopLevelKeyPress(View.KeyEventEventArgs args)
    {
        var page = _contentHost?.Current;

        // Global shell keys (keyboard-first navigation, spec §3.2).
        if (KeyUtils.MatchesSpecialKey(args.KeyEvent, Key.Q, requireCtrl: true) ||
            KeyUtils.MatchesSpecialKey(args.KeyEvent, (Key)'q', requireCtrl: true))
        {
            args.Handled = true;
            Chat.AddSystemMessage("Quitting...");
            RequestStop();
            return;
        }

        if (Chat.HandleInteractionKeys(args) || Chat.HasModalUi && Chat.HandleDialogKeys(args)) return;
        if (_navigationMenu != null)
        {
            args.Handled = true; _navigationMenu.ProcessKey(args.KeyEvent); return;
        }
        if (_treePane?.HandleMenuKey(args) == true) return;
        if (_helpDialog?.Visible == true)
        {
            args.Handled = true;
            if (args.KeyEvent.Key == Key.Esc) ToggleHelpDialog();
            else _helpDialog.ProcessKey(args.KeyEvent);
            return;
        }
        if (page != null && page.HandleDialogKeys(args)) return;

        if (KeyUtils.MatchesSpecialKey(args.KeyEvent, Key.F6))
        {
            args.Handled = true;
            CycleFocus();
            return;
        }

        // Editing text owns ordinary characters. Shell accelerators must never
        // steal letters from tree search, settings, or the message composer.
        if (!args.KeyEvent.IsAlt && !args.KeyEvent.IsCtrl &&
            _top?.MostFocused is TextField or TextView or Automaton.Cli.Widgets.ComposerView) return;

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

        if (_treePane?.IsFocused() != true) page?.HandleGlobalKeyFallback(args);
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
        var loop = _mainLoop;
        if (_disposed || !_initialized || loop == null || !ReferenceEquals(loop, TuiApplication.MainLoop))
        {
            return;
        }

        loop.Invoke(() =>
        {
            if (!_disposed && ReferenceEquals(loop, TuiApplication.MainLoop)) action();
        });
    }
}
