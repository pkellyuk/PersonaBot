using System.Reflection;
using Automaton.Cli.Shell;
using Automaton.Core.Interfaces;
using Terminal.Gui;
using Xunit;
using Tui = Terminal.Gui.Application;

namespace Automaton.Cli.Tests;

[Collection("Tui")]
public sealed class PagePromptNativeDispatchTests : IDisposable
{
    private readonly SynchronizationContext? _previous = SynchronizationContext.Current;
    private readonly AppShell _shell;
    private readonly Tui.RunState _run;

    public PagePromptNativeDispatchTests()
    {
        Tui.Init(new FakeDriver());
        _shell = new(); _shell.SetTheme("Grape"); _shell.InitializeUi();
        _run = Tui.Begin(Tui.Top); Pump();
        SynchronizationContext.SetSynchronizationContext(_previous);
    }

    public void Dispose()
    {
        _shell.Dispose(); Tui.End(_run); Tui.Shutdown();
        SynchronizationContext.SetSynchronizationContext(_previous);
    }

    private static void Pump()
    {
        for (var i = 0; i < 6; i++) { Tui.Top.LayoutSubviews(); Tui.MainLoop.MainIteration(); }
    }

    private static void Press(Key key)
    {
        typeof(Tui).GetMethod("ProcessKeyEvent", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [new KeyEvent(key, new())]);
        Pump();
    }

    [Theory]
    [InlineData(Key.Tab, true)]
    [InlineData(Key.Tab, false)]
    [InlineData(Key.I | Key.CtrlMask, true)]
    [InlineData(Key.I | Key.CtrlMask, false)]
    public async Task Native_dispatch_tabs_to_prompt_buttons_and_accepts_or_cancels(Key forward, bool accept)
    {
        _shell.Navigate("projects"); Pump();
        var result = _shell.Projects.PromptForTextAsync("Existing project folder:"); Pump();
        var field = _shell.Projects.Root.Subviews.OfType<TextField>().Single();
        field.Text = "A project folder α 😀";
        Assert.True(field.HasFocus);
        var ok = _shell.Projects.Root.Subviews.OfType<Button>().Single(button => button.Text.ToString() == "OK");
        var cancel = _shell.Projects.Root.Subviews.OfType<Button>().Single(button => button.Text.ToString() == "Cancel");
        Press(forward); Assert.True(ok.HasFocus);
        Tui.Refresh();
        var x = 2; var y = 0;
        for (View? view = ok; view != null; view = view.SuperView) { x += view.Frame.X; y += view.Frame.Y; }
        Assert.Equal((int)Colors.Dialog.Focus, Tui.Driver.Contents[y, x, 1]);
        if (!accept) { Press(forward); Assert.True(cancel.HasFocus); }
        Press(Key.Enter);
        Assert.Equal(accept ? "A project folder α 😀" : null, await result.WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [Theory]
    [InlineData(Key.BackTab)]
    [InlineData(Key.BackTab | Key.ShiftMask)]
    [InlineData(Key.Tab | Key.ShiftMask)]
    public async Task Reverse_tab_aliases_reach_Cancel_without_submitting_text(Key reverse)
    {
        _shell.Navigate("projects"); Pump();
        var result = _shell.Projects.PromptForTextAsync("Fixture folder:"); Pump();
        Press(reverse);
        Assert.True(_shell.Projects.Root.Subviews.OfType<Button>().Single(button => button.Text.ToString() == "Cancel").HasFocus);
        Press(Key.Enter); Assert.Null(await result.WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [Theory]
    [InlineData(Key.Tab)]
    [InlineData(Key.I | Key.CtrlMask)]
    [InlineData(Key.BackTab | Key.ShiftMask)]
    public void Compaction_keeps_Tab_aliases_on_its_Stop_button(Key tab)
    {
        _shell.Chat.SetCompactionInProgress(true); Pump();
        var modal = _shell.Chat.ForegroundModalView!;
        for (var i = 0; i < 5; i++) { Press(tab); Assert.True(modal.HasFocus); }
        _shell.Chat.SetCompactionInProgress(false); Pump();
    }

    [Theory]
    [InlineData(50, Key.Tab)]
    [InlineData(80, Key.Tab)]
    [InlineData(120, Key.Tab)]
    [InlineData(50, Key.I | Key.CtrlMask)]
    [InlineData(80, Key.I | Key.CtrlMask)]
    [InlineData(120, Key.I | Key.CtrlMask)]
    public async Task Native_hotkey_dispatch_checks_both_question_choices_before_Submit(int width, Key tab)
    {
        Tui.Top.Width = width; Tui.Top.Height = 36; Pump();
        using var stop = new CancellationTokenSource();
        _shell.Chat.SetAssistantBusy(true);
        var answer = _shell.Chat.RequestQuestionAsync(new QuestionRequest
        {
            Question = "Select both fixture targets", MultiSelect = true,
            Options = [new() { Label = "Linux" }, new() { Label = "Windows" }]
        }, stop.Token);
        try
        {
            for (var i = 0; i < 500 && _shell.Chat.ForegroundModalView == null; i++) { Pump(); Thread.Sleep(1); }
            var modal = _shell.Chat.ForegroundModalView!;
            static IEnumerable<View> Children(View root) => root.Subviews.SelectMany(child => new[] { child }.Concat(Children(child)));
            var boxes = Children(modal).OfType<CheckBox>().ToArray(); Assert.Equal(2, boxes.Length);
            foreach (var box in boxes)
            {
                for (var i = 0; i < 30 && !box.HasFocus; i++) Press(tab);
                Assert.Same(box, Tui.Top.MostFocused);
                Thread.Sleep(200); Pump(); Tui.Refresh();
                Press(Key.Enter);
                Assert.True(box.Checked); Assert.False(answer.IsCompleted);
            }
            var submit = Children(modal).OfType<Button>().Single(button => button.Text.ToString() == "Submit");
            for (var i = 0; i < 30 && !submit.HasFocus; i++) Press(tab);
            Assert.Same(submit, Tui.Top.MostFocused); Press(Key.Enter);
            Assert.Equal(new[] { "Linux", "Windows" }, (await answer.WaitAsync(TimeSpan.FromSeconds(3))).SelectedOptions);
        }
        finally
        {
            stop.Cancel();
            try { await answer; } catch (OperationCanceledException) { }
            _shell.Chat.SetAssistantBusy(false); Pump();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Background_model_choices_refresh_preserves_the_focused_question_choice(bool empty)
    {
        static IEnumerable<View> Children(View root) => root.Subviews.SelectMany(child => new[] { child }.Concat(Children(child)));
        _shell.Chat.SetModelChoices(empty ? [] : [("fixture", "first")], "fixture"); Pump();
        using var stop = new CancellationTokenSource();
        var answer = _shell.Chat.RequestQuestionAsync(new QuestionRequest
        {
            Question = "Keep choice focus", MultiSelect = true,
            Options = [new() { Label = "Linux" }, new() { Label = "Windows" }]
        }, stop.Token);
        try
        {
            for (var i = 0; i < 500 && _shell.Chat.ForegroundModalView == null; i++) { Pump(); Thread.Sleep(1); }
            var target = Children(_shell.Chat.ForegroundModalView!).OfType<CheckBox>().Last();
            for (var i = 0; i < 30 && !target.HasFocus; i++) Press(Key.Tab);
            Assert.Same(target, Tui.Top.MostFocused);
            _shell.Chat.SetModelChoices(empty ? [] : [("fixture", "updated")], "fixture"); Pump();
            Assert.Same(target, Tui.Top.MostFocused);
            Press(Key.Enter); Assert.True(target.Checked); Assert.False(answer.IsCompleted);
        }
        finally
        {
            stop.Cancel();
            try { await answer; } catch (OperationCanceledException) { }
            Pump();
        }
    }

    private static IEnumerable<View> AllViews(View root) => root.Subviews.SelectMany(child => new[] { child }.Concat(AllViews(child)));
    private FrameView MessageFrame => AllViews(_shell.Chat.Root).OfType<FrameView>().Single(frame => frame.Title.ToString() == "Message");
    private static bool Within(View parent, View? view)
    {
        for (; view != null; view = view.SuperView) if (ReferenceEquals(parent, view)) return true;
        return false;
    }

    [Fact]
    public void Disabled_composer_has_no_empty_frame_Tab_stop()
    {
        _shell.Chat.SetModelChoices([]); _shell.Chat.SetPeerSelectionRequired(true); Pump();
        for (var i = 0; i < 20; i++)
        {
            Assert.False(Within(MessageFrame, Tui.Top.MostFocused), "Tab entered a Message frame with no enabled control.");
            Press(Key.Tab);
        }
    }

    [Fact]
    public void Composer_returns_to_Tab_order_when_peer_selection_finishes()
    {
        _shell.Chat.SetPeerSelectionRequired(true); Pump();
        Assert.False(MessageFrame.TabStop);
        _shell.Chat.SetPeerSelectionRequired(false); Pump();
        var editor = AllViews(MessageFrame).OfType<Automaton.Cli.Widgets.ComposerView>().Single();
        for (var i = 0; i < 20 && !editor.HasFocus; i++) Press(Key.Tab);
        Assert.True(MessageFrame.TabStop); Assert.True(editor.HasFocus);
    }

    [Fact]
    public void Busy_cancel_remains_Tab_reachable_when_composer_input_is_disabled()
    {
        using var cancellation = new CancellationTokenSource();
        _shell.Chat.SetPeerSelectionRequired(true); _shell.Chat.SetModelCancellation(cancellation);
        _shell.Chat.SetAssistantBusy(true); Pump();
        var cancel = AllViews(MessageFrame).OfType<Button>().Single(button => button.Text.ToString() == "Cancel");
        for (var i = 0; i < 20 && !cancel.HasFocus; i++) Press(Key.Tab);
        Assert.True(cancel.HasFocus); Assert.True(MessageFrame.TabStop);
        _shell.Chat.SetAssistantBusy(false); Pump();
        Assert.False(MessageFrame.TabStop);
    }

    [Theory]
    [InlineData("Grape")]
    [InlineData("Ocean")]
    [InlineData("Light")]
    public void Model_label_visibly_tracks_keyboard_focus_and_clears_after_Tab(string theme)
    {
        _shell.SetTheme(theme);
        _shell.Chat.SetModelChoices([("fixture", "pty-model")], "fixture"); Pump();
        var selector = AllViews(MessageFrame).OfType<ComboBox>().Single();
        var label = AllViews(MessageFrame).OfType<Label>().Single(view => view.Text.ToString() == "Model:");
        var unfocused = label.GetNormalColor();
        Assert.NotEqual(label.GetFocusColor(), unfocused);
        selector.SetFocus(); Pump(); Tui.Refresh();
        Assert.True(selector.HasFocus);
        Assert.Equal(label.GetFocusColor(), label.GetNormalColor());
        Press(Key.Tab); Tui.Refresh();
        Assert.False(selector.HasFocus);
        Assert.Equal(unfocused, label.GetNormalColor());
    }

}
