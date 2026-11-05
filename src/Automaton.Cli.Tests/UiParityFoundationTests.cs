using Automaton.Cli.Pages;
using Automaton.Cli.Shell;
using Automaton.Cli.Widgets;
using Terminal.Gui;
using Xunit;

namespace Automaton.Cli.Tests;

[Collection("Tui")]
public sealed class UiParityFoundationTests : IDisposable
{
    private readonly SynchronizationContext? _context = SynchronizationContext.Current;
    public UiParityFoundationTests() { Application.Init(new FakeDriver()); SynchronizationContext.SetSynchronizationContext(_context); }
    public void Dispose() { Application.Shutdown(); SynchronizationContext.SetSynchronizationContext(_context); }

    [Theory]
    [InlineData("Grape", Color.Magenta)]
    [InlineData("Forest", Color.Green)]
    [InlineData("Ocean", Color.Cyan)]
    [InlineData("Ember", Color.Red)]
    [InlineData("Slate", Color.DarkGray)]
    [InlineData("Midnight", Color.Blue)]
    public void Named_dark_palettes_have_their_own_selection_and_distinct_dialog_surface(string theme, Color selection)
    {
        CliTheme.Apply(theme);
        Assert.Equal(selection, Colors.Base.Focus.Background);
        Assert.NotEqual(Colors.Base.Normal.Background, Colors.Dialog.Normal.Background);
        Assert.Equal(theme, CliTheme.Name);
    }

    [Fact]
    public void Search_preserves_ancestors_and_the_complete_remote_activation_identity()
    {
        var root = new ProjectsTreeItem("devices", "Devices", ProjectsTreeNodeType.Group);
        var peer = new ProjectsTreeItem("storm", "DESKTOP-DEMO", ProjectsTreeNodeType.RemoteDevice, remoteDeviceId: "storm");
        var chat = new ProjectsTreeItem("storm:chat", "Release checklist", ProjectsTreeNodeType.RemoteThread,
            remoteDeviceId: "storm", remoteStateId: "shared-id", remoteWorkingDirectory: "C:/work", canOpen: true);
        peer.Children.Add(chat); root.Children.Add(peer);
        var filtered = ShellTreeModel.Filter([root], "CHECKLIST");
        var match = Assert.Single(Assert.Single(Assert.Single(filtered).Children).Children);
        var selection = ShellTreeModel.ToSelection(match)!;
        Assert.Equal("storm", selection.RemoteDeviceId); Assert.Equal("shared-id", selection.RemoteStateId);
        Assert.Equal("C:/work", selection.RemoteWorkingDirectory);
        Assert.Same(chat, Assert.Single(peer.Children));
        Assert.Empty(ShellTreeModel.Filter([root], "absent"));
    }

    [Fact]
    public void Remote_selection_matches_both_owner_and_state_even_when_ids_overlap()
    {
        var local = new ProjectsTreeItem("local", "Local", ProjectsTreeNodeType.LocalThread, threadId: "same");
        var other = new ProjectsTreeItem("other", "Other", ProjectsTreeNodeType.RemoteThread, remoteDeviceId: "fixture", remoteStateId: "same");
        var storm = new ProjectsTreeItem("storm", "Storm", ProjectsTreeNodeType.RemoteThread, remoteDeviceId: "storm", remoteStateId: "same");
        Assert.Same(storm, ShellTreeModel.FindSelection([local, other, storm], new() { RemoteDeviceId = "storm", RemoteStateId = "same" }));
        Assert.Same(local, ShellTreeModel.FindSelection([storm, local], new() { ThreadId = "same" }));
        Assert.Null(ShellTreeModel.FindSelection([local, other], new() { RemoteDeviceId = "storm", RemoteStateId = "same" }));
    }

    [Fact]
    public void Search_field_owns_typing_including_shell_accelerator_letters()
    {
        using var shell = new AppShell(); shell.InitializeUi(); Application.Top.LayoutSubviews();
        var tree = Application.Top.Subviews.OfType<TreePane>().Single();
        var search = Descendants(tree).OfType<TextField>().Single(); search.SetFocus();
        foreach (var letter in "desktop-demo") Application.Top.ProcessKey(new KeyEvent((Key)letter, new KeyModifiers()));
        Assert.Equal("desktop-demo", search.Text.ToString()); Assert.True(tree.Visible);
    }

    [Fact]
    public void Tree_search_supports_home_delete_end_backspace_and_escape_without_losing_focus()
    {
        using var shell = new AppShell(); shell.InitializeUi(); Application.Top.LayoutSubviews();
        var pane = Application.Top.Subviews.OfType<TreePane>().Single();
        var search = Descendants(pane).OfType<TextField>().Single(); search.SetFocus();
        foreach (var letter in "beta") Application.Top.ProcessKey(new KeyEvent((Key)letter, new KeyModifiers()));
        void Press(Key key) => Application.Top.ProcessKey(new KeyEvent(key, new KeyModifiers()));
        Press(Key.Home); Press(Key.DeleteChar);
        Assert.Equal("eta", search.Text.ToString()); Assert.True(search.HasFocus);
        Press(Key.End); Press(Key.Backspace);
        Assert.Equal("et", search.Text.ToString()); Assert.True(search.HasFocus);
        Press(Key.Esc);
        Assert.Equal("", search.Text.ToString()); Assert.False(search.HasFocus); Assert.True(pane.IsFocused());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Waiting_for_the_next_chat_input_preserves_user_selected_tree_search_focus(bool focusAfterReadStarts)
    {
        using var shell = new AppShell(); shell.InitializeUi(); Application.Top.LayoutSubviews();
        for (var i = 0; i < 4; i++) Application.MainLoop.MainIteration();
        var tree = Application.Top.Subviews.OfType<TreePane>().Single();
        var search = Descendants(tree).OfType<TextField>().Single();
        using var stop = new CancellationTokenSource();
        if (!focusAfterReadStarts) search.SetFocus();
        var read = shell.Chat.ReadInputAsync(stop.Token);
        if (focusAfterReadStarts) search.SetFocus();
        try
        {
            for (var i = 0; i < 4; i++) Application.MainLoop.MainIteration();
            Assert.True(search.HasFocus);
            foreach (var letter in "beta") Application.Top.ProcessKey(new KeyEvent((Key)letter, new KeyModifiers()));
            Assert.Equal("beta", search.Text.ToString());
        }
        finally
        {
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        }
    }

    [Fact]
    public void Search_label_highlight_follows_actual_focus_in_every_theme()
    {
        using var shell = new AppShell(); shell.InitializeUi(); Application.Top.LayoutSubviews();
        for (var i = 0; i < 4; i++) Application.MainLoop.MainIteration();
        var tree = Application.Top.Subviews.OfType<TreePane>().Single();
        var search = Descendants(tree).OfType<TextField>().Single();
        var label = Descendants(tree).OfType<Label>().Single(item => item.Text.ToString() == "Find:");
        var other = Descendants(tree).OfType<Button>().First();
        foreach (var theme in CliTheme.AvailableNames)
        {
            CliTheme.Apply(theme);
            search.SetFocus(); Assert.True(search.HasFocus);
            Assert.Equal(Colors.Base.Focus, label.GetNormalColor());
            other.SetFocus(); Assert.False(search.HasFocus);
            Assert.Equal(Colors.Base.Normal, label.GetNormalColor());
        }
    }

    [Fact]
    public void Actions_menu_is_visible_and_opens_without_a_letter_shortcut()
    {
        using var shell = new AppShell(); shell.InitializeUi(); shell.Navigate("projects");
        for (var i = 0; i < 6; i++) { Application.Top.LayoutSubviews(); Application.MainLoop.MainIteration(); }
        var actions = Descendants(shell.Projects.Root).OfType<Button>().Single(button => button.Text.ToString() == "Actions");
        actions.SetFocus(); actions.ProcessKey(new KeyEvent(Key.Enter, new KeyModifiers()));
        Assert.Contains(Descendants(shell.Projects.Root).OfType<Dialog>(), dialog => dialog.Title.ToString().Contains("Actions"));
        Assert.Contains(PageActions.For("projects"), action => action.Title == "New chat");
    }

    [Fact]
    public void Enter_on_an_action_dispatches_it_once_through_the_page_handler()
    {
        var page = new ActionProbe(); Application.Top.Add(page.Root); page.OnNavigatedTo();
        Application.Top.LayoutSubviews();
        var button = Descendants(page.Root).OfType<Button>().Single(item => item.Text.ToString() == "Actions");
        button.ProcessKey(new KeyEvent(Key.Enter, new KeyModifiers()));
        var dialog = Descendants(page.Root).OfType<Dialog>().Single();
        var list = Descendants(dialog).OfType<ListView>().Single(); list.SelectedItem = 0; list.SetFocus();
        dialog.ProcessKey(new KeyEvent(Key.Enter, new KeyModifiers()));
        Assert.Equal(1, page.Invocations); Assert.Equal((Key)'f', page.LastKey);
        page.SignalInputLoopEnd(); page.Root.Dispose();
    }

    private sealed class ActionProbe() : ListPageBase("projects", "Probe")
    {
        internal int Invocations; internal Key LastKey;
        protected override Task<List<PageListItem>> BuildItemsAsync(CancellationToken refreshToken) => Task.FromResult(new List<PageListItem> { new("row") });
        protected override void HandleActionKey(View.KeyEventEventArgs args) { Invocations++; LastKey = args.KeyEvent.Key; args.Handled = true; }
    }

    private static IEnumerable<View> Descendants(View root)
    {
        foreach (var child in root.Subviews) { yield return child; foreach (var nested in Descendants(child)) yield return nested; }
    }

    [Fact]
    public void Assistant_code_remains_in_the_conversation_without_opening_a_side_panel()
    {
        using var shell = new AppShell(); shell.InitializeUi();
        shell.Chat.AddAssistantMessage("Example:\n```csharp\nConsole.WriteLine(42);\n```\nEnd.");
        for (var i = 0; i < 6; i++) Application.MainLoop.MainIteration();
        Application.Top.LayoutSubviews();
        Assert.DoesNotContain(Descendants(shell.Chat.Root).OfType<CodePreviewPane>(), pane => pane.Visible);
        var transcript = Descendants(shell.Chat.Root).OfType<TranscriptView>().Single();
        var entries = (IEnumerable<TranscriptRenderEntry>)typeof(TranscriptView).GetField("_entries", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(transcript)!;
        var text = string.Join('\n', entries.Select(entry => entry.Text));
        Assert.Contains("```csharp", text); Assert.Contains("Console.WriteLine(42);", text); Assert.Contains("End.", text);
        Assert.DoesNotContain("code shown in panel", text);
    }
}
