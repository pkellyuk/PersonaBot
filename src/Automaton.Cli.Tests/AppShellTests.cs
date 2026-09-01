using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Automaton.Cli.Pages;
using Automaton.Cli.Services;
using Automaton.Cli.Shell;
using Automaton.Cli.Shell.Navigation;
using Automaton.Cli.Widgets;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Terminal.Gui;
using Terminal.Gui.Trees;
using ShellStatusBar = Automaton.Cli.Shell.StatusBar;
using TuiApplication = Terminal.Gui.Application;
using Xunit;

namespace Automaton.Cli.Tests;

/// <summary>
/// Tests for the AppShell decomposition (Phase 1): layout ownership (tree left,
/// content host right, status bar bottom), page hosting, navigation, global key
/// routing and status propagation. Driven headlessly with Terminal.Gui's
/// FakeDriver.
/// </summary>
[Collection("Tui")]
public sealed class AppShellTests : IDisposable
{
    public AppShellTests()
    {
        TuiApplication.Init(new FakeDriver());
    }

    public void Dispose()
    {
        TuiApplication.Shutdown();
    }

    private static AppShell CreateInitializedShell()
    {
        var shell = new AppShell();
        shell.InitializeUi();
        PumpMainLoop();
        TuiApplication.Top.LayoutSubviews();
        return shell;
    }

    private static void PumpMainLoop(int iterations = 10)
    {
        for (var i = 0; i < iterations; i++)
        {
            TuiApplication.MainLoop?.MainIteration();
        }
    }

    [Fact]
    public void InitializeUi_builds_shell_layout_tree_left_content_right_status_bottom()
    {
        var shell = CreateInitializedShell();
        var top = TuiApplication.Top;

        var tree = Assert.Single(top.Subviews.OfType<TreePane>());
        var content = Assert.Single(top.Subviews.OfType<ContentHost>());
        var status = Assert.Single(top.Subviews.OfType<ShellStatusBar>());

        // Tree on the left at the default width.
        Assert.Equal(0, tree.Frame.X);
        Assert.Equal(28, tree.Frame.Width);

        // Content host to the right of the tree.
        Assert.True(content.Frame.X >= tree.Frame.Width, $"content.X={content.Frame.X} should be >= tree width {tree.Frame.Width}");

        // Status bar pinned to the bottom row.
        Assert.Equal(top.Frame.Height - 1, status.Frame.Y);

        // The chat page is hosted and initialized.
        Assert.Same(shell.Chat, content.Current);
        Assert.Contains(shell.Chat.Root, content.Subviews);
    }

    [Fact]
    public void TopLevelKey_minus_adjusts_tree_width_and_raises_event()
    {
        var shell = CreateInitializedShell();
        var top = TuiApplication.Top;
        var tree = top.Subviews.OfType<TreePane>().Single();
        int? changed = null;
        shell.TreePaneWidthChanged += width => changed = width;

        top.ProcessKey(new KeyEvent((Key)'-', new KeyModifiers()));
        PumpMainLoop();
        top.LayoutSubviews();

        Assert.Equal(24, changed);
        Assert.Equal(24, tree.Frame.Width);
    }

    [Fact]
    public void TopLevelKey_plus_adjusts_tree_width_up_to_max()
    {
        var shell = CreateInitializedShell();
        var top = TuiApplication.Top;
        var tree = top.Subviews.OfType<TreePane>().Single();

        // 28 -> 32 -> 36 -> 40 -> 44 -> 48 (clamped)
        for (var i = 0; i < 6; i++)
        {
            top.ProcessKey(new KeyEvent((Key)'+', new KeyModifiers()));
        }

        PumpMainLoop();
        top.LayoutSubviews();

        Assert.Equal(48, tree.Frame.Width);
    }

    [Fact]
    public void TopLevelKey_t_toggles_tree_visibility_and_expands_content()
    {
        var shell = CreateInitializedShell();
        var top = TuiApplication.Top;
        var tree = top.Subviews.OfType<TreePane>().Single();
        var content = top.Subviews.OfType<ContentHost>().Single();

        top.ProcessKey(new KeyEvent(Key.t, new KeyModifiers()));
        PumpMainLoop();
        top.LayoutSubviews();

        Assert.False(tree.Visible);
        Assert.Equal(0, content.Frame.X);

        // Toggling again restores the tree.
        top.ProcessKey(new KeyEvent(Key.t, new KeyModifiers()));
        PumpMainLoop();
        top.LayoutSubviews();

        Assert.True(tree.Visible);
        Assert.True(content.Frame.X > 0);
    }

    [Fact]
    public void SetTreePaneWidth_restores_saved_width_at_startup()
    {
        var shell = CreateInitializedShell();
        var top = TuiApplication.Top;
        var tree = top.Subviews.OfType<TreePane>().Single();

        shell.SetTreePaneWidth(36);
        PumpMainLoop();
        top.LayoutSubviews();

        Assert.Equal(36, tree.Frame.Width);
    }

    [Fact]
    public void Chat_status_changes_reach_the_status_bar()
    {
        var shell = CreateInitializedShell();
        var top = TuiApplication.Top;
        var status = top.Subviews.OfType<ShellStatusBar>().Single();
        var statusLabel = Assert.Single(status.Subviews.OfType<Label>());

        Assert.Equal("Ready", statusLabel.Text.ToString());

        shell.Chat.SetTransientStatus("running tests");
        PumpMainLoop();

        Assert.Contains("running tests", statusLabel.Text.ToString());
    }

    [Fact]
    public void StatusBar_exposes_interactive_permission_and_automation_cells()
    {
        var status = new ShellStatusBar();
        var permissionRequested = false;
        var automationRequested = false;
        status.PermissionToggleRequested += () => permissionRequested = true;
        status.AutomationToggleRequested += () => automationRequested = true;

        status.SetModes(fullPermission: true, automationEnabled: true);
        var buttons = status.Subviews.OfType<Button>().ToList();
        Assert.Contains(buttons, button => (button.Text?.ToString() ?? string.Empty).Contains("FULL"));
        Assert.Contains(buttons, button => (button.Text?.ToString() ?? string.Empty).Contains("ON"));

        foreach (var button in buttons)
        {
            var clickedField = typeof(Button).GetField(
                "Clicked",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
            ((Action?)clickedField?.GetValue(button))?.Invoke();
        }

        Assert.True(permissionRequested);
        Assert.True(automationRequested);
    }

    [Fact]
    public void Chat_layout_has_no_legacy_controls_queue_or_code_frames()
    {
        var shell = CreateInitializedShell();

        Assert.DoesNotContain(
            AllDescendants(shell.Chat.Root).OfType<FrameView>(),
            frame => frame.Title?.ToString() is "Controls" or "Queue" or "Code");
    }

    [Fact]
    public async Task Chat_send_and_cancel_buttons_drive_the_existing_input_and_cancellation_paths()
    {
        var shell = CreateInitializedShell();
        var composer = Assert.Single(AllDescendants(shell.Chat.Root).OfType<ComposerView>());
        var buttons = AllDescendants(shell.Chat.Root).OfType<Button>().ToList();
        var send = Assert.Single(buttons, button => button.Text?.ToString() == "Send");
        var cancel = Assert.Single(buttons, button => button.Text?.ToString() == "Cancel");

        var readTask = shell.Chat.ReadLineAsync();
        composer.Text = "send from button";
        InvokeButtonClick(send);
        WaitFor(() => readTask.IsCompleted);
        Assert.True(readTask.IsCompletedSuccessfully);
        Assert.Equal("send from button", await readTask);

        using var cancellation = new CancellationTokenSource();
        shell.Chat.SetModelCancellation(cancellation);
        shell.Chat.SetAssistantBusy(true);
        PumpMainLoop();
        Assert.True(cancel.Enabled);

        InvokeButtonClick(cancel);
        Assert.True(cancellation.IsCancellationRequested);
        shell.Chat.SetAssistantBusy(false);
        PumpMainLoop();
    }

    [Fact]
    public void Chat_model_selector_uses_the_model_picker_handler()
    {
        var shell = CreateInitializedShell();
        string? selectedProvider = null;
        shell.Chat.SetModelPickerHandler(provider =>
        {
            selectedProvider = provider;
            return Task.CompletedTask;
        });
        shell.Chat.SetModelChoices([("first", "model-a"), ("second", "model-b")], "first");
        PumpMainLoop();

        var selector = Assert.Single(AllDescendants(shell.Chat.Root).OfType<ComboBox>());
        Assert.Equal(2, selector.Source.Count);
        Assert.Contains("first", selector.Text?.ToString() ?? string.Empty);

        var changedField = typeof(ComboBox).GetField(
            "SelectedItemChanged",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
        Assert.NotNull(changedField);
        ((Action<ListViewItemEventArgs>?)changedField!.GetValue(selector))?.Invoke(
            new ListViewItemEventArgs(1, "second — model-b"));

        WaitFor(() => selectedProvider == "second");
        Assert.Equal("second", selectedProvider);
    }

    [Fact]
    public void Chat_transcript_fills_its_frame_content_area()
    {
        var shell = CreateInitializedShell();
        TuiApplication.Top.LayoutSubviews();
        var transcript = Assert.Single(AllDescendants(shell.Chat.Root).OfType<TranscriptView>());
        var frameContent = Assert.IsAssignableFrom<View>(transcript.SuperView);
        frameContent.LayoutSubviews();

        Assert.Equal(0, transcript.Frame.Y);
        Assert.Equal(frameContent.Bounds.Height, transcript.Frame.Height);
    }

    [Fact]
    public void ReapplyTheme_uses_the_new_theme_name()
    {
        var shell = CreateInitializedShell();

        shell.ReapplyTheme("Light");
        PumpMainLoop();

        Assert.Equal("Light", CliTheme.Name);
        Assert.True(CliTheme.IsLight);
        Assert.Equal(Color.Black, Colors.Base.Normal.Foreground);
        Assert.Equal(Color.White, Colors.Base.Normal.Background);
    }

    [Fact]
    public void ContentHost_swaps_pages_and_notifies_lifecycle()
    {
        TuiApplication.Shutdown();
        TuiApplication.Init(new FakeDriver());

        var host = new ContentHost();
        var pageA = new FakePage("a");
        var pageB = new FakePage("b");

        host.Show(pageA);
        Assert.Same(pageA, host.Current);
        Assert.Equal(1, pageA.NavigatedToCount);
        Assert.Contains(pageA.Root, host.Subviews);

        host.Show(pageB);
        Assert.Same(pageB, host.Current);
        Assert.Equal(1, pageB.NavigatedToCount);
        Assert.DoesNotContain(pageA.Root, host.Subviews);
        Assert.Contains(pageB.Root, host.Subviews);
    }

    [Fact]
    public void ShellNavigator_routes_registered_pages_and_rejects_unknown()
    {
        var navigator = new ShellNavigator();
        var chat = new FakePage("chat");

        navigator.Register(chat);
        Assert.Same(chat, navigator.Navigate("chat"));
        Assert.Contains("chat", navigator.PageIds);
        Assert.Throws<InvalidOperationException>(() => navigator.Navigate("missing"));
    }

    [Fact]
    public void Navigate_swaps_content_host_between_pages()
    {
        var shell = CreateInitializedShell();
        var top = TuiApplication.Top;
        var content = top.Subviews.OfType<ContentHost>().Single();

        Assert.Same(shell.Chat, content.Current);

        shell.Navigate("inbox");
        PumpMainLoop();
        Assert.Same(shell.Inbox, content.Current);

        shell.Navigate("devices");
        PumpMainLoop();
        Assert.Same(shell.Devices, content.Current);

        shell.Navigate("calendar");
        PumpMainLoop();
        Assert.Same(shell.Calendar, content.Current);

        shell.Navigate("models");
        PumpMainLoop();
        Assert.Same(shell.Models, content.Current);

        shell.Navigate("chat");
        PumpMainLoop();
        Assert.Same(shell.Chat, content.Current);
    }

    [Fact]
    public void Alt2_navigates_to_inbox()
    {
        var shell = CreateInitializedShell();
        var top = TuiApplication.Top;
        var content = top.Subviews.OfType<ContentHost>().Single();

        top.ProcessKey(new KeyEvent(Key.D2 | Key.AltMask, new KeyModifiers { Alt = true }));
        PumpMainLoop();

        Assert.Same(shell.Inbox, content.Current);
    }

    [Fact]
    public void Alt4_and_Alt5_navigate_to_calendar_and_models()
    {
        var shell = CreateInitializedShell();
        var top = TuiApplication.Top;
        var content = top.Subviews.OfType<ContentHost>().Single();

        top.ProcessKey(new KeyEvent(Key.D4 | Key.AltMask, new KeyModifiers { Alt = true }));
        PumpMainLoop();
        Assert.Same(shell.Calendar, content.Current);

        top.ProcessKey(new KeyEvent(Key.D5 | Key.AltMask, new KeyModifiers { Alt = true }));
        PumpMainLoop();
        Assert.Same(shell.Models, content.Current);
    }

    [Fact]
    public void Workspace_tree_activation_navigates_without_conversation_switch_handler()
    {
        var shell = CreateInitializedShell();
        var content = TuiApplication.Top.Subviews.OfType<ContentHost>().Single();
        var activation = typeof(AppShell).GetMethod(
            "OnProjectsTreeActivated",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(activation);

        activation!.Invoke(shell, [new ProjectsTreeSelection { TopLevelAction = "devices" }]);
        PumpMainLoop();

        Assert.Same(shell.Devices, content.Current);
    }

    [Fact]
    public void ListPage_refresh_populates_list()
    {
        var page = new TestListPage();
        var listView = Assert.Single(page.Root.Subviews.OfType<ListView>());

        page.Refresh();
        WaitFor(() => listView.Source is { Count: 2 });

        Assert.Equal(2, listView.Source!.Count);
    }

    [Fact]
    public void ListPage_esc_requests_close_and_action_keys_route()
    {
        var page = new TestListPage();
        var closed = false;
        page.CloseRequested += () => closed = true;
        page.OnNavigatedTo();

        // Esc closes back to chat.
        var escArgs = new View.KeyEventEventArgs(new KeyEvent(Key.Esc, new KeyModifiers()));
        page.HandleGlobalKeyFallback(escArgs);
        Assert.True(escArgs.Handled);
        Assert.True(closed);

        // 'r' is the base refresh key; other keys route to the page's actions.
        var refreshArgs = new View.KeyEventEventArgs(new KeyEvent((Key)'r', new KeyModifiers()));
        page.HandleGlobalKeyFallback(refreshArgs);
        Assert.True(refreshArgs.Handled);
        Assert.Empty(page.HandledKeys);

        var actionArgs = new View.KeyEventEventArgs(new KeyEvent((Key)'x', new KeyModifiers()));
        page.HandleGlobalKeyFallback(actionArgs);
        Assert.True(actionArgs.Handled);
        Assert.Contains("x", page.HandledKeys);
    }

    [Fact]
    public void SettingsPage_hosts_the_settings_form_and_closes_without_applying()
    {
        var page = new SettingsPage();
        SettingsDialogResult? applied = null;
        page.Configure(
            () => (new AppConfig(), new ConnectionConfig(), new SyslogConfig(), "test.json", null),
            result =>
            {
                applied = result;
                return Task.CompletedTask;
            });

        var closed = false;
        page.CloseRequested += () => closed = true;

        page.OnNavigatedTo();

        // The form (formerly the modal SettingsDialog) is hosted in the page root.
        var frame = Assert.Single(page.Root.Subviews.OfType<FrameView>());
        Assert.Equal("Settings", frame.Title.ToString());

        // Pressing Close: nothing is applied, but the page asks to navigate back.
        var closeButton = AllDescendants(frame)
            .OfType<Button>()
            .FirstOrDefault(b => b.Text.ToString() == "Close");
        Assert.NotNull(closeButton);

        // Button.Clicked is a field-like event in gui.cs v1; invoke its backing
        // delegate to simulate a click.
        var clickedField = typeof(Button).GetField(
            "Clicked",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
        Assert.NotNull(clickedField);
        ((Action?)clickedField!.GetValue(closeButton))?.Invoke();

        Assert.Null(applied);
        Assert.True(closed);
    }

    [Fact]
    public void TreePane_first_build_starts_fully_collapsed()
    {
        // Step 1 of the remote plan: no node expands by default on the first build.
        var pane = new TreePane();
        TuiApplication.Top.Add(pane);
        pane.AttachData(null, null); // builds the Workspace root with page children
        PumpMainLoop();

        var treeView = AllDescendants(pane).OfType<TreeView<ProjectsTreeItem>>().Single();
        var selected = treeView.SelectedObject;
        Assert.NotNull(selected);
        Assert.False(treeView.IsExpanded(selected!), "the tree must start fully collapsed");

        TuiApplication.Top.Remove(pane);
    }

    [Fact]
    public void DevicesPage_shows_connection_hint_when_mode_disabled()
    {
        var topology = new DeviceTopologyService();
        var runtime = new ConnectionRuntimeStatusService();
        runtime.Update(ConnectionMode.None, ConnectionRuntimeState.Idle, "Connection mode is disabled.");

        var page = new DevicePage { Topology = topology, RuntimeStatus = runtime };
        WaitFor(() => page.Root.Subviews.OfType<ListView>().SingleOrDefault() is { Source.Count: > 0 });

        var list = page.Root.Subviews.OfType<ListView>().Single();
        var texts = list.Source.ToList()
            .Cast<object>()
            .Select(item => item?.ToString() ?? string.Empty)
            .ToList();

        Assert.Contains(texts, t => t.Contains("Connection mode: None"));
        Assert.Contains(texts, t => t.Contains("/connection master|slave"));
    }

    [Fact]
    public void TreePane_refresh_keeps_selection_object_when_nothing_changed()
    {
        // Desktop fix for the "tree re-arranges every few seconds": a refresh that
        // would produce the same tree must not rebuild the TreeView at all, so the
        // selected node object stays identical across poll ticks.
        var pane = new TreePane();
        TuiApplication.Top.Add(pane);
        pane.AttachData(null, null); // first build
        PumpMainLoop();

        var treeView = AllDescendants(pane).OfType<TreeView<ProjectsTreeItem>>().Single();
        var firstSelected = treeView.SelectedObject;
        Assert.NotNull(firstSelected);

        pane.Refresh(); // identical rebuild — must be a no-op
        PumpMainLoop();

        Assert.Same(firstSelected, treeView.SelectedObject);

        TuiApplication.Top.Remove(pane);
    }

    private static void WaitFor(Func<bool> condition, int attempts = 50)
    {
        for (var i = 0; i < attempts && !condition(); i++)
        {
            PumpMainLoop(2);
            Thread.Sleep(5);
        }
    }

    private static void InvokeButtonClick(Button button)
    {
        var clickedField = typeof(Button).GetField(
            "Clicked",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
        Assert.NotNull(clickedField);
        ((Action?)clickedField!.GetValue(button))?.Invoke();
    }

    private static IEnumerable<View> AllDescendants(View root)
    {
        foreach (var view in root.Subviews)
        {
            yield return view;
            foreach (var nested in AllDescendants(view))
            {
                yield return nested;
            }
        }
    }

    private sealed class TestListPage : ListPageBase
    {
        public TestListPage()
            : base("test", "Test")
        {
        }

        public List<string> HandledKeys { get; } = [];

        protected override Task<List<PageListItem>> BuildItemsAsync()
            => Task.FromResult(new List<PageListItem> { new("item one", 1), new("item two", 2) });

        protected override void HandleActionKey(View.KeyEventEventArgs args)
        {
            HandledKeys.Add(args.KeyEvent.Key.ToString());
            args.Handled = true;
        }
    }

    private sealed class FakePage : IShellPage
    {
        public FakePage(string id)
        {
            Id = id;
            Root = new View();
        }

        public string Id { get; }

        public string Title => Id;

        public View Root { get; }

        public int NavigatedToCount { get; private set; }

        public void OnNavigatedTo() => NavigatedToCount++;

        public void OnNavigatedFrom()
        {
        }

        public void FocusContent()
        {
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
    }
}
