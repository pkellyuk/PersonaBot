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
    private readonly System.Collections.Generic.List<AppShell> _shells = [];
    private readonly SynchronizationContext? _previousContext = SynchronizationContext.Current;
    public AppShellTests()
    {
        TuiApplication.Init(new FakeDriver());
        SynchronizationContext.SetSynchronizationContext(_previousContext);
    }

    public void Dispose()
    {
        foreach (var shell in _shells) shell.Dispose();
        TuiApplication.Shutdown();
        SynchronizationContext.SetSynchronizationContext(_previousContext);
    }

    private AppShell CreateInitializedShell()
    {
        var shell = new AppShell();
        _shells.Add(shell);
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
    public void Tree_refresh_is_safe_after_the_terminal_loop_is_closed_or_replaced()
    {
        var shell = CreateInitializedShell();
        var tick = typeof(AppShell).GetMethod("OnTreeRefreshTick", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        TuiApplication.Shutdown();
        tick.Invoke(shell, [null]);
        TuiApplication.Init(new FakeDriver());
        tick.Invoke(shell, [null]);
        PumpMainLoop();
        shell.Dispose();
        tick.Invoke(shell, [null]);
    }

    [Fact]
    public void Remote_event_burst_refreshes_latest_native_tree_and_disposal_suppresses_queued_updates()
    {
        var shell = CreateInitializedShell(); var topology = new DeviceTopologyService();
        topology.UpdateTopology("master", [new() { DeviceId = "burst-peer", DeviceName = "Before" }]);
        shell.AttachRemoteEvents(null, topology); shell.AttachTreeServices(null, topology); PumpMainLoop();
        var pane = Assert.Single(TuiApplication.Top.Subviews.OfType<TreePane>());
        var nodesField = typeof(TreePane).GetField("_nodes", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        System.Collections.Generic.List<ProjectsTreeItem> Nodes() => (System.Collections.Generic.List<ProjectsTreeItem>)nodesField.GetValue(pane)!;
        var before = Nodes();
        for (var index = 0; index < 2000; index++) topology.UpdateTopology("master", [new() { DeviceId = "burst-peer", DeviceName = "Latest " + index }]);
        Assert.Same(before, Nodes()); PumpMainLoop();
        Assert.Contains("Latest 1999", ShellTreeModel.FindNode(Nodes(), "device:burst-peer")!.DisplayName);
        var displayed = Nodes(); topology.UpdateTopology("master", [new() { DeviceId = "burst-peer", DeviceName = "Must not render" }]);
        shell.Dispose(); PumpMainLoop(); Assert.Same(displayed, Nodes());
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
    public void Menu_narrows_tree_width_and_raises_event()
    {
        var shell = CreateInitializedShell();
        var top = TuiApplication.Top;
        var tree = top.Subviews.OfType<TreePane>().Single();
        tree.FocusTree();
        int? changed = null;
        shell.TreePaneWidthChanged += width => changed = width;

        UiActionTestDriver.ChooseShell("Narrower tree");
        PumpMainLoop();
        top.LayoutSubviews();

        Assert.Equal(26, changed);
        Assert.Equal(26, tree.Frame.Width);
    }

    [Fact]
    public void Menu_widens_tree_width_up_to_max()
    {
        var shell = CreateInitializedShell();
        var top = TuiApplication.Top;
        var tree = top.Subviews.OfType<TreePane>().Single();
        tree.FocusTree();

        // Visible menu changes width in two-column increments, clamped at 48.
        for (var i = 0; i < 10; i++)
        {
            UiActionTestDriver.ChooseShell("Wider tree");
        }

        PumpMainLoop();
        top.LayoutSubviews();

        Assert.Equal(48, tree.Frame.Width);
    }

    [Fact]
    public void Menu_toggles_tree_visibility_and_expands_content()
    {
        var shell = CreateInitializedShell();
        var top = TuiApplication.Top;
        var tree = top.Subviews.OfType<TreePane>().Single();
        tree.FocusTree();
        var content = top.Subviews.OfType<ContentHost>().Single();

        UiActionTestDriver.ChooseShell(tree.Visible ? "Hide tree" : "Show tree");
        PumpMainLoop();
        top.LayoutSubviews();

        Assert.False(tree.Visible);
        Assert.Equal(0, content.Frame.X);

        // Toggling again restores the tree.
        top.SetFocus();
        UiActionTestDriver.ChooseShell(tree.Visible ? "Hide tree" : "Show tree");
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

    private static void LayoutChat(int width, int height)
    {
        TuiApplication.Top.Width = width;
        TuiApplication.Top.Height = height;
        for (var i = 0; i < 4; i++)
        {
            TuiApplication.Top.LayoutSubviews();
            PumpMainLoop(2);
        }
    }

    [Fact]
    public void Settled_composer_layout_does_not_post_another_no_op_layout_callback()
    {
        using var shell = CreateInitializedShell(); LayoutChat(130, 36);
        PumpMainLoop();
        typeof(View).GetMethod("OnLayoutComplete", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(shell.Chat.Root, [Activator.CreateInstance(typeof(View.LayoutEventArgs), nonPublic: true)]);
        var queued = (bool)typeof(ChatPage).GetField("_composerLayoutQueued", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(shell.Chat)!;
        Assert.False(queued);
    }

    [Fact]
    public void Native_style_layout_resize_keeps_the_transcript_scrollbar_at_the_followed_end()
    {
        using var shell = CreateInitializedShell(); LayoutChat(130, 36);
        shell.Chat.AddAssistantMessage(string.Join("\n\n", Enumerable.Range(0, 45).Select(i => "Paragraph " + i + " with enough text to wrap on narrow displays.")));
        PumpMainLoop();
        var transcript = Assert.Single(AllDescendants(shell.Chat.Root).OfType<TranscriptView>());
        transcript.MoveToEnd();
        LayoutChat(90, 28);
        var scrollbar = (ScrollBarView)typeof(ChatPage).GetField("_transcriptScrollBar", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(shell.Chat)!;
        Assert.True(transcript.IsScrolledToEnd()); Assert.Equal(transcript.TopRow, scrollbar.Position);
        transcript.SetTopRow(7);
        LayoutChat(130, 36);
        Assert.Equal(7, transcript.TopRow); Assert.Equal(7, scrollbar.Position);
    }

    [Theory]
    [InlineData(80, 24)]
    [InlineData(100, 24)]
    [InlineData(130, 36)]
    [InlineData(50, 20)]
    public void Chat_composer_starts_with_four_full_width_lines_and_actions_below_it(int width, int height)
    {
        var shell = CreateInitializedShell(); LayoutChat(width, height);
        var composer = Assert.Single(AllDescendants(shell.Chat.Root).OfType<ComposerView>());
        var send = Assert.Single(AllDescendants(shell.Chat.Root).OfType<Button>(), button => button.Text?.ToString() == "Send");
        var cancel = Assert.Single(AllDescendants(shell.Chat.Root).OfType<Button>(), button => button.Text?.ToString() == "Cancel");
        Assert.Equal(4, composer.Frame.Height);
        Assert.Equal(composer.SuperView.Bounds.Width - 1, composer.Frame.Right);
        Assert.True(send.Frame.Y >= composer.Frame.Bottom);
        Assert.Equal(send.Frame.Y, cancel.Frame.Y);
        Assert.True(cancel.Frame.Bottom <= composer.SuperView.Bounds.Height);
    }

    [Fact]
    public void Typing_without_a_height_change_repaints_the_composer_without_repainting_the_whole_terminal()
    {
        var shell = CreateInitializedShell(); LayoutChat(120, 36);
        var input = Assert.Single(AllDescendants(shell.Chat.Root).OfType<ComposerView>());
        input.SetFocus(); PumpMainLoop();
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
        var clear = typeof(View).GetMethod("ClearNeedsDisplay", flags)!;
        foreach (var view in AllDescendants(TuiApplication.Top).Prepend(TuiApplication.Top)) clear.Invoke(view, null);
        var args = new View.KeyEventEventArgs(new KeyEvent(Key.X, new KeyModifiers()));
        typeof(ChatPage).GetMethod("OnInputKeyPress", flags)!.Invoke(shell.Chat, [args]); PumpMainLoop();
        Assert.True(args.Handled); Assert.Equal("X", input.Text);
        var dirty = typeof(View).GetProperty("NeedDisplay", flags)!;
        Assert.Equal(new Rect(), (Rect)dirty.GetValue(TuiApplication.Top)!);
        Assert.NotEqual(new Rect(), (Rect)dirty.GetValue(input)!);
    }

    [Fact]
    public void Paused_stream_stops_its_redraw_timer_and_later_deltas_rearm_it()
    {
        var shell = CreateInitializedShell(); LayoutChat(120, 36);
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
        var tokenField = typeof(ChatPage).GetField("_streamUpdateTimerToken", flags)!;
        object? Token() => tokenField.GetValue(shell.Chat);
        void Tick()
        {
            var token = Token();
            Assert.NotNull(token);
            var callback = (Func<MainLoop, bool>)token.GetType().GetField("Callback", flags)!.GetValue(token)!;
            // Simulate MainLoop removing a one-shot timeout after its callback.
            Assert.False(callback(TuiApplication.MainLoop));
            TuiApplication.MainLoop.RemoveTimeout(token);
            Assert.Null(Token());
            PumpMainLoop();
        }
        shell.Chat.BeginAssistantStream();
        shell.Chat.AppendAssistantStream("first"); PumpMainLoop(1); Tick();
        var buffer = typeof(ChatPage).GetField("_streamingAssistantText", flags)!;
        Assert.Equal("first", buffer.GetValue(shell.Chat));
        var clear = typeof(View).GetMethod("ClearNeedsDisplay", flags)!;
        foreach (var view in AllDescendants(TuiApplication.Top).Prepend(TuiApplication.Top)) clear.Invoke(view, null);
        PumpMainLoop();
        Assert.Null(Token());
        Assert.Equal(new Rect(), (Rect)typeof(View).GetProperty("NeedDisplay", flags)!.GetValue(TuiApplication.Top)!);
        shell.Chat.AppendAssistantStream(" second"); PumpMainLoop(1); Tick();
        Assert.Equal("first second", buffer.GetValue(shell.Chat));
        var transcript = Assert.Single(AllDescendants(shell.Chat.Root).OfType<TranscriptView>());
        var entries = (System.Collections.Generic.List<TranscriptRenderEntry>)typeof(TranscriptView).GetField("_entries", flags)!.GetValue(transcript)!;
        Assert.Contains(entries, entry => entry.Text.Contains("first second", StringComparison.Ordinal));
        shell.Chat.CommitAssistantStream(null); PumpMainLoop();
        Assert.Null(Token()); Assert.Equal(string.Empty, buffer.GetValue(shell.Chat));
        shell.Chat.BeginAssistantStream(); shell.Chat.AppendAssistantStream("other"); PumpMainLoop(1); Tick();
        Assert.Equal("other", buffer.GetValue(shell.Chat));
        shell.Chat.ClearAssistantStream(); PumpMainLoop(); Assert.Null(Token());
    }

    [Fact]
    public void Busy_animation_invalidates_its_indicator_without_repainting_the_whole_terminal()
    {
        var shell = CreateInitializedShell(); LayoutChat(120, 36);
        shell.Chat.SetAssistantBusy(true); PumpMainLoop();
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
        var token = typeof(ChatPage).GetField("_busyPulseToken", flags)!.GetValue(shell.Chat)!;
        var callback = (Func<MainLoop, bool>)token.GetType().GetField("Callback", flags)!.GetValue(token)!;
        var indicator = Assert.Single(AllDescendants(shell.Chat.Root).OfType<ProgressBar>());
        var clear = typeof(View).GetMethod("ClearNeedsDisplay", flags)!;
        foreach (var view in AllDescendants(TuiApplication.Top).Prepend(TuiApplication.Top)) clear.Invoke(view, null);
        Assert.True(callback(TuiApplication.MainLoop));
        var dirty = typeof(View).GetProperty("NeedDisplay", flags)!;
        Assert.Equal(new Rect(), (Rect)dirty.GetValue(TuiApplication.Top)!);
        Assert.NotEqual(new Rect(), (Rect)dirty.GetValue(indicator)!);
        shell.Chat.SetAssistantBusy(false); PumpMainLoop();
    }

    [Fact]
    public void Chat_composer_grows_for_long_drafts_and_returns_to_four_lines_when_cleared()
    {
        var shell = CreateInitializedShell(); LayoutChat(130, 36);
        var composer = Assert.Single(AllDescendants(shell.Chat.Root).OfType<ComposerView>());
        composer.Text = string.Join('\n', Enumerable.Range(1, 12).Select(i => "Draft line " + i));
        composer.SetCursorIndex(composer.Text.Length); LayoutChat(130, 36);
        Assert.Equal(8, composer.Frame.Height);
        Assert.Equal(composer.Text.Length, composer.GetCursorIndex());
        var send = Assert.Single(AllDescendants(shell.Chat.Root).OfType<Button>(), button => button.Text?.ToString() == "Send");
        Assert.True(send.Frame.Y >= composer.Frame.Bottom);
        composer.Text = string.Empty; LayoutChat(130, 36);
        Assert.Equal(4, composer.Frame.Height);
    }

    [Fact]
    public void Short_terminal_with_queued_input_preserves_transcript_space_and_the_draft_on_resize()
    {
        var shell = CreateInitializedShell(); LayoutChat(130, 36);
        var composer = Assert.Single(AllDescendants(shell.Chat.Root).OfType<ComposerView>());
        shell.Chat.SetAssistantBusy(true); composer.Text = "queued message";
        var send = Assert.Single(AllDescendants(shell.Chat.Root).OfType<Button>(), button => button.Text?.ToString() == "Send");
        InvokeButtonClick(send);
        var draft = string.Join('\n', Enumerable.Repeat(new string('x', 100), 12));
        composer.Text = draft; composer.SetCursorIndex(draft.Length); LayoutChat(80, 20);
        var content = (View)typeof(ChatPage).GetField("_contentArea", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(shell.Chat)!;
        Assert.InRange(composer.Frame.Height, 1, 4);
        Assert.True(content.Frame.Height >= 6);
        Assert.Equal(draft, composer.Text); Assert.Equal(draft.Length, composer.GetCursorIndex());
        LayoutChat(130, 36);
        Assert.Equal(8, composer.Frame.Height); Assert.Equal(draft, composer.Text);
        Assert.True(send.Frame.Y >= composer.Frame.Bottom, $"send={send.Frame}, composer={composer.Frame}, parent={composer.SuperView.Bounds}");
        shell.Chat.SetAssistantBusy(false);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Composer_newline_shortcuts_edit_the_draft_and_plain_enter_sends_it(bool shiftEnter)
    {
        var shell = CreateInitializedShell(); var composer = Assert.Single(AllDescendants(shell.Chat.Root).OfType<ComposerView>());
        var read = shell.Chat.ReadLineAsync(); composer.Text = "first"; composer.SetCursorIndex(5);
        var key = shiftEnter ? Key.Enter | Key.ShiftMask : Key.J | Key.CtrlMask;
        var args = new View.KeyEventEventArgs(new KeyEvent(key, new KeyModifiers { Shift = shiftEnter, Ctrl = !shiftEnter }));
        var handler = typeof(ChatPage).GetMethod("OnInputKeyPress", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        handler.Invoke(shell.Chat, [args]); Assert.True(args.Handled); Assert.False(read.IsCompleted);
        composer.ReplaceSelection("second"); Assert.Equal("first\nsecond", composer.Text);
        handler.Invoke(shell.Chat, [new View.KeyEventEventArgs(new KeyEvent(Key.Enter, new KeyModifiers()))]);
        Assert.Equal("first\nsecond", await read.WaitAsync(TimeSpan.FromSeconds(2)));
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

    [Theory]
    [InlineData(Key.S, false, false)]
    [InlineData(Key.U, false, false)]
    [InlineData(Key.W, false, false)]
    [InlineData(Key.Y, false, false)]
    [InlineData(Key.Q, false, true)]
    [InlineData((Key)'q', false, true)]
    [InlineData(Key.Q, true, false)]
    public async Task Quit_shortcut_matches_the_control_letter_instead_of_overlapping_character_bits(Key letter, bool alt, bool quits)
    {
        var shell = CreateInitializedShell();
        var read = shell.Chat.ReadLineAsync(); PumpMainLoop();
        try
        {
            var key = letter | Key.CtrlMask | (alt ? Key.AltMask : 0);
            TuiApplication.Top.ProcessKey(new KeyEvent(key, new KeyModifiers { Ctrl = true, Alt = alt }));
            PumpMainLoop(); await Task.Delay(30);
            if (quits) Assert.Null(await read.WaitAsync(TimeSpan.FromSeconds(2)));
            else Assert.False(read.IsCompleted, $"Ctrl{(alt ? "+Alt" : "")}+{letter} ended the input loop.");
        }
        finally
        {
            shell.Chat.SignalInputLoopEnd();
            await read.WaitAsync(TimeSpan.FromSeconds(2));
        }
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
    public async Task Inline_page_prompt_owns_typing_before_shell_hotkeys()
    {
        using var shell = CreateInitializedShell();
        shell.Navigate("goals");
        PumpMainLoop();
        var waiting = shell.Goals.PromptForTextAsync("Project folder:");
        const string expected = "remote-path=a+b";
        foreach (var character in expected)
            TuiApplication.Top.ProcessKey(new KeyEvent((Key)character, new KeyModifiers()));
        TuiApplication.Top.ProcessKey(new KeyEvent(Key.Enter, new KeyModifiers()));
        Assert.Equal(expected, await waiting.WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public async Task Shell_disposal_completes_active_page_prompt_and_prevents_late_reopening()
    {
        var shell = CreateInitializedShell();
        shell.Navigate("goals");
        PumpMainLoop();
        var waiting = shell.Goals.PromptForTextAsync("Unanswered:");
        shell.Dispose();
        Assert.Null(await waiting.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Null(await shell.Goals.PromptForTextAsync("Late prompt:"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Inbox_action_keys_reach_the_page_and_help_blocks_actions_behind_it(bool dialogClosesDirectly)
    {
        using var shell = CreateInitializedShell();
        using var database = new ConfigDatabase(System.IO.Path.Combine(CliTestEnvironment.HomeDirectory, "inbox-keys-" + Guid.NewGuid().ToString("N") + ".db"));
        var service = new InboxService(database);
        var item = await service.AddAsync(new InboxItem { Message = "Keyboard action test", Title = "Unread alert" });
        shell.Inbox.Service = service;
        shell.Navigate("inbox"); PumpMainLoop();
        var list = shell.Inbox.Root.Subviews.OfType<ListView>().Single();
        WaitFor(() => list.Source?.ToList().Cast<PageListItem>().Any(row => row.Tag is InboxItem) == true);
        list.SelectedItem = 0; list.SetFocus();
        UiActionTestDriver.ChooseShell("Help"); PumpMainLoop();
        TuiApplication.Top.ProcessKey(new KeyEvent((Key)'m', new KeyModifiers())); PumpMainLoop();
        CompleteUiAction(shell.Inbox.ActionCompletion);
        Assert.Equal(InboxItemStatus.Unread, (await service.GetAsync(item.Id))!.Status);
        if (dialogClosesDirectly)
        {
            var help = (Dialog)typeof(AppShell).GetField("_helpDialog", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(shell)!;
            help.ProcessKey(new KeyEvent(Key.Esc, new KeyModifiers()));
        }
        else TuiApplication.Top.ProcessKey(new KeyEvent(Key.Esc, new KeyModifiers()));
        PumpMainLoop();
        Assert.True(list.HasFocus);
        UiActionTestDriver.TryAction(shell.Inbox, (Key)'m');
        CompleteUiAction(shell.Inbox.ActionCompletion);
        var read = (await service.GetAsync(item.Id))!.Status;
        Assert.True(read == InboxItemStatus.Read, $"Mark-read was not applied: status={read}, selected={list.SelectedItem}, footer={shell.Inbox.Root.Subviews.OfType<Label>().FirstOrDefault()?.Text}");
        UiActionTestDriver.TryAction(shell.Inbox, (Key)'a');
        CompleteUiAction(shell.Inbox.ActionCompletion);
        Assert.Equal(InboxItemStatus.Archived, (await service.GetAsync(item.Id))!.Status);
    }

    [Fact]
    public void Page_action_completion_waits_for_cleanup_and_busy_refusal_keeps_the_current_action()
    {
        var page = new HeldActionPage(); var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var nextCalls = 0;
        try
        {
            page.Start(async _ => { started.TrySetResult(); await release.Task; });
            CompleteUiAction(started.Task); var pending = page.ActionCompletion; Assert.False(pending.IsCompleted);
            page.Start(_ => { nextCalls++; return Task.CompletedTask; });
            Assert.Same(pending, page.ActionCompletion); Assert.Equal(0, nextCalls);
            release.TrySetResult(); CompleteUiAction(pending);
            page.Start(_ => { nextCalls++; return Task.CompletedTask; }); CompleteUiAction(page.ActionCompletion);
            Assert.Equal(1, nextCalls);
        }
        finally
        {
            release.TrySetResult();
            try { CompleteUiAction(page.ActionCompletion); }
            finally { page.SignalInputLoopEnd(); page.Root.Dispose(); }
        }
    }

    [Fact]
    public void ListPage_fallback_accepts_Escape_and_focused_Enter_but_ignores_character_actions()
    {
        var page = new TestListPage();
        var closed = false;
        page.CloseRequested += () => closed = true;
        TuiApplication.Top.Add(page.Root); TuiApplication.Top.LayoutSubviews();
        page.OnNavigatedTo();

        // Esc closes back to chat.
        var escArgs = new View.KeyEventEventArgs(new KeyEvent(Key.Esc, new KeyModifiers()));
        page.HandleGlobalKeyFallback(escArgs);
        Assert.True(escArgs.Handled);
        Assert.True(closed);

        // Character actions are available through the visible Actions menu.
        var refreshArgs = new View.KeyEventEventArgs(new KeyEvent((Key)'r', new KeyModifiers()));
        page.HandleGlobalKeyFallback(refreshArgs);
        Assert.False(refreshArgs.Handled);
        Assert.Empty(page.HandledKeys);

        var actionArgs = new View.KeyEventEventArgs(new KeyEvent((Key)'x', new KeyModifiers()));
        page.HandleGlobalKeyFallback(actionArgs);
        Assert.False(actionArgs.Handled);
        Assert.Empty(page.HandledKeys);
        page.FocusContent();
        var enter = new View.KeyEventEventArgs(new KeyEvent(Key.Enter, new KeyModifiers()));
        page.HandleGlobalKeyFallback(enter); Assert.True(enter.Handled); Assert.Contains("Enter", page.HandledKeys);
        page.SignalInputLoopEnd(); TuiApplication.Top.Remove(page.Root); page.Root.Dispose();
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

    private static void CompleteUiAction(Task task)
    {
        WaitFor(() => task.IsCompleted, attempts: 600);
        Assert.True(task.IsCompleted, "The page action did not complete while pumping the UI loop.");
        task.GetAwaiter().GetResult();
        PumpMainLoop();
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

    private sealed class HeldActionPage() : WorkspaceListPage("held", "Held")
    {
        internal void Start(Func<CancellationToken, Task> action) => RunAction(action);
        protected override Task<List<PageListItem>> BuildItemsAsync(CancellationToken refreshToken) => Task.FromResult(new List<PageListItem>());
    }

    private sealed class TestListPage : ListPageBase
    {
        public TestListPage()
            : base("test", "Test")
        {
        }

        public List<string> HandledKeys { get; } = [];

        protected override Task<List<PageListItem>> BuildItemsAsync(CancellationToken refreshToken)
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
