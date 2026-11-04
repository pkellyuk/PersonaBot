using System.Reflection;
using Automaton.Cli.Pages;
using Automaton.Cli.Shell;
using Terminal.Gui;
using Xunit;
using Tui = Terminal.Gui.Application;

namespace Automaton.Cli.Tests;

[Collection("Tui")]
public sealed class ModalPointerTests : IDisposable
{
    private readonly SynchronizationContext? _previous = SynchronizationContext.Current;
    private readonly AppShell _shell;
    private readonly Tui.RunState _run;

    public ModalPointerTests()
    {
        Tui.Init(new FakeDriver()); _shell = new(); _shell.InitializeUi();
        _run = Tui.Begin(Tui.Top); Pump();
        SynchronizationContext.SetSynchronizationContext(_previous);
    }

    public void Dispose()
    {
        Tui.UngrabMouse(); _shell.Dispose(); Tui.End(_run); Tui.Shutdown();
        SynchronizationContext.SetSynchronizationContext(_previous);
    }

    private static void Pump() { for (var i = 0; i < 6; i++) { Tui.Top.LayoutSubviews(); Tui.MainLoop.MainIteration(); } }
    private static IEnumerable<View> Find(View view) => view.Subviews.SelectMany(child => new[] { child }.Concat(Find(child)));
    private static void Click(Button button) { button.SetFocus(); button.ProcessKey(new(Key.Enter, new())); Pump(); }
    private static MouseEvent MouseAt(View view, MouseFlags flags)
    {
        var x = 1; var y = 0;
        for (var parent = view; parent != null; parent = parent.SuperView) { x += parent.Frame.X; y += parent.Frame.Y; }
        var mouse = new MouseEvent { X = x, Y = y, Flags = flags };
        // Use Terminal.Gui's driver dispatch, including hit testing, mouse
        // capture, root interception and normal widget/focus handling.
        typeof(Tui).GetMethod("ProcessMouseEvent", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [mouse]);
        Pump(); return mouse;
    }

    private TextField Search => Find(Tui.Top.Subviews.OfType<TreePane>().Single()).OfType<TextField>().Single();
    private Button Menu => Find(Tui.Top).OfType<Button>().Single(button => button.Text.ToString() == "Menu");
    private View Open(string kind)
    {
        switch (kind)
        {
            case "help": UiActionTestDriver.ChooseShell("Help"); break;
            case "attachments": UiActionTestDriver.ChooseShell("Chat attachments"); break;
            case "model":
                _shell.Chat.SetModelChoices([("one", "fixture-one"), ("two", "fixture-two")], "one");
                UiActionTestDriver.ChooseShell("Choose chat model"); break;
            case "compaction": _shell.Chat.SetCompactionInProgress(true); break;
            case "prompt": _shell.Navigate("goals"); Pump(); _ = _shell.Goals.PromptForTextAsync("Fixture name:"); break;
            case "page-actions":
                _shell.Navigate("goals"); Pump();
                Click(Find(_shell.Goals.Root).OfType<Button>().Single(button => button.Text.ToString() == "Actions")); break;
            case "tree": Click(Find(Tui.Top.Subviews.OfType<TreePane>().Single()).OfType<Button>().Single(button => button.Text.ToString() == "More")); break;
            default: Click(Menu); break;
        }
        Pump();
        if (_shell.Chat.ForegroundModalView is { } chat) return chat;
        if (kind is "prompt" or "page-actions") return _shell.Goals.ForegroundModalView!;
        if (kind == "tree") return Tui.Top.Subviews.OfType<TreePane>().Single().ActionsMenuView!;
        return Tui.Top.Subviews.OfType<Dialog>().Single(dialog => dialog.Visible);
    }

    [Theory]
    [InlineData("menu")]
    [InlineData("tree")]
    [InlineData("help")]
    [InlineData("model")]
    [InlineData("prompt")]
    [InlineData("page-actions")]
    [InlineData("compaction")]
    [InlineData("attachments")]
    public void Pointer_events_outside_foreground_overlay_do_not_move_focus_or_edit_search(string kind)
    {
        var modal = Open(kind); Assert.NotNull(modal); var before = Tui.Top.MostFocused;
        foreach (var flags in new[] { MouseFlags.Button1Pressed, MouseFlags.Button1Released,
            MouseFlags.Button1Clicked, MouseFlags.Button1DoubleClicked, MouseFlags.Button3Clicked,
            MouseFlags.WheeledDown, MouseFlags.ReportMousePosition })
        {
            Assert.True(MouseAt(Menu, flags).Handled);
            Assert.True(modal.HasFocus); Assert.Same(before, Tui.Top.MostFocused);
            Assert.Equal("", Search.Text.ToString());
        }
    }

    [Fact]
    public void Menu_close_receives_real_mouse_dispatch_and_background_typing_resumes()
    {
        var modal = Open("menu");
        var close = Find(modal).OfType<Button>().Single(button => button.Text.ToString() == "Close");
        Assert.False(MouseAt(close, MouseFlags.Button1Clicked).Handled);
        Assert.DoesNotContain(Tui.Top.Subviews, view => ReferenceEquals(view, modal));
        Assert.False(MouseAt(Search, MouseFlags.Button1Clicked).Handled); Assert.True(Search.HasFocus);
        Tui.Top.ProcessKey(new((Key)'a', new())); Assert.Equal("a", Search.Text.ToString());
    }

    [Theory]
    [InlineData("menu")]
    [InlineData("tree")]
    [InlineData("help")]
    [InlineData("model")]
    [InlineData("attachments")]
    [InlineData("prompt")]
    [InlineData("page-actions")]
    [InlineData("compaction")]
    public void Queued_chat_navigation_focus_does_not_steal_a_new_foreground_overlay(string kind)
    {
        _shell.Chat.FocusContent();
        var modal = Open(kind); Pump();
        Assert.True(modal.HasFocus, $"Queued chat focus escaped the {kind} overlay.");
        var focused = Tui.Top.MostFocused;
        Assert.NotNull(focused);
        Assert.True(ReferenceEquals(focused, modal) || Find(modal).Contains(focused));
    }

    [Theory]
    [InlineData("menu")]
    [InlineData("tree")]
    [InlineData("help")]
    [InlineData("model")]
    [InlineData("prompt")]
    [InlineData("page-actions")]
    [InlineData("compaction")]
    [InlineData("attachments")]
    public void Tab_and_reverse_Tab_remain_inside_the_foreground_overlay(string kind)
    {
        var modal = Open(kind);
        foreach (var key in new[] { Key.Tab, Key.BackTab })
            for (var i = 0; i < 30; i++)
            {
                Tui.Top.ProcessKey(new(key, new())); Pump();
                if (kind == "prompt") Assert.True(_shell.Goals.ContainsForegroundModalView(Tui.Top.MostFocused));
                else Assert.True(modal.HasFocus);
            }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Inline_prompt_buttons_remain_clickable_and_outside_click_retains_button_focus(bool accept)
    {
        _shell.Navigate("goals"); Pump();
        var answer = _shell.Goals.PromptForTextAsync("Pointer fixture:"); Pump();
        Find(_shell.Goals.Root).OfType<TextField>().Single().Text = "Retained value";
        var button = Find(_shell.Goals.Root).OfType<Button>().Single(item => item.Text.ToString() == (accept ? "OK" : "Cancel"));
        button.SetFocus(); Assert.True(MouseAt(Menu, MouseFlags.Button1Clicked).Handled); Assert.True(button.HasFocus);
        Assert.False(MouseAt(button, MouseFlags.Button1Clicked).Handled);
        Assert.Equal(accept ? "Retained value" : null, await answer.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.False(_shell.Goals.HasActiveDialog);
    }

    [Theory]
    [InlineData("OK")]
    [InlineData("Cancel")]
    public async Task Reopened_prompt_clears_detached_button_focus_and_Tab_moves_to_only_one_control(string priorButton)
    {
        _shell.Navigate("goals"); Pump();
        for (var repeat = 0; repeat < 3; repeat++)
        {
            var answer = _shell.Goals.PromptForTextAsync("Repeated focus fixture:"); Pump();
            var field = Find(_shell.Goals.Root).OfType<TextField>().Single();
            var buttons = Find(_shell.Goals.Root).OfType<Button>().Where(button => button.Text.ToString() is "OK" or "Cancel").ToArray();
            Assert.True(field.HasFocus);
            Assert.All(buttons, button => Assert.False(button.HasFocus));
            _shell.Goals.HandleDialogKeys(new(new KeyEvent(Key.Tab, new()))); Pump();
            Assert.False(field.HasFocus);
            Assert.True(buttons.Single(button => button.Text.ToString() == "OK").HasFocus);
            Assert.False(buttons.Single(button => button.Text.ToString() == "Cancel").HasFocus);
            var selected = buttons.Single(button => button.Text.ToString() == priorButton);
            selected.SetFocus();
            _shell.Goals.HandleDialogKeys(new(new KeyEvent(Key.Enter, new()))); Pump();
            await answer.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.All(buttons, button => Assert.False(button.HasFocus));
        }
    }

    [Fact]
    public void Driver_dispatch_demonstrates_background_focus_leak_when_shell_filter_is_removed()
    {
        var modal = Open("menu");
        var filter = Tui.RootMouseEvent.GetInvocationList().Cast<Action<MouseEvent>>().Single(handler => ReferenceEquals(handler.Target, _shell));
        Tui.RootMouseEvent -= filter;
        try
        {
            MouseAt(Search, MouseFlags.Button1Clicked);
            Assert.True(Search.HasFocus); Assert.False(modal.HasFocus);
        }
        finally { Tui.RootMouseEvent += filter; }
        Assert.True(MouseAt(Menu, MouseFlags.Button1Clicked).Handled); Assert.True(modal.HasFocus);
    }

    [Fact]
    public void Background_drag_capture_cannot_route_into_old_widget_after_overlay_opens()
    {
        var modal = Open("menu"); Tui.GrabMouse(Search);
        var close = Find(modal).OfType<Button>().Single(button => button.Text.ToString() == "Close");
        Assert.True(MouseAt(close, MouseFlags.Button1Released).Handled);
        Assert.Null(Tui.MouseGrabView); Assert.True(modal.HasFocus); Assert.NotNull(modal.SuperView);
        MouseAt(close, MouseFlags.Button1Clicked); Assert.Null(modal.SuperView);
    }

    [Fact]
    public void Foreground_drag_receives_outside_release_without_falling_through_to_background()
    {
        var modal = Open("menu"); var drag = new DragProbe { X = 1, Y = 1, Width = 2, Height = 1, CanFocus = true };
        modal.Add(drag); modal.LayoutSubviews(); drag.SetFocus(); Tui.GrabMouse(drag);
        Assert.True(MouseAt(Search, MouseFlags.Button1Released).Handled);
        Assert.Equal(MouseFlags.Button1Released, drag.Received!.Flags);
        Assert.Same(drag, drag.Received.View); Assert.Null(Tui.MouseGrabView);
        Assert.True(drag.HasFocus); Assert.False(Search.HasFocus); Assert.True(modal.HasFocus);
    }

    private sealed class DragProbe : View
    {
        internal MouseEvent? Received;
        public override bool MouseEvent(MouseEvent mouse)
        {
            Received = mouse;
            if (mouse.Flags.HasFlag(MouseFlags.Button1Released)) Tui.UngrabMouse();
            return false;
        }
    }

    [Fact]
    public async Task New_permission_prompt_blocks_pointer_access_to_an_older_menu()
    {
        var old = Open("menu");
        var permission = _shell.Chat.RequestPermissionAsync("Offline pointer fixture?");
        for (var i = 0; i < 600 && _shell.Chat.ForegroundModalView == null; i++) { Pump(); Thread.Sleep(5); }
        var modal = _shell.Chat.ForegroundModalView; Assert.NotNull(modal);
        var choose = Find(old).OfType<Button>().Single(button => button.Text.ToString() == "Choose");
        Assert.True(MouseAt(choose, MouseFlags.Button1Clicked).Handled);
        Assert.NotNull(old.SuperView); Assert.False(permission.IsCompleted); Assert.True(modal.HasFocus);
        var deny = Find(modal).OfType<Button>().Single(button => button.Text.ToString() == "Deny");
        Assert.False(MouseAt(deny, MouseFlags.Button1Clicked).Handled);
        Assert.False(await permission.WaitAsync(TimeSpan.FromSeconds(3))); Pump();
        Assert.Same(old, Tui.Top.Subviews.OfType<ShellActionMenu>().Single());
        MouseAt(Find(old).OfType<Button>().Single(button => button.Text.ToString() == "Close"), MouseFlags.Button1Clicked);
        Assert.Null(old.SuperView);
    }

    [Fact]
    public void Nested_native_modal_owns_its_pointer_dispatch_even_with_shell_overlay_present()
    {
        Open("menu"); var called = 0; var accept = new Button("Native OK"); accept.Clicked += () => called++;
        using var dialog = new Dialog("Native settings fixture", 50, 12, accept);
        var native = Tui.Begin(dialog);
        try
        {
            dialog.LayoutSubviews();
            Assert.False(MouseAt(accept, MouseFlags.Button1Clicked).Handled); Assert.Equal(1, called);
        }
        finally { Tui.End(native); }
    }

    [Fact]
    public void Disposing_shell_removes_only_its_pointer_subscription()
    {
        Action<MouseEvent> observer = _ => { };
        Tui.RootMouseEvent += observer;
        _shell.Dispose();
        Assert.Contains(observer, Tui.RootMouseEvent.GetInvocationList());
        Assert.DoesNotContain(Tui.RootMouseEvent.GetInvocationList(), handler => ReferenceEquals(handler.Target, _shell));
        Tui.RootMouseEvent -= observer;
    }
}
