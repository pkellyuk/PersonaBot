using System.Reflection;
using Automaton.Cli.Pages;
using Automaton.Cli.Services;
using Automaton.Cli.Shell;
using Automaton.Cli.Widgets;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Terminal.Gui;
using Xunit;
using Tui = Terminal.Gui.Application;

namespace Automaton.Cli.Tests;

[Collection("Tui")]
public sealed class ControlNavigationTests : IDisposable
{
    private readonly SynchronizationContext? _previous = SynchronizationContext.Current;
    private readonly AppShell _shell;
    private readonly List<string> _projects = [];
    public ControlNavigationTests() { Tui.Init(new FakeDriver()); _shell = new(); _shell.InitializeUi(); Pump(); SynchronizationContext.SetSynchronizationContext(_previous); }
    public void Dispose() { _shell.Dispose(); foreach (var project in _projects) ConfigDatabase.Instance.DeleteProject(project); Tui.Shutdown(); SynchronizationContext.SetSynchronizationContext(_previous); }
    private static void Pump() { for (var i = 0; i < 6; i++) { Tui.Top.LayoutSubviews(); Tui.MainLoop.MainIteration(); } }
    private static void Until(Func<bool> ready) { for (var i = 0; i < 600 && !ready(); i++) { Pump(); Thread.Sleep(5); } Assert.True(ready()); }
    private static IEnumerable<View> Find(View view) => view.Subviews.SelectMany(child => new[] { child }.Concat(Find(child)));
    private static void Press(Key key) { Tui.Top.ProcessKey(new(key, new())); Pump(); }
    private static T Field<T>(object value, string name)
    {
        for (var type = value.GetType(); type != null; type = type.BaseType)
            if (type.GetField(name, BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly) is { } field) return (T)field.GetValue(value)!;
        throw new MissingFieldException(name);
    }
    private static void InvokeClick(Button button) => ((Action)typeof(Button).GetField("Clicked", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)!.GetValue(button)!)();
    private (string Id, string Folder) Project()
    {
        var id = Guid.NewGuid().ToString(); _projects.Add(id);
        var folder = Directory.CreateDirectory(Path.Combine(CliTestEnvironment.HomeDirectory, "control-" + id)).FullName;
        ConfigDatabase.Instance.SaveProject(id, "Control fixture", folder); return (id, folder);
    }

    [Fact]
    public void Bare_tree_characters_do_not_create_chats_resize_hide_or_change_chat_modes()
    {
        var project = Project(); var pane = Tui.Top.Subviews.OfType<TreePane>().Single(); pane.Refresh();
        var tree = Field<TreeView<ProjectsTreeItem>>(pane, "_tree"); var nodes = Field<List<ProjectsTreeItem>>(pane, "_nodes");
        void Expand(IEnumerable<ProjectsTreeItem> items) { foreach (var item in items) { tree.Expand(item); Expand(item.Children); } }
        Expand(nodes); var node = ShellTreeModel.FindNode(nodes, "project:" + project.Id)!;
        var activations = 0; pane.NodeActivated += _ => activations++;
        _shell.Chat.SetModelChoices([("one", "model-one"), ("two", "model-two")], "one"); Pump();
        var width = pane.Frame.Width;
        foreach (var character in "nrpamet-+?") { tree.GoTo(node); tree.SetFocus(); Press((Key)character); }
        Assert.Equal(0, activations); Assert.True(pane.Visible); Assert.Equal(width, pane.Frame.Width);
        Assert.False(_shell.Chat.FullPermissionMode); Assert.False(_shell.Chat.HasModalUi);
        Assert.Empty(Tui.Top.Subviews.OfType<ShellActionMenu>());
    }

    [Fact]
    public void Page_characters_do_not_run_actions_but_the_visible_menu_still_creates_a_prompt()
    {
        var project = Project(); var service = new CliGoalService(); var goal = service.Create(project.Id, "Untouched goal", project.Folder);
        _shell.Goals.SetProject(project.Id); _shell.Navigate("goals"); Pump();
        var list = Find(_shell.Goals.Root).OfType<ListView>().Single(); Until(() => list.Source?.Count > 0);
        var original = _shell.Goals.ActionCompletion;
        list.SetFocus(); foreach (var character in "nxdafk") Press((Key)character);
        Assert.Same(original, _shell.Goals.ActionCompletion); Assert.False(_shell.Goals.HasActiveDialog);
        Assert.Equal(goal.Id, service.Goal(project.Id, goal.Id).Id);
        Until(() => list.Source.ToList().Cast<PageListItem>().Any(row => row.Text.Contains("Untouched goal")));
        list.SetFocus(); Press(Key.Enter); Until(() => _shell.Goals.HasActiveDialog);
        Assert.Contains(Find(_shell.Goals.Root).OfType<TextView>(), view => view.Text.ToString()!.Contains("Untouched goal"));
        Press(Key.Esc);
        Assert.True(UiActionTestDriver.TryAction(_shell.Goals, (Key)'n')); Pump(); Assert.True(_shell.Goals.HasActiveDialog);
        Press(Key.Esc); Until(() => _shell.Goals.ActionCompletion.IsCompleted);
        Assert.Single(service.List(project.Id));
    }

    [Theory]
    [InlineData("calendar")]
    [InlineData("inbox")]
    public async Task Enter_opens_selected_calendar_and_inbox_details(string id)
    {
        var title = "Enter details " + Guid.NewGuid().ToString("N");
        if (id == "calendar")
        {
            var service = new CalendarService();
            await service.CreateTaskAsync(new CalendarTask { Title = title, DueDate = new DateTime(2099, 1, 1) });
            _shell.Calendar.Service = service;
        }
        else
        {
            var service = new InboxService(); await service.AddAsync(new InboxItem { Title = title, Message = title }); _shell.Inbox.Service = service;
        }
        _shell.Navigate(id); Pump();
        var page = (WorkspaceListPage)Tui.Top.Subviews.OfType<ContentHost>().Single().Current!;
        var list = Find(page.Root).OfType<ListView>().Single();
        Until(() => list.Source?.ToList().Cast<PageListItem>().Any(row => row.Text.Contains(title)) == true);
        list.SelectedItem = list.Source.ToList().Cast<PageListItem>().ToList().FindIndex(row => row.Text.Contains(title)); list.SetFocus();
        Press(Key.Enter); Until(() => page.HasActiveDialog);
        Assert.Contains(Find(page.Root).OfType<TextView>(), view => view.Text.ToString()!.Contains(title));
        Press(Key.Esc); Until(() => page.ActionCompletion.IsCompleted);
    }

    [Fact]
    public async Task Reasoning_effort_is_accessible_through_the_visible_menu()
    {
        var called = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var count = 0;
        _shell.Chat.SetReasoningEffortCycleHandler(() => { Interlocked.Increment(ref count); called.TrySetResult(); return Task.CompletedTask; });
        _shell.Navigate("devices"); Pump(); UiActionTestDriver.ChooseShell("Cycle reasoning level"); Pump();
        await called.Task.WaitAsync(TimeSpan.FromSeconds(3)); Assert.Equal(1, count);
        Assert.Equal("chat", Tui.Top.Subviews.OfType<ContentHost>().Single().Current!.Id);
    }

    [Fact]
    public void Model_picker_Escape_closes_only_the_picker_and_preserves_the_running_turn()
    {
        using var cancellation = new CancellationTokenSource();
        _shell.Chat.SetModelChoices([("one", "model-one"), ("two", "model-two")], "one");
        _shell.Chat.SetModelCancellation(cancellation); _shell.Chat.SetAssistantBusy(true); Pump();
        UiActionTestDriver.ChooseShell("Choose chat model"); Pump(); Assert.True(_shell.Chat.HasModalUi);
        Press(Key.Esc); Assert.False(_shell.Chat.HasModalUi); Assert.False(cancellation.IsCancellationRequested);
        Assert.True(Find(_shell.Chat.Root).OfType<ComposerView>().Single().HasFocus);
    }

    [Theory]
    [InlineData("menu")]
    [InlineData("help")]
    [InlineData("page-prompt")]
    [InlineData("model-picker")]
    public void Background_send_cancel_and_model_callbacks_are_blocked_while_an_overlay_is_open(string overlay)
    {
        using var cancellation = new CancellationTokenSource(); var modelCalls = 0;
        _shell.Chat.SetModelPickerHandler(_ => { Interlocked.Increment(ref modelCalls); return Task.CompletedTask; });
        _shell.Chat.SetModelChoices([("one", "model-one"), ("two", "model-two")], "one");
        _shell.Chat.SetModelCancellation(cancellation); _shell.Chat.SetAssistantBusy(true); Pump();
        var composer = Find(_shell.Chat.Root).OfType<ComposerView>().Single(); composer.Text = "Retain the draft";
        var selector = Find(_shell.Chat.Root).OfType<ComboBox>().Single();
        if (overlay == "help") { UiActionTestDriver.ChooseShell("Help"); Pump(); }
        else if (overlay == "model-picker") { UiActionTestDriver.ChooseShell("Choose chat model"); Pump(); }
        else if (overlay == "page-prompt") { _shell.Navigate("goals"); Pump(); _ = _shell.Goals.PromptForTextAsync("A foreground prompt:"); Pump(); }
        else InvokeClick(Find(Tui.Top).OfType<Button>().Single(button => button.Text.ToString() == "Menu"));
        InvokeClick(Find(_shell.Chat.Root).OfType<Button>().Single(button => button.Text.ToString() == "Send"));
        InvokeClick(Find(_shell.Chat.Root).OfType<Button>().Single(button => button.Text.ToString() == "Cancel"));
        ((Action<ListViewItemEventArgs>)typeof(ComboBox).GetField("SelectedItemChanged", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)!.GetValue(selector)!)
            (new(1, "two — model-two"));
        Pump(); Assert.False(cancellation.IsCancellationRequested); Assert.Equal(0, modelCalls);
        Assert.Equal("Retain the draft", composer.Text); Assert.False(_shell.Chat.TryDequeueQueuedInput(out _)); Assert.Contains("one", selector.Text.ToString());
        Press(Key.Esc); _shell.Navigate("chat"); Pump();
        InvokeClick(Find(_shell.Chat.Root).OfType<Button>().Single(button => button.Text.ToString() == "Cancel"));
        Assert.True(cancellation.IsCancellationRequested);
    }

    [Theory]
    [InlineData(50, false)]
    [InlineData(50, true)]
    [InlineData(80, false)]
    [InlineData(80, true)]
    public async Task Permission_Stop_turn_is_Tab_reachable_and_fits_narrow_screens(int width, bool allowFull)
    {
        Tui.Top.Width = width; Tui.Top.Height = 20; Pump(); using var cancellation = new CancellationTokenSource();
        _shell.Chat.SetModelCancellation(cancellation); _shell.Chat.SetAssistantBusy(true); Pump();
        var permission = _shell.Chat.RequestPermissionAsync("Run the fixture command?", allowAutoApproval: allowFull);
        Until(() => Tui.Top.Subviews.OfType<Dialog>().Any(dialog => dialog.Title.ToString() == "Permission Request"));
        var dialog = Tui.Top.Subviews.OfType<Dialog>().Single(item => item.Title.ToString() == "Permission Request");
        var stop = Find(dialog).OfType<Button>().Single(button => button.Text.ToString() == "Stop turn"); Pump();
        foreach (var button in Find(dialog).OfType<Button>())
        {
            Assert.True(button.Frame.Right <= button.SuperView!.Bounds.Width); Assert.True(button.Frame.Bottom <= button.SuperView.Bounds.Height);
        }
        for (var i = 0; i < 40 && !stop.HasFocus; i++) Press(Key.Tab);
        Assert.True(stop.HasFocus); Press(Key.Enter);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => permission.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.True(cancellation.IsCancellationRequested); Assert.False(_shell.Chat.FullPermissionMode);
        Until(() => !_shell.Chat.HasModalUi);
    }

    [Fact]
    public async Task Permission_Stop_turn_keeps_the_captured_turn_owner()
    {
        using var original = new CancellationTokenSource(); using var next = new CancellationTokenSource();
        _shell.Chat.SetModelCancellation(original); var permission = _shell.Chat.RequestPermissionAsync("Fixture ownership?");
        Until(() => Tui.Top.Subviews.OfType<Dialog>().Any(dialog => dialog.Title.ToString() == "Permission Request"));
        var dialog = Tui.Top.Subviews.OfType<Dialog>().Single(item => item.Title.ToString() == "Permission Request");
        _shell.Chat.SetModelCancellation(next);
        InvokeClick(Find(dialog).OfType<Button>().Single(button => button.Text.ToString() == "Stop turn"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => permission.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.True(original.IsCancellationRequested); Assert.False(next.IsCancellationRequested);
    }

    [Theory]
    [InlineData(50)]
    [InlineData(80)]
    public void Compaction_Stop_turn_is_a_visible_Enter_action(int width)
    {
        Tui.Top.Width = width; Tui.Top.Height = 20; Pump(); using var cancellation = new CancellationTokenSource();
        _shell.Chat.SetModelCancellation(cancellation); _shell.Chat.SetAssistantBusy(true); _shell.Chat.SetCompactionInProgress(true); Pump();
        var dialog = Tui.Top.Subviews.OfType<Dialog>().Single(item => item.Title.ToString() == "Compaction");
        Assert.True(dialog.Visible); Assert.True(dialog.Frame.Width <= width);
        var stop = Find(dialog).OfType<Button>().Single(button => button.Text.ToString() == "Stop turn");
        Assert.True(stop.Frame.Bottom <= stop.SuperView!.Bounds.Height); Assert.True(stop.Frame.Right <= stop.SuperView.Bounds.Width);
        for (var i = 0; i < 20 && !stop.HasFocus; i++) Press(Key.Tab);
        Assert.True(stop.HasFocus); Press(Key.Enter); Assert.True(cancellation.IsCancellationRequested);
        Assert.Contains(Find(dialog).OfType<Label>(), label => label.Text.ToString()!.Contains("Stopping compaction"));
        _shell.Chat.SetCompactionInProgress(false); Pump(); Assert.False(dialog.Visible);
    }

    [Theory]
    [InlineData(50, false)]
    [InlineData(50, true)]
    [InlineData(80, false)]
    [InlineData(80, true)]
    public async Task Question_choices_use_Tab_arrows_and_Enter_before_explicit_Submit(int width, bool multiple)
    {
        Tui.Top.Width = width; Tui.Top.Height = 20; Pump();
        var waiting = _shell.Chat.RequestQuestionAsync(new QuestionRequest
        {
            Question = "Choose test targets", MultiSelect = multiple,
            Options = [new() { Label = "Linux" }, new() { Label = "Windows" }]
        });
        Until(() => Tui.Top.Subviews.OfType<Dialog>().Any(item => item.Title.ToString() == "Question"));
        var dialog = Tui.Top.Subviews.OfType<Dialog>().Single(item => item.Title.ToString() == "Question");
        var controls = Find(dialog).ToArray();
        View first = multiple ? controls.OfType<CheckBox>().First() : controls.OfType<RadioGroup>().Single();
        for (var i = 0; i < 40 && !first.HasFocus; i++) Press(Key.Tab);
        Assert.True(first.HasFocus);
        if (multiple)
        {
            Press(Key.Enter);
            Assert.True(((CheckBox)first).Checked); Assert.False(waiting.IsCompleted);
            var second = controls.OfType<CheckBox>().Skip(1).Single();
            for (var i = 0; i < 40 && !second.HasFocus; i++) Press(Key.Tab);
            Assert.True(second.HasFocus); Press(Key.Enter);
            Assert.True(second.Checked); Assert.False(waiting.IsCompleted);
        }
        else
        {
            Press(Key.CursorDown); Press(Key.CursorDown); Press(Key.Enter);
            Assert.Equal(1, ((RadioGroup)first).SelectedItem); Assert.False(waiting.IsCompleted);
        }
        var submit = controls.OfType<Button>().Single(button => button.Text.ToString() == "Submit");
        for (var i = 0; i < 40 && !submit.HasFocus; i++) Press(Key.Tab);
        Assert.True(submit.HasFocus); Press(Key.Enter);
        var answer = await waiting.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(multiple ? new[] { "Linux", "Windows" } : new[] { "Windows" }, answer.SelectedOptions);
        Until(() => !_shell.Chat.HasModalUi);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Supplementary_unicode_keys_edit_text_fields_and_question_answers_without_overflow(bool question)
    {
        using var stop = new CancellationTokenSource();
        Task<QuestionResponse>? waiting = null;
        TextField field;
        if (question)
        {
            waiting = _shell.Chat.RequestQuestionAsync(new() { Question = "Enter a Unicode answer" }, stop.Token);
            Until(() => _shell.Chat.HasModalUi);
            field = Find(_shell.Chat.ForegroundModalView!).OfType<TextField>().Single();
        }
        else field = Find(Tui.Top.Subviews.OfType<TreePane>().Single()).OfType<TextField>().Single();
        try
        {
            field.Text = "ab"; field.CursorPosition = 1; field.SetFocus(); Pump();
            Press((Key)0xd83d);
            Assert.Equal("ab", field.Text.ToString());
            Press((Key)0xde00);
            field.Redraw(field.Bounds);
            field.PositionCursor();
            Assert.Equal("a😀b", field.Text.ToString()); Assert.Equal(2, field.CursorPosition);
            field.SelectAll(); Press((Key)0x1f642);
            Assert.Equal("🙂", field.Text.ToString()); Assert.Equal(1, field.CursorPosition);
            Press(Key.Backspace); Assert.Equal("", field.Text.ToString());
            field.ReadOnly = true; Press((Key)0x1f600);
            Assert.Equal("", field.Text.ToString());
        }
        finally
        {
            stop.Cancel();
            if (waiting != null) { try { await waiting; } catch (OperationCanceledException) { } Pump(); }
        }
    }

    [Theory]
    [InlineData(50)]
    [InlineData(80)]
    public async Task Free_text_question_Enter_validates_and_submits_through_native_hotkey_dispatch(int width)
    {
        Tui.Top.Width = width; Tui.Top.Height = 24; Pump();
        using var stop = new CancellationTokenSource();
        var waiting = _shell.Chat.RequestQuestionAsync(new() { Question = "Enter an answer" }, stop.Token);
        Until(() => _shell.Chat.HasModalUi);
        try
        {
            var dialog = _shell.Chat.ForegroundModalView!;
            var field = Find(dialog).OfType<TextField>().Single();
            field.SetFocus(); Pump();
            Tui.Top.ProcessHotKey(new(Key.Enter, new())); Pump();
            Assert.False(waiting.IsCompleted);
            Assert.Contains(Find(dialog).OfType<Label>(), label => label.Text.ToString() == "Enter an answer or select an option.");
            field.Text = "Answer α 😀";
            Tui.Top.ProcessHotKey(new(Key.Enter, new())); Pump();
            var answer = await waiting.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal("Answer α 😀", answer.Answer);
            Until(() => !_shell.Chat.HasModalUi);
        }
        finally
        {
            stop.Cancel();
            try { await waiting; } catch (OperationCanceledException) { }
            Pump();
        }
    }

    [Fact]
    public void Supplementary_text_input_cannot_edit_a_field_behind_the_foreground_menu()
    {
        var field = Find(Tui.Top.Subviews.OfType<TreePane>().Single()).OfType<TextField>().Single();
        field.Text = "preserved";
        InvokeClick(Find(Tui.Top).OfType<Button>().Single(button => button.Text.ToString() == "Menu")); Pump();
        field.SetFocus();
        Press((Key)0x1f600);
        Press((Key)0xd83d); Press((Key)0xde00);
        Assert.Equal("preserved", field.Text.ToString());
        Press(Key.Esc);
    }

    [Theory]
    [InlineData("cursor")]
    [InlineData("text")]
    [InlineData("selection")]
    [InlineData("focus")]
    [InlineData("readonly")]
    [InlineData("key")]
    public void Incomplete_surrogate_input_is_discarded_when_the_edit_context_changes(string change)
    {
        var field = Find(Tui.Top.Subviews.OfType<TreePane>().Single()).OfType<TextField>().Single();
        field.Text = "ab"; field.CursorPosition = 1; field.SetFocus(); Pump();
        Press((Key)0xd83d);
        switch (change)
        {
            case "cursor": field.CursorPosition = 0; break;
            case "text": field.Text = "changed"; break;
            case "selection": field.SelectAll(); break;
            case "focus":
                Find(Tui.Top.Subviews.OfType<TreePane>().Single()).OfType<Button>().First().SetFocus();
                Assert.False(field.HasFocus);
                field.SetFocus(); break;
            case "readonly": field.ReadOnly = true; break;
            case "key": Press((Key)'x'); break;
        }
        Press((Key)0xde00);
        Assert.Equal(change == "text" ? "changed" : change == "key" ? "axb" : "ab", field.Text.ToString());
        field.ReadOnly = false; field.SelectAll();
        Press((Key)0xd83d); Press((Key)0xde42);
        Assert.Equal("🙂", field.Text.ToString());
    }

    [Fact]
    public void Compaction_Stop_turn_retains_the_owner_captured_when_the_overlay_opened()
    {
        using var original = new CancellationTokenSource(); using var next = new CancellationTokenSource();
        _shell.Chat.SetModelCancellation(original); _shell.Chat.SetCompactionInProgress(true); Pump();
        var dialog = Tui.Top.Subviews.OfType<Dialog>().Single(item => item.Title.ToString() == "Compaction");
        _shell.Chat.SetModelCancellation(next); Pump();
        InvokeClick(Find(dialog).OfType<Button>().Single(button => button.Text.ToString() == "Stop turn"));
        Assert.True(original.IsCancellationRequested); Assert.False(next.IsCancellationRequested);
        _shell.Chat.SetCompactionInProgress(false); Pump();
    }

    [Fact]
    public void Coalesced_compaction_hide_and_show_replace_the_stop_owner_for_the_new_operation()
    {
        using var original = new CancellationTokenSource(); using var next = new CancellationTokenSource();
        _shell.Chat.SetModelCancellation(original); _shell.Chat.SetCompactionInProgress(true); Pump();
        _shell.Chat.SetCompactionInProgress(false); _shell.Chat.SetModelCancellation(next); _shell.Chat.SetCompactionInProgress(true); Pump();
        var dialog = Tui.Top.Subviews.OfType<Dialog>().Single(item => item.Title.ToString() == "Compaction");
        InvokeClick(Find(dialog).OfType<Button>().Single(button => button.Text.ToString() == "Stop turn"));
        Assert.False(original.IsCancellationRequested); Assert.True(next.IsCancellationRequested);
        _shell.Chat.SetCompactionInProgress(false); Pump();
    }

    [Theory]
    [InlineData("menu")]
    [InlineData("help")]
    public void Page_buttons_cannot_act_behind_a_global_overlay(string overlay)
    {
        _shell.Navigate("goals"); Pump();
        if (overlay == "help") { UiActionTestDriver.ChooseShell("Help"); Pump(); }
        else InvokeClick(Find(Tui.Top).OfType<Button>().Single(button => button.Text.ToString() == "Menu"));
        var generation = Field<int>(_shell.Goals, "_refreshGeneration");
        foreach (var title in new[] { "Actions", "Refresh", "Back" })
            InvokeClick(_shell.Goals.Root.Subviews.OfType<Button>().Single(button => button.Text.ToString() == title));
        Assert.Equal(generation, Field<int>(_shell.Goals, "_refreshGeneration")); Assert.False(_shell.Goals.HasActiveDialog);
        Assert.Equal("goals", Tui.Top.Subviews.OfType<ContentHost>().Single().Current!.Id);
        Press(Key.Esc);
        InvokeClick(_shell.Goals.Root.Subviews.OfType<Button>().Single(button => button.Text.ToString() == "Actions"));
        Assert.True(_shell.Goals.HasActiveDialog); Press(Key.Esc);
    }

    [Theory]
    [InlineData("global")]
    [InlineData("tree")]
    [InlineData("page")]
    public async Task A_new_permission_dialog_owns_input_and_blocks_actions_in_an_older_menu(string kind)
    {
        Dialog menu; var activations = 0;
        if (kind == "page")
        {
            _shell.Navigate("goals"); Pump();
            InvokeClick(_shell.Goals.Root.Subviews.OfType<Button>().Single(button => button.Text.ToString() == "Actions"));
            menu = Find(_shell.Goals.Root).OfType<Dialog>().Single();
        }
        else if (kind == "tree")
        {
            var project = Project(); var pane = Tui.Top.Subviews.OfType<TreePane>().Single(); pane.Refresh();
            var nodes = Field<List<ProjectsTreeItem>>(pane, "_nodes"); var tree = Field<TreeView<ProjectsTreeItem>>(pane, "_tree");
            void Expand(IEnumerable<ProjectsTreeItem> items) { foreach (var item in items) { tree.Expand(item); Expand(item.Children); } }
            Expand(nodes); tree.GoTo(ShellTreeModel.FindNode(nodes, "project:" + project.Id)!); tree.SetFocus();
            pane.NodeActivated += _ => activations++;
            InvokeClick(Find(pane).OfType<Button>().Single(button => button.Text.ToString() == "More")); menu = Tui.Top.Subviews.OfType<ShellActionMenu>().Single();
        }
        else
        {
            InvokeClick(Find(Tui.Top).OfType<Button>().Single(button => button.Text.ToString() == "Menu")); menu = Tui.Top.Subviews.OfType<ShellActionMenu>().Single();
        }
        var list = Find(menu).OfType<ListView>().Single(); var labels = list.Source.ToList().Cast<object>().Select(item => item.ToString()).ToList();
        list.SelectedItem = labels.IndexOf(kind == "global" ? "Settings / themes" : kind == "tree" ? "New chat" : "New goal"); Assert.True(list.SelectedItem >= 0);
        var permission = _shell.Chat.RequestPermissionAsync("Higher-priority fixture prompt?");
        Until(() => Tui.Top.Subviews.OfType<Dialog>().Any(dialog => dialog.Title.ToString() == "Permission Request"));
        InvokeClick(Find(menu).OfType<Button>().Single(button => button.Text.ToString() == (kind == "page" ? "OK" : "Choose")));
        Assert.NotNull(menu.SuperView); Assert.Equal(0, activations);
        Assert.Equal(kind == "page" ? "goals" : "chat", Tui.Top.Subviews.OfType<ContentHost>().Single().Current!.Id);
        var higher = Tui.Top.Subviews.OfType<Dialog>().Single(dialog => dialog.Title.ToString() == "Permission Request");
        Find(higher).OfType<Button>().Single(button => button.Text.ToString() == "Deny").SetFocus(); Press(Key.Enter);
        Assert.False(await permission.WaitAsync(TimeSpan.FromSeconds(3))); Until(() => !_shell.Chat.HasModalUi);
        Assert.NotNull(menu.SuperView); Press(Key.Esc);
    }

    [Fact]
    public async Task A_page_prompt_appearing_under_Help_cannot_be_accepted_until_Help_closes()
    {
        _shell.Navigate("goals"); Pump(); UiActionTestDriver.ChooseShell("Help"); Pump();
        var prompt = _shell.Goals.PromptForTextAsync("Delayed page prompt:"); Pump();
        var field = _shell.Goals.Root.Subviews.OfType<TextField>().Single(); field.Text = "Retain this value";
        InvokeClick(Find(_shell.Goals.Root).OfType<Button>().Single(button => button.Text.ToString() == "OK")); Assert.False(prompt.IsCompleted);
        var help = Tui.Top.Subviews.OfType<Dialog>().Single(dialog => dialog.Title.ToString() == "Help");
        Find(help).OfType<Button>().Single(button => button.Text.ToString() == "Close").SetFocus(); Press(Key.Enter);
        Assert.False(help.Visible); Assert.False(prompt.IsCompleted); Assert.Equal("Retain this value", field.Text.ToString());
        Press(Key.Tab); Assert.True(field.HasFocus); Press(Key.Enter);
        Assert.Equal("Retain this value", await prompt.WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public void Compaction_takes_priority_over_an_older_model_picker()
    {
        var modelCalls = 0; using var stop = new CancellationTokenSource();
        _shell.Chat.SetModelChoices([("one", "model-one"), ("two", "model-two")], "one");
        _shell.Chat.SetModelPickerHandler(_ => { modelCalls++; return Task.CompletedTask; });
        UiActionTestDriver.ChooseShell("Choose chat model"); Pump();
        _shell.Chat.SetModelCancellation(stop); _shell.Chat.SetAssistantBusy(true); _shell.Chat.SetCompactionInProgress(true); Pump();
        Press(Key.Enter); Assert.True(stop.IsCancellationRequested); Assert.Equal(0, modelCalls);
        _shell.Chat.SetCompactionInProgress(false); Pump(); Assert.True(_shell.Chat.HasModalUi);
        Press(Key.Esc); Assert.False(_shell.Chat.HasModalUi); Assert.Equal(0, modelCalls);
    }

    [Fact]
    public async Task Completed_question_focus_return_cannot_steal_the_next_question_focus()
    {
        var first = _shell.Chat.RequestQuestionAsync(new() { Question = "First answer" });
        Until(() => _shell.Chat.HasModalUi);
        var firstDialog = (Dialog)_shell.Chat.ForegroundModalView!;
        Find(firstDialog).OfType<TextField>().Single().Text = "done";
        InvokeClick(Find(firstDialog).OfType<Button>().Single(button => button.Text.ToString() == "Submit"));
        // Complete the callback without pumping the queued UI cleanup yet.
        await first.WaitAsync(TimeSpan.FromSeconds(3));
        using var stop = new CancellationTokenSource();
        var second = _shell.Chat.RequestQuestionAsync(new()
        {
            Question = "Next answer", MultiSelect = true,
            Options = [new() { Label = "Linux" }, new() { Label = "Windows" }]
        }, stop.Token);
        try
        {
            Tui.MainLoop.MainIteration(); Tui.Top.LayoutSubviews();
            var next = (Dialog)_shell.Chat.ForegroundModalView!;
            Assert.NotSame(firstDialog, next);
            var checkbox = Find(next).OfType<CheckBox>().First();
            checkbox.SetFocus();
            Pump(); // Includes the old dialog's deferred FocusInput callback.
            Assert.True(checkbox.HasFocus);
            Press(Key.Enter);
            Assert.True(checkbox.Checked);
            Assert.False(second.IsCompleted);
        }
        finally
        {
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
            Pump();
        }
    }

    [Fact]
    public void Modal_backdrops_and_reading_surfaces_remain_distinct_for_every_theme()
    {
        var backdrop = Field<View>(_shell.Chat, "_compactionOverlay");
        var compaction = Field<Dialog>(_shell.Chat, "_compactionDialog");
        var help = Field<Dialog>(_shell, "_helpDialog"); var text = Find(help).OfType<TextView>().Single();
        foreach (var theme in CliTheme.AvailableNames)
        {
            CliTheme.Apply(theme);
            Assert.NotEqual(backdrop.ColorScheme.Normal.Background, compaction.ColorScheme.Normal.Background);
            Assert.NotEqual(Colors.Base.Normal.Background, Colors.Dialog.Normal.Background);
            Assert.Equal(text.ColorScheme.Normal.Background, text.ColorScheme.Focus.Background);
        }
        Assert.False(backdrop.CanFocus); Assert.False(text.AllowsTab);
    }
}
