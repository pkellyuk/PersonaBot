using System.Reflection;
using Automaton.Cli.Pages;
using Automaton.Cli.Services;
using Automaton.Cli.Shell;
using Automaton.Cli.Widgets;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Terminal.Gui;
using Terminal.Gui.Trees;
using Xunit;
using Tui = Terminal.Gui.Application;

namespace Automaton.Cli.Tests;

[Collection("Tui")]
public sealed class NavigationMenuTests : IDisposable
{
    private readonly SynchronizationContext? _context = SynchronizationContext.Current;
    private readonly AppShell _shell;
    private readonly List<string> _projects = [];
    public NavigationMenuTests() { Tui.Init(new FakeDriver()); _shell = new(); _shell.InitializeUi(); Pump(); SynchronizationContext.SetSynchronizationContext(_context); }
    public void Dispose() { _shell.Dispose(); foreach (var id in _projects) ConfigDatabase.Instance.DeleteProject(id); Tui.Shutdown(); SynchronizationContext.SetSynchronizationContext(_context); }
    private static void Pump() { for (var i = 0; i < 6; i++) { Tui.Top?.LayoutSubviews(); Tui.MainLoop?.MainIteration(); } }
    private static T Field<T>(object value, string name) => (T)value.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(value)!;
    private static IEnumerable<View> Find(View view) => view.Subviews.SelectMany(child => new[] { child }.Concat(Find(child)));
    private static void Press(Key key) { Tui.Top.ProcessKey(new KeyEvent(key, new KeyModifiers())); Pump(); }
    private TreePane Pane => Tui.Top.Subviews.OfType<TreePane>().Single();
    private ContentHost Content => Tui.Top.Subviews.OfType<ContentHost>().Single();
    private Button MenuButton => Find(Tui.Top).OfType<Button>().Single(button => button.Text.ToString() == "Menu");
    private static void Click(Button button) { button.SetFocus(); button.ProcessKey(new KeyEvent(Key.Enter, new KeyModifiers())); Pump(); }
    private static void TabTo(View view)
    {
        for (var i = 0; i < 120 && !view.HasFocus; i++) Press(Key.Tab);
        Assert.True(view.HasFocus, "The visible control could not be reached using Tab.");
    }
    private static void Choose(Dialog menu, string title)
    {
        var list = Find(menu).OfType<ListView>().Single();
        var labels = list.Source.ToList().Cast<object>().Select(item => item.ToString()).ToList();
        var target = labels.IndexOf(title); Assert.True(target >= 0, $"Missing {title}: {string.Join(", ", labels)}");
        for (var i = 0; i < labels.Count && list.SelectedItem != target; i++) Press(list.SelectedItem < target ? Key.CursorDown : Key.CursorUp);
        Assert.Equal(target, list.SelectedItem); Press(Key.Enter);
    }
    private ShellActionMenu OpenMenu() { TabTo(MenuButton); Press(Key.Enter); return Tui.Top.Subviews.OfType<ShellActionMenu>().Single(); }
    private (string Id, string Folder) Project(string name)
    {
        var id = Guid.NewGuid().ToString(); _projects.Add(id);
        var folder = Directory.CreateDirectory(Path.Combine(CliTestEnvironment.HomeDirectory, id)).FullName;
        ConfigDatabase.Instance.SaveProject(id, name, folder); return (id, folder);
    }
    private void SelectNode(string key)
    {
        var node = ShellTreeModel.FindNode(Field<List<ProjectsTreeItem>>(Pane, "_nodes"), key)!; Assert.NotNull(node);
        var tree = Field<TreeView<ProjectsTreeItem>>(Pane, "_tree");
        void Expand(IEnumerable<ProjectsTreeItem> nodes) { foreach (var item in nodes) { tree.Expand(item); Expand(item.Children); } }
        Expand(Field<List<ProjectsTreeItem>>(Pane, "_nodes")); tree.GoTo(node); tree.SetFocus(); Assert.Same(node, tree.SelectedObject);
    }
    private ShellActionMenu More() { Click(Find(Pane).OfType<Button>().Single(button => button.Text.ToString() == "More")); return Tui.Top.Subviews.OfType<ShellActionMenu>().Single(); }
    private static void Until(Func<bool> ready)
    {
        for (var i = 0; i < 600 && !ready(); i++) { Pump(); Thread.Sleep(5); }
        Assert.True(ready());
    }
    private static TextField Prompt(WorkspaceListPage page)
    {
        Until(() => page.Root.Subviews.OfType<TextField>().Any());
        return page.Root.Subviews.OfType<TextField>().Single();
    }
    private static void Accept(WorkspaceListPage page, string value)
    {
        Prompt(page).Text = value;
        Click(Find(page.Root).OfType<Button>().Single(button => button.Text.ToString() == "OK"));
        Until(() => page.ActionCompletion.IsCompleted); Pump();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Recovery_menu_requires_confirmation_and_preserves_both_branches(bool keepBoth)
    {
        var project = Project("Recovery menu"); var workspace = new CliWorkspaceService(); var chat = await workspace.CreateChatAsync(project.Id, "Recovery target");
        var writer = new CliConversationPersistence(chat.StateId, project.Id); var state = (await writer.LoadStateAsync())!;
        state.Messages = [new() { Id = "checkpoint-ui", Role = "assistant", Content = "Interrupted UI branch" }]; writer.Checkpoint(state);
        var canonical = new ConversationPersistenceService(chat.StateId, project.Id); var saved = (await canonical.LoadStateAsync())!;
        saved.Messages = [new() { Id = "saved-ui", Role = "assistant", Content = "Saved UI branch" }]; Assert.True(await canonical.SaveStateAsync(saved));
        _shell.Chats.MutationHandler = (_, action) => action(); _shell.Chats.IsActiveChat = _ => false;
        _shell.Chats.SetProject(project.Id); _shell.Navigate("chats"); var list = Find(_shell.Chats.Root).OfType<ListView>().Single();
        Until(() => list.Source?.ToList().Cast<PageListItem>().Any(row => row.Key == chat.StateId) == true); list.SelectedItem = list.Source.ToList().Cast<PageListItem>().ToList().FindIndex(row => row.Key == chat.StateId);
        void ChooseRecovery() { Click(Find(_shell.Chats.Root).OfType<Button>().Single(button => button.Text.ToString() == "Actions")); Choose(Find(_shell.Chats.Root).OfType<Dialog>().Single(), keepBoth ? "Keep both versions" : "Keep saved version"); }
        ChooseRecovery(); await UiActionTestDriver.ConfirmAsync(_shell.Chats, "Cancel"); Until(() => _shell.Chats.ActionCompletion.IsCompleted); Assert.NotNull(workspace.ReviewRecovery(chat));
        ChooseRecovery(); await UiActionTestDriver.ConfirmAsync(_shell.Chats, keepBoth ? "Keep both" : "Keep saved"); Until(() => _shell.Chats.ActionCompletion.IsCompleted);
        Assert.Throws<InvalidOperationException>(() => workspace.ReviewRecovery(chat));
        var page = Assert.IsType<CliRecoveryArchivePage>(workspace.RecoveryArchive(chat)); Assert.Single(page.Items);
        var restored = await new CliConversationPersistence(chat.StateId).LoadStateAsync(); Assert.Equal("Saved UI branch", Assert.Single(restored!.Messages).Content);
        Assert.Equal(keepBoth ? 2 : 1, workspace.Chats(true, project.Id).Count);
    }

    [Theory]
    [InlineData(50, 20, false)]
    [InlineData(80, 25, false)]
    [InlineData(50, 20, true)]
    [InlineData(80, 25, true)]
    public async Task Import_menu_requires_review_and_confirmation_using_Tab_and_Enter(int width, int height, bool standalone)
    {
        Tui.Top.Width = width; Tui.Top.Height = height; Pump();
        var project = Project("Import destination"); var workspace = new CliWorkspaceService();
        var source = await workspace.CreateChatAsync(project.Id, "Import menu source");
        var file = Path.Combine(project.Folder, "chat.json"); await workspace.ExportToFileAsync(source, file, default);
        _shell.Chats.MutationHandler = (_, action) => action(); _shell.Chats.SetProject(standalone ? null : project.Id); _shell.Navigate("chats");
        Until(() => Find(_shell.Chats.Root).OfType<ListView>().Single().Source?.ToList().Cast<PageListItem>().Any(row => row.Key == source.StateId) == true);
        async Task<Dialog> StartImport()
        {
            Click(Find(_shell.Chats.Root).OfType<Button>().Single(button => button.Text.ToString() == "Actions"));
            Choose(Find(_shell.Chats.Root).OfType<Dialog>().Single(), "Import JSON");
            var input = Prompt(_shell.Chats); TabTo(input); input.Text = file;
            var ok = Find(_shell.Chats.Root).OfType<Button>().Single(button => button.Text.ToString() == "OK"); TabTo(ok); Press(Key.Enter);
            if (standalone) await UiActionTestDriver.ChooseAsync(_shell.Chats, "Standalone workspace");
            Until(() => Find(_shell.Chats.Root).OfType<Dialog>().Any(dialog => dialog.Title.ToString() == "Review chat import"));
            var review = Find(_shell.Chats.Root).OfType<Dialog>().Single(dialog => dialog.Title.ToString() == "Review chat import");
            var text = Find(review).OfType<TextView>().Single().Text.ToString(); Assert.Contains("ASK", text); Assert.Contains("SHA-256", text);
            return review;
        }
        var before = workspace.Chats(true).Count;
        var cancel = await StartImport(); TabTo(Find(cancel).OfType<Button>().Single(button => button.Text.ToString() == "Cancel")); Press(Key.Enter);
        Until(() => _shell.Chats.ActionCompletion.IsCompleted); Assert.Single(workspace.Chats(true, project.Id));
        var confirm = await StartImport(); TabTo(Find(confirm).OfType<Button>().Single(button => button.Text.ToString() == "Import")); Press(Key.Enter);
        Until(() => _shell.Chats.ActionCompletion.IsCompleted); Assert.Equal(before + 1, workspace.Chats(true).Count);
        Assert.Equal(standalone ? 1 : 2, workspace.Chats(true, project.Id).Count);
    }

    [Theory]
    [InlineData(50, 20)]
    [InlineData(80, 25)]
    public async Task Confirmation_defaults_to_Cancel_and_only_a_focused_action_unregisters_a_project(int width, int height)
    {
        Tui.Top.Width = width; Tui.Top.Height = height; Pump();
        var project = Project("Cancel default"); var workspace = new CliWorkspaceService();
        _shell.Projects.MutationHandler = (_, action) => action();
        void CheckFit()
        {
            var dialog = Find(_shell.Projects.Root).OfType<Dialog>().Single(dialog => dialog.Title.ToString() == "Unregister project");
            var content = Find(dialog).OfType<TextView>().Single();
            Assert.All(Find(dialog).OfType<Button>(), button =>
            {
                Assert.True(button.Frame.Right <= button.SuperView!.Bounds.Width); Assert.True(button.Frame.Bottom <= button.SuperView.Bounds.Height);
                Assert.True(button.Frame.Top >= content.Frame.Bottom, "Confirmation buttons overlap the review text.");
            });
        }
        void OpenConfirmation()
        {
            Pane.Refresh(); SelectNode("project:" + project.Id); Choose(More(), "Unregister empty project");
            Until(() => Find(_shell.Projects.Root).OfType<Dialog>().Any(dialog => dialog.Title.ToString() == "Unregister project"));
            var dialog = Find(_shell.Projects.Root).OfType<Dialog>().Single(dialog => dialog.Title.ToString() == "Unregister project");
            var cancel = Find(dialog).OfType<Button>().Single(button => button.Text.ToString() == "Cancel"); Assert.True(cancel.HasFocus); Assert.True(cancel.IsDefault);
            CheckFit();
        }
        OpenConfirmation(); Tui.Top.Width = width == 50 ? 80 : 50; Pump(); CheckFit(); Tui.Top.Width = width; Pump(); CheckFit();
        Press(Key.Enter); Until(() => _shell.Projects.ActionCompletion.IsCompleted); Assert.Contains(workspace.Projects(), value => value.Id == project.Id);
        OpenConfirmation(); Press(Key.Esc); Until(() => _shell.Projects.ActionCompletion.IsCompleted); Assert.Contains(workspace.Projects(), value => value.Id == project.Id);
        OpenConfirmation(); await UiActionTestDriver.ConfirmAsync(_shell.Projects, "Unregister"); Until(() => _shell.Projects.ActionCompletion.IsCompleted);
        Assert.DoesNotContain(workspace.Projects(), value => value.Id == project.Id); Assert.True(Directory.Exists(project.Folder));
    }

    [Fact]
    public async Task Recovery_archive_native_paging_buttons_are_Tab_reachable_on_narrow_terminal()
    {
        var project = Project("Archive pager"); var workspace = new CliWorkspaceService(); var chat = await workspace.CreateChatAsync(project.Id, "Archived recovery");
        var writer = new CliConversationPersistence(chat.StateId, project.Id); writer.Checkpoint((await writer.LoadStateAsync())!);
        var result = await workspace.ResolveRecoveryAsync(chat, workspace.ReviewRecovery(chat).Token, false); var db = ConfigDatabase.Instance;
        for (var i = 0; i < 50; i++) db.Execute("INSERT INTO CliRecoveryArchives SELECT @new,StateId,ReviewToken,Canonical,CanonicalRevision,Snapshot,BaseRevision,ActiveToolCallId,CapturedAt,ResolvedAt,Mode,ForkStateId FROM CliRecoveryArchives WHERE Id=@old", new Microsoft.Data.Sqlite.SqliteParameter("@new", Guid.NewGuid().ToString()), new("@old", result.ArchiveId));
        ((FakeDriver)Tui.Driver).SetBufferSize(50,20); Tui.Top.Frame = new(0,0,50,20); _shell.Chats.SetProject(project.Id); _shell.Navigate("chats");
        var list = Find(_shell.Chats.Root).OfType<ListView>().Single(); Until(() => list.Source?.Count > 0);
        Click(Find(_shell.Chats.Root).OfType<Button>().Single(button => button.Text.ToString() == "Actions")); Choose(Find(_shell.Chats.Root).OfType<Dialog>().Single(), "Recovery archive");
        Until(() => Find(_shell.Chats.Root).OfType<Button>().Any(button => button.Text.ToString() == "Older"));
        var older = Find(_shell.Chats.Root).OfType<Button>().Single(button => button.Text.ToString() == "Older"); TabTo(older); Press(Key.Enter);
        Until(() => Find(_shell.Chats.Root).OfType<Button>().Any(button => button.Text.ToString() == "Newer"));
        var newer = Find(_shell.Chats.Root).OfType<Button>().Single(button => button.Text.ToString() == "Newer"); TabTo(newer); Press(Key.Enter); Pump();
        var close = Find(_shell.Chats.Root).OfType<Button>().Single(button => button.Text.ToString() == "Close"); TabTo(close); Press(Key.Enter);
        Assert.Empty(Find(_shell.Chats.Root).OfType<Dialog>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Remote_tree_rename_preserves_peer_identity_and_cancel_never_calls_the_handler(bool accept)
    {
        var project = Project("Local collision"); var thread = Guid.NewGuid().ToString();
        ConfigDatabase.Instance.SaveThread(thread, project.Id, "Local chat stays", "local-collision.json", false, DateTime.UtcNow, DateTime.UtcNow);
        var topology = new DeviceTopologyService(); topology.UpdateTopology("master", [new() { DeviceId = "rename-peer", DeviceName = "Fixture peer" }]);
        using var cache = new RemoteTreeCache(null, topology); cache.ApplySnapshotForTest("rename-peer", new() {
            Projects = [new() { Id = project.Id, Name = "Peer project", ThreadCount = 1 }], Threads = [new() { Id = thread, Name = "Peer chat", ProjectId = project.Id }] });
        Pane.AttachData(null, topology, cache); _shell.Devices.Topology = topology;
        var calls = 0; _shell.Devices.RemoteRenameHandler = (target, name, _) =>
        {
            calls++; Assert.Equal("rename-peer", target.DeviceId); Assert.Equal(project.Id, target.ProjectId); Assert.Equal(thread, target.AdvertisedId);
            Assert.Equal("Peer renamed", name); return Task.FromResult(new CliRemoteRenameResult(name, true));
        };
        _shell.Chats.MutationHandler = (_, _) => throw new InvalidOperationException("No local mutation allowed");
        SelectNode("remote-thread:rename-peer:" + thread); Choose(More(), "Rename remote chat");
        Assert.Equal("devices", Content.Current!.Id); Assert.Equal("Peer chat", Prompt(_shell.Devices).Text.ToString()); Prompt(_shell.Devices).Text = "Peer renamed";
        if (accept) Accept(_shell.Devices, "Peer renamed");
        else { Click(Find(_shell.Devices.Root).OfType<Button>().Single(button => button.Text.ToString() == "Cancel")); Until(() => _shell.Devices.ActionCompletion.IsCompleted); }
        Assert.Equal(accept ? 1 : 0, calls); Assert.Equal("Local chat stays", ConfigDatabase.Instance.GetThread(thread)!["Name"]);
        Assert.Equal("Peer chat", cache.GetThread("rename-peer", thread)!.Name); // No optimistic cached rename.
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void Remote_new_chat_menu_captures_project_requires_confirmation_and_opens_only_confirmed_result(bool fromProject, bool accept)
    {
        var project = Project("Local collision"); var existing = Guid.NewGuid().ToString(); var created = Guid.NewGuid().ToString();
        var topology = new DeviceTopologyService(); topology.UpdateTopology("master", [new() { DeviceId = "create-peer", DeviceName = "Fixture peer" }]);
        using var cache = new RemoteTreeCache(null, topology); cache.ApplySnapshotForTest("create-peer", new()
        {
            Projects = [new() { Id = project.Id, Name = "Peer project", Path = "/peer/folder", ThreadCount = 1 }],
            Threads = [new() { Id = existing, ProjectId = project.Id, Name = "Peer chat", ProjectPath = "/peer/folder" }]
        });
        Pane.AttachData(null, topology, cache); _shell.Devices.Topology = topology;
        var calls = 0; ProjectsTreeSelection? opened = null;
        _shell.SetProjectsTreeHandler(selection => { opened = selection; return Task.CompletedTask; });
        _shell.Devices.RemoteCreateHandler = (target, _) =>
        {
            calls++; Assert.Equal("create-peer", target.DeviceId); Assert.Equal(project.Id, target.ProjectId); Assert.Equal("Peer project", target.ProjectName);
            return Task.FromResult(new CliRemoteCreatedChat(target, created, "New peer chat", "/peer/folder"));
        };
        SelectNode(fromProject ? "remote-project:create-peer:" + project.Id : "remote-thread:create-peer:" + existing);
        Choose(More(), "New remote chat"); Assert.Equal("devices", Content.Current!.Id);
        Until(() => Find(_shell.Devices.Root).OfType<Button>().Any(button => button.Text.ToString() == "Create"));
        var cancel = Find(_shell.Devices.Root).OfType<Button>().Single(button => button.Text.ToString() == "Cancel");
        Assert.True(cancel.HasFocus); Assert.Equal(0, calls);
        var selected = accept ? Find(_shell.Devices.Root).OfType<Button>().Single(button => button.Text.ToString() == "Create") : cancel;
        TabTo(selected); Press(Key.Enter); Until(() => _shell.Devices.ActionCompletion.IsCompleted);
        if (accept)
        {
            Until(() => opened != null && _shell.TreeActivationCompletion.IsCompleted); Assert.Equal("chat", Content.Current!.Id);
            Assert.Equal("create-peer", opened!.RemoteDeviceId); Assert.Equal(project.Id, opened.ProjectId);
            Assert.Equal(created, opened.RemoteStateId); Assert.Equal("/peer/folder", opened.RemoteWorkingDirectory); Assert.False(opened.IsCreateNewThread);
        }
        else Assert.Null(opened);
        Assert.Equal(accept ? 1 : 0, calls); Assert.Null(ConfigDatabase.Instance.GetThread(created));
        Assert.Null(cache.GetThread("create-peer", created)); // Never invent a cached peer thread.
    }

    [Fact]
    public void Leaving_pending_remote_creation_cancels_wait_and_reports_uncertainty_without_opening()
    {
        var node = new ProjectsTreeItem("fixture", "Project", ProjectsTreeNodeType.RemoteProject,
            projectId: Guid.NewGuid().ToString(), projectName: "Project", remoteDeviceId: "create-peer", remoteDeviceName: "Fixture peer");
        var started = false; var opened = false; _shell.SetProjectsTreeHandler(_ => { opened = true; return Task.CompletedTask; });
        _shell.Devices.RemoteCreateHandler = async (_, token) =>
        {
            started = true;
            try { await Task.Delay(Timeout.Infinite, token); }
            catch (OperationCanceledException ex) { throw new CliPeerActionUncertainException("A chat may have been created; refresh before retrying.", ex); }
            throw new InvalidOperationException("Unreachable");
        };
        _shell.Navigate("devices"); Pump(); _shell.Devices.CreateRemoteThread(node);
        Until(() => Find(_shell.Devices.Root).OfType<Button>().Any(button => button.Text.ToString() == "Create"));
        var create = Find(_shell.Devices.Root).OfType<Button>().Single(button => button.Text.ToString() == "Create"); TabTo(create); Press(Key.Enter); Until(() => started);
        Click(Find(_shell.Devices.Root).OfType<Button>().Single(button => button.Text.ToString() == "Back"));
        Until(() => _shell.Devices.ActionCompletion.IsCompleted); Pump(); Assert.False(opened);
        var transcript = Find(_shell.Chat.Root).OfType<TranscriptView>().Single();
        Until(() => Field<List<TranscriptRenderEntry>>(transcript, "_entries").Any(entry => entry.Text.Contains("may have been created")));
    }

    [Fact]
    public void Leaving_a_pending_remote_rename_cancels_waiting_and_reports_uncertainty_in_chat()
    {
        var project = Guid.NewGuid().ToString(); var thread = Guid.NewGuid().ToString();
        var node = new ProjectsTreeItem("remote-test", "Peer chat", ProjectsTreeNodeType.RemoteThread, projectId: project,
            remoteDeviceId: "rename-peer", remoteDeviceName: "Fixture peer", remoteStateId: thread);
        var started = false; _shell.Devices.RemoteRenameHandler = async (_, _, token) =>
        {
            started = true;
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            catch (OperationCanceledException ex) { throw new CliPeerActionUncertainException("Fixture rename may have completed; refresh before retrying.", ex); }
            return new("unused", false);
        };
        _shell.Navigate("devices"); Pump(); _shell.Devices.RenameRemoteThread(node); Prompt(_shell.Devices).Text = "New name";
        Click(Find(_shell.Devices.Root).OfType<Button>().Single(button => button.Text.ToString() == "OK")); Until(() => started);
        Click(Find(_shell.Devices.Root).OfType<Button>().Single(button => button.Text.ToString() == "Back"));
        Until(() => _shell.Devices.ActionCompletion.IsCompleted); Pump(); Assert.Equal("chat", Content.Current!.Id);
        var transcript = Find(_shell.Chat.Root).OfType<TranscriptView>().Single();
        Until(() => Field<List<TranscriptRenderEntry>>(transcript, "_entries").Any(entry => entry.Text.Contains("may have completed")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Visible_clone_action_creates_one_independent_chat_and_activates_that_copy(bool fromTree)
    {
        var project = Project("Clone menu"); var workspace = new CliWorkspaceService(); var source = await workspace.CreateChatAsync(project.Id, "Original");
        var mutations = 0; CliChat? opened = null;
        _shell.Chats.MutationHandler = (id, action) => { Assert.Null(id); mutations++; return action(); };
        _shell.Chats.OpenRequested = chat => { opened = chat; return Task.CompletedTask; };
        if (fromTree)
        {
            Pane.Refresh(); SelectNode("thread:" + source.ThreadId); Choose(More(), "Clone");
        }
        else
        {
            _shell.Chats.SetProject(project.Id); _shell.Navigate("chats");
            var list = Find(_shell.Chats.Root).OfType<ListView>().Single();
            Until(() => list.Source?.ToList().Cast<PageListItem>().Any(row => row.Key == source.StateId) == true);
            Click(Find(_shell.Chats.Root).OfType<Button>().Single(button => button.Text.ToString() == "Actions"));
            Choose(Find(_shell.Chats.Root).OfType<Dialog>().Single(), "Clone");
        }
        Until(() => _shell.Chats.ActionCompletion.IsCompleted); Assert.Equal(1, mutations); Assert.NotNull(opened);
        Assert.NotEqual(source.StateId, opened.StateId); Assert.Equal("Original - copy", opened.Name); Assert.Equal(project.Id, opened.ProjectId);
        Assert.Equal(2, workspace.Chats(true, project.Id).Count); Assert.Equal("Original", workspace.ResolveChat(source.StateId).Name);
        Assert.Empty(Tui.Top.Subviews.OfType<ShellActionMenu>());
    }

    [Fact]
    public async Task Tree_chat_rename_uses_thread_identity_despite_duplicate_names_and_row_changes()
    {
        var project = Project("Tree rename"); var workspace = new CliWorkspaceService();
        var other = await workspace.CreateChatAsync(project.Id, "Same name"); var target = await workspace.CreateChatAsync(project.Id, "Same name");
        var mutations = new List<string?>(); _shell.Chats.MutationHandler = (id, action) => { mutations.Add(id); return action(); };
        Pane.Refresh(); SelectNode("thread:" + target.ThreadId); Choose(More(), "Rename"); Prompt(_shell.Chats);
        Assert.Equal("chats", Content.Current!.Id);
        var list = Find(_shell.Chats.Root).OfType<ListView>().Single();
        Until(() => list.Source?.ToList().Cast<PageListItem>().Any(row => row.Key == target.StateId) == true);
        Until(() => list.Source.ToList().Cast<PageListItem>().ElementAt(list.SelectedItem).Key == target.StateId);
        list.SelectedItem = list.Source.ToList().Cast<PageListItem>().ToList().FindIndex(row => row.Key == other.StateId);
        _shell.Chats.Refresh(); Pump(); Accept(_shell.Chats, "Renamed target");
        Assert.Equal(target.StateId, Assert.Single(mutations)); Assert.Equal("Renamed target", workspace.ResolveChat(target.StateId).Name);
        Assert.Equal("Same name", workspace.ResolveChat(other.StateId).Name);
        Until(() => ShellTreeModel.FindNode(Field<List<ProjectsTreeItem>>(Pane, "_nodes"), "thread:" + target.ThreadId)?.DisplayName == "Renamed target");
    }

    [Fact]
    public void Tree_project_rename_preserves_exact_identity_and_cancel_discards_the_draft()
    {
        var first = Project("Duplicate project"); var target = Project("Duplicate project"); var workspace = new CliWorkspaceService();
        var mutations = 0; _shell.Projects.MutationHandler = (_, action) => { mutations++; return action(); };
        Pane.Refresh(); SelectNode("project:" + target.Id); Choose(More(), "Rename"); Prompt(_shell.Projects).Text = "Discarded";
        Click(Find(_shell.Projects.Root).OfType<Button>().Single(button => button.Text.ToString() == "Cancel"));
        Until(() => _shell.Projects.ActionCompletion.IsCompleted); Assert.Equal(0, mutations);
        SelectNode("project:" + target.Id); Choose(More(), "Rename"); Accept(_shell.Projects, "Renamed project");
        Assert.Equal(1, mutations); Assert.Equal("Duplicate project", workspace.ResolveProject(first.Id).Name);
        Assert.Equal("Renamed project", workspace.ResolveProject(target.Id).Name);
    }

    [Fact]
    public async Task Tree_archive_removes_only_selected_chat_and_refreshes_tree_after_mutation()
    {
        var project = Project("Tree archive"); var workspace = new CliWorkspaceService();
        var keep = await workspace.CreateChatAsync(project.Id, "Keep"); var target = await workspace.CreateChatAsync(project.Id, "Archive");
        _shell.Chats.MutationHandler = (id, action) => { Assert.Equal(target.StateId, id); return action(); };
        Pane.Refresh(); SelectNode("thread:" + target.ThreadId); Choose(More(), "Archive / restore");
        Until(() => _shell.Chats.ActionCompletion.IsCompleted);
        Assert.True(workspace.ResolveChat(target.StateId).Archived); Assert.False(workspace.ResolveChat(keep.StateId).Archived);
        Until(() => ShellTreeModel.FindNode(Field<List<ProjectsTreeItem>>(Pane, "_nodes"), "thread:" + target.ThreadId) == null);
        Assert.NotNull(ShellTreeModel.FindNode(Field<List<ProjectsTreeItem>>(Pane, "_nodes"), "thread:" + keep.ThreadId));
    }

    [Fact]
    public async Task Tree_delete_retains_existing_confirmation_and_active_chat_protection()
    {
        var project = Project("Tree delete"); var workspace = new CliWorkspaceService(); var target = await workspace.CreateChatAsync(project.Id, "Protected");
        _shell.Chats.MutationHandler = (_, action) => action(); _shell.Chats.IsActiveChat = id => id == target.StateId;
        Pane.Refresh(); SelectNode("thread:" + target.ThreadId); Choose(More(), "Delete"); await UiActionTestDriver.ConfirmAsync(_shell.Chats, "Delete"); Until(() => _shell.Chats.ActionCompletion.IsCompleted);
        Assert.Equal(target.StateId, workspace.ResolveChat(target.StateId).StateId);
        Until(() => Find(_shell.Chats.Root).OfType<Label>().Any(label => label.Text.ToString()!.Contains("active conversation")));
    }

    [Fact]
    public async Task Stale_tree_menu_cannot_fall_back_to_another_chat_with_the_same_name()
    {
        var project = Project("Stale tree"); var workspace = new CliWorkspaceService();
        var other = await workspace.CreateChatAsync(project.Id, "Duplicate"); var target = await workspace.CreateChatAsync(project.Id, "Duplicate");
        var mutations = 0; _shell.Chats.MutationHandler = (_, action) => { mutations++; return action(); };
        Pane.Refresh(); SelectNode("thread:" + target.ThreadId); var menu = More();
        await workspace.DeleteChatAsync(target.StateId); Choose(menu, "Rename"); Until(() => _shell.Chats.ActionCompletion.IsCompleted);
        Assert.Empty(_shell.Chats.Root.Subviews.OfType<TextField>()); Assert.Equal(0, mutations);
        Assert.Equal("Duplicate", workspace.ResolveChat(other.StateId).Name);
    }

    [Fact]
    public async Task Tree_prompt_target_deleted_before_accept_does_not_rename_a_chat_named_like_its_state_id()
    {
        var project = Project("Deleted prompt target"); var workspace = new CliWorkspaceService();
        var target = await workspace.CreateChatAsync(project.Id, "Original");
        var collision = await workspace.CreateChatAsync(project.Id, target.StateId);
        _shell.Chats.MutationHandler = (_, action) => action();
        Pane.Refresh(); SelectNode("thread:" + target.ThreadId); Choose(More(), "Rename"); Prompt(_shell.Chats);
        await workspace.DeleteChatAsync(target); Accept(_shell.Chats, "Must not be applied");
        Assert.Equal(target.StateId, workspace.ResolveChat(collision.StateId).Name);
        Until(() => Find(_shell.Chats.Root).OfType<Label>().Any(label => label.Text.ToString()!.Contains("changed or was removed")));
    }

    [Fact]
    public void Remote_tree_details_show_selected_device_and_Tab_reaches_Close_without_connecting()
    {
        var topology = new DeviceTopologyService(); topology.UpdateTopology("master", [new() { DeviceId = "peer-details", DeviceName = "Fixture device", Platform = "Linux", Role = "slave", Capabilities = ["chat", "memory"] }]);
        using var cache = new RemoteTreeCache(null, topology, (_, _) => throw new Exception("Details must not send"));
        cache.ApplySnapshotForTest("peer-details", new() { Projects = [new() { Id = "project", Name = "Project" }], Threads = [new() { Id = "chat", ProjectId = "project" }] });
        Pane.AttachData(null, topology, cache); _shell.Devices.Topology = topology; _shell.Devices.RemoteTrees = cache;
        var connected = false; _shell.Devices.ConnectRequested += (_, _) => connected = true;
        SelectNode("device:peer-details"); Choose(More(), "Device details"); Pump();
        Assert.Equal("devices", Content.Current!.Id);
        var details = Find(_shell.Devices.Root).OfType<Dialog>().Single();
        var text = Find(details).OfType<TextView>().Single();
        Assert.Contains("peer-details", text.Text.ToString()); Assert.Contains("Linux", text.Text.ToString());
        Assert.Contains("1 projects, 1 chats", text.Text.ToString()); Assert.Contains("memory", text.Text.ToString());
        TabTo(Find(details).OfType<Button>().Single(button => button.Text.ToString() == "Close")); Press(Key.Enter);
        Assert.Empty(Find(_shell.Devices.Root).OfType<Dialog>()); Assert.False(connected);
    }

    [Fact]
    public void Remote_tree_refresh_targets_only_selected_peer_and_rechecks_connectivity()
    {
        var topology = new DeviceTopologyService(); topology.UpdateTopology("master", [new() { DeviceId = "peer-a" }, new() { DeviceId = "peer-b" }]);
        var requests = new List<string>(); using var cache = new RemoteTreeCache(null, topology, (id, _) => requests.Add(id));
        Pane.AttachData(null, topology, cache); SelectNode("device:peer-b");
        Choose(More(), "Refresh this device"); Assert.Equal("peer-b", Assert.Single(requests));
        SelectNode("device:peer-b"); var menu = More(); topology.Clear();
        Choose(menu, "Refresh this device"); Assert.Single(requests);
        Assert.Empty(Tui.Top.Subviews.OfType<ShellActionMenu>());
    }

    [Fact]
    public void Rejected_remote_tree_shows_notice_in_tree_and_device_details_without_hiding_last_good_chat()
    {
        var topology = new DeviceTopologyService(); topology.UpdateTopology("master", [new() { DeviceId = "bounded-peer", DeviceName = "Fixture" }]);
        using var cache = new RemoteTreeCache(null, topology, (_, _) => throw new Exception("Inspection must not send"));
        cache.ApplySnapshotForTest("bounded-peer", new() { Threads = [new() { Id = "chat", Name = "Good chat" }] });
        cache.ApplySnapshotForTest("bounded-peer", new() { Threads = [new() { Id = "chat", Name = new string('x', 4097) }] });
        Pane.AttachData(null, topology, cache); _shell.Devices.Topology = topology; _shell.Devices.RemoteTrees = cache;
        var model = ShellTreeModel.Build(null, topology, remoteCache: cache);
        var notice = ShellTreeModel.FindNode(model, "remote-tree-notice:bounded-peer"); Assert.NotNull(notice); Assert.Contains("stale", notice.DisplayName); Assert.False(notice.CanOpen);
        Assert.Equal("Good chat", ShellTreeModel.FindNode(model, "remote-thread:bounded-peer:chat")!.RemoteStateName);
        SelectNode("device:bounded-peer"); Choose(More(), "Device details"); Pump();
        var details = Find(_shell.Devices.Root).OfType<Dialog>().Single();
        Assert.Contains("stale", Find(details).OfType<TextView>().Single().Text.ToString());
        TabTo(Find(details).OfType<Button>().Single(button => button.Text.ToString() == "Close")); Press(Key.Enter);
        Assert.Empty(Find(_shell.Devices.Root).OfType<Dialog>());
    }

    [Fact]
    public void Partial_remote_project_metadata_keeps_missing_and_unassigned_chats_visible_with_peer_identity()
    {
        var topology = new DeviceTopologyService(); topology.UpdateTopology("master", [new() { DeviceId = "partial-tree" }]);
        using var cache = new RemoteTreeCache(null, topology);
        cache.ApplySnapshotForTest("partial-tree", new()
        {
            Projects = [new() { Id = "project", Name = "Known", Path = "/known" }],
            Threads = [new() { Id = "known-chat", ProjectId = "PROJECT", Name = "Known chat" }, new() { Id = "missing-chat", ProjectId = "missing", ProjectName = "Missing metadata", ProjectPath = "/missing" }, new() { Id = "unassigned-chat", Name = "Unassigned" }]
        });
        var model = ShellTreeModel.Build(null, topology, remoteCache: cache);
        foreach (var chat in new[] { "known-chat", "missing-chat", "unassigned-chat" })
        {
            var node = ShellTreeModel.FindNode(model, "remote-thread:partial-tree:" + chat); Assert.NotNull(node); Assert.True(node.CanOpen); Assert.Equal("partial-tree", node.RemoteDeviceId);
        }
        Assert.Equal("/missing", ShellTreeModel.FindNode(model, "remote-thread:partial-tree:missing-chat")!.RemoteWorkingDirectory);
        Assert.Equal("/known", ShellTreeModel.FindNode(model, "remote-thread:partial-tree:known-chat")!.RemoteWorkingDirectory);
    }

    [Fact]
    public void Same_label_remote_folder_change_replaces_selected_row_and_Enter_uses_fresh_activation_context()
    {
        var topology = new DeviceTopologyService(); topology.UpdateTopology("master", [new() { DeviceId = "folder-peer" }]);
        using var cache = new RemoteTreeCache(null, topology);
        RemoteTreeSnapshot Snapshot(string path) => new() { Projects = [new() { Id = "project", Name = "Unchanged project", Path = path }], Threads = [new() { Id = "chat", Name = "Unchanged chat", ProjectId = "project" }] };
        cache.ApplySnapshotForTest("folder-peer", Snapshot("/before")); Pane.AttachData(null, topology, cache); SelectNode("remote-thread:folder-peer:chat");
        var tree = Field<TreeView<ProjectsTreeItem>>(Pane, "_tree"); var before = tree.SelectedObject;
        Assert.Equal("/before", before.RemoteWorkingDirectory);
        cache.ApplySnapshotForTest("folder-peer", Snapshot("/after")); Pane.Refresh(); Pump();
        Assert.NotSame(before, tree.SelectedObject); Assert.Equal("/after", tree.SelectedObject.RemoteWorkingDirectory);
        var refreshed = tree.SelectedObject; Pane.Refresh(); Assert.Same(refreshed, tree.SelectedObject);
        ProjectsTreeSelection? activated = null; Pane.NodeActivated += selection => activated = selection;
        tree.SetFocus(); Press(Key.Enter); Assert.NotNull(activated); Assert.Equal("/after", activated.RemoteWorkingDirectory); Assert.Equal("folder-peer", activated.RemoteDeviceId);
    }

    [Fact]
    public void Device_Enter_connects_once_and_stale_rows_do_not_connect_after_disconnect()
    {
        var topology = new DeviceTopologyService(); topology.UpdateTopology("master", [new() { DeviceId = "enter-peer", DeviceName = "Enter fixture" }]);
        _shell.Devices.Topology = topology; _shell.Navigate("devices"); Pump();
        var list = Find(_shell.Devices.Root).OfType<ListView>().Single();
        for (var i = 0; i < 300 && (list.Source?.Count != 1 || !list.Source.ToList()[0]!.ToString()!.Contains("Enter fixture")); i++) { Pump(); Thread.Sleep(5); }
        Assert.Contains("Enter fixture", list.Source.ToList()[0]!.ToString());
        var requests = new List<string>(); _shell.Devices.ConnectRequested += (id, _) => requests.Add(id);
        _shell.Devices.FocusContent(); Press(Key.Enter); Assert.Equal("enter-peer", Assert.Single(requests));
        topology.Clear(); _shell.Devices.FocusContent(); Press(Key.Enter); Assert.Single(requests);
    }

    [Fact]
    public async Task Background_tree_activation_cannot_change_project_scope_while_prompt_is_open()
    {
        var first = Project("Prompt owner"); var second = Project("Background target"); Pane.Refresh();
        SelectNode("project-goals:" + first.Id); Press(Key.Enter); Pump();
        Assert.Equal(first.Id, Field<string?>(_shell.Goals, "_projectId"));
        var prompt = _shell.Goals.PromptForTextAsync("Goal description:"); Pump();
        SelectNode("project-goals:" + second.Id);
        // Direct activation also covers a background double-click that bypasses the top-level key router.
        Field<TreeView<ProjectsTreeItem>>(Pane, "_tree").ProcessKey(new(Key.Enter, new())); Pump();
        Assert.Equal(first.Id, Field<string?>(_shell.Goals, "_projectId")); Assert.False(prompt.IsCompleted);
        Click(Find(_shell.Goals.Root).OfType<Button>().Single(button => button.Text.ToString() == "Actions"));
        Click(Find(_shell.Goals.Root).OfType<Button>().Single(button => button.Text.ToString() == "Back"));
        Assert.Empty(Find(_shell.Goals.Root).OfType<Dialog>()); Assert.Equal("goals", Content.Current!.Id);
        Press(Key.Esc); Assert.Null(await prompt.WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [Theory]
    [InlineData(50, 20)]
    [InlineData(80, 24)]
    public void Missing_device_details_wrap_and_keep_Close_reachable_without_background_actions(int width, int height)
    {
        Tui.Top.Width = width; Tui.Top.Height = height; _shell.Navigate("devices"); Pump();
        _shell.Devices.ShowDeviceDetails("peer-that-disconnected"); Pump();
        var details = Find(_shell.Devices.Root).OfType<Dialog>().Single(); var content = Find(details).OfType<TextView>().Single();
        Assert.Contains("No longer advertised", content.Text.ToString()); Assert.Contains("not received", content.Text.ToString());
        Assert.True(content.WordWrap); Assert.False(content.AllowsTab);
        Assert.Same(CliTheme.DialogTextScheme, content.ColorScheme);
        Click(Find(_shell.Devices.Root).OfType<Button>().Single(button => button.Text.ToString() == "Actions"));
        Assert.Single(Find(_shell.Devices.Root).OfType<Dialog>());
        content.SetFocus(); var close = Find(details).OfType<Button>().Single(); TabTo(close);
        Assert.True(close.Frame.Top >= content.Frame.Bottom); Assert.True(close.Frame.Bottom <= close.SuperView!.Bounds.Height);
        Assert.True(details.Frame.Width <= width); Assert.True(details.Frame.Height <= height);
        Press(Key.Enter); Assert.Empty(Find(_shell.Devices.Root).OfType<Dialog>());
    }

    [Fact]
    public void Menu_is_reachable_with_Tab_when_tree_is_hidden_and_reveals_it_again()
    {
        Choose(OpenMenu(), "Hide tree"); Assert.False(Pane.Visible);
        Choose(OpenMenu(), "Settings / themes"); Assert.Equal("settings", Content.Current!.Id);
        Choose(OpenMenu(), "Show tree"); Assert.True(Pane.Visible);
        Choose(OpenMenu(), "Help");
        var help = Tui.Top.Subviews.OfType<Dialog>().Single(dialog => dialog.Visible && dialog.Title.ToString() == "Help");
        var close = Find(help).OfType<Button>().Single(button => button.Text.ToString() == "Close");
        TabTo(close); Press(Key.Enter); Assert.False(help.Visible);
    }

    [Fact]
    public void Global_menu_blocks_page_shortcuts_and_Close_restores_the_launcher()
    {
        _shell.Navigate("goals"); Pump();
        var menu = OpenMenu(); Press((Key)'n');
        Assert.DoesNotContain(Find(_shell.Goals.Root), view => view is TextField && view.HasFocus);
        var close = Find(menu).OfType<Button>().Single(button => button.Text.ToString() == "Close");
        TabTo(close); Press(Key.Enter); Assert.True(MenuButton.HasFocus);
        Assert.Empty(Tui.Top.Subviews.OfType<ShellActionMenu>());
    }

    [Fact]
    public void Tree_More_creates_one_chat_for_the_selected_project_and_exposes_project_goals()
    {
        var project = Project("Menu project"); Pane.Refresh(); SelectNode("project:" + project.Id);
        var selections = new List<ProjectsTreeSelection>(); Pane.NodeActivated += selections.Add;
        Choose(More(), "New chat");
        var created = Assert.Single(selections); Assert.True(created.IsCreateNewThread); Assert.Equal(project.Id, created.ProjectId);
        Assert.Empty(Tui.Top.Subviews.OfType<ShellActionMenu>());
        SelectNode("project:" + project.Id); Choose(More(), "Project goals");
        Assert.Equal("goals", Content.Current!.Id); Assert.Equal(project.Id, Field<string?>(_shell.Goals, "_projectId"));
        Choose(OpenMenu(), "Local goals"); Assert.Null(Field<string?>(_shell.Goals, "_projectId"));
        var goals = ShellTreeModel.FindNode(Field<List<ProjectsTreeItem>>(Pane, "_nodes"), "project-goals:" + project.Id)!;
        Assert.Equal(project.Id, ShellTreeModel.ToSelection(goals)!.ProjectId);
    }

    [Fact]
    public void Project_goals_filter_rows_and_the_visible_All_projects_action_restores_them()
    {
        var first = Project("First menu project"); var second = Project("Second menu project");
        var goals = new CliGoalService(); goals.Create(first.Id, "First scoped goal", first.Folder); goals.Create(second.Id, "Second scoped goal", second.Folder);
        Pane.Refresh(); SelectNode("project:" + first.Id); Choose(More(), "Project goals");
        var list = Find(_shell.Goals.Root).OfType<ListView>().First();
        void WaitFor(Func<bool> ready) { for (var i = 0; i < 600 && !ready(); i++) { Pump(); Thread.Sleep(5); } Assert.True(ready()); }
        string[] Rows() => list.Source?.ToList().Cast<object>().Select(item => item.ToString()!).ToArray() ?? [];
        WaitFor(() => Rows().Any(row => row.Contains("First scoped goal")));
        Assert.DoesNotContain(Rows(), row => row.Contains("Second scoped goal"));
        Click(Find(_shell.Goals.Root).OfType<Button>().Single(button => button.Text.ToString() == "Actions"));
        var actions = Find(_shell.Goals.Root).OfType<Dialog>().Single(dialog => dialog.Visible);
        Choose(actions, "All projects"); WaitFor(() => Rows().Any(row => row.Contains("Second scoped goal")));
        Assert.Null(Field<string?>(_shell.Goals, "_projectId"));
    }

    [Fact]
    public void A_remote_project_menu_does_not_offer_local_mutations_and_remote_open_retains_project_identity()
    {
        var topology = new DeviceTopologyService(); topology.UpdateTopology("master", [new() { DeviceId = "storm-fixture", DeviceName = "DESKTOP-DEMO" }]);
        using var cache = new RemoteTreeCache(null, topology);
        cache.ApplySnapshotForTest("storm-fixture", new RemoteTreeSnapshot {
            Projects = [new() { Id = "remote-project", Name = "Remote", Path = "/peer", ThreadCount = 1 }],
            Threads = [new() { Id = "remote-chat", Name = "Chat", ProjectId = "remote-project", ProjectPath = "/peer" }]
        }); Pane.AttachData(null, topology, cache);
        var nodes = Field<List<ProjectsTreeItem>>(Pane, "_nodes");
        var remoteProject = nodes.SelectMany(Flatten).Single(node => node.NodeType == ProjectsTreeNodeType.RemoteProject);
        SelectNode(remoteProject.Key); var menu = More();
        var options = Find(menu).OfType<ListView>().Single().Source.ToList().Cast<object>().Select(item => item.ToString()).ToArray();
        Assert.DoesNotContain("New chat", options); Assert.DoesNotContain("Project goals", options);
        Assert.DoesNotContain("Rename", options); Assert.DoesNotContain("Clone", options); Assert.DoesNotContain("Delete", options); Press(Key.Esc);
        SelectNode("remote-thread:storm-fixture:remote-chat");
        ProjectsTreeSelection? opened = null; Pane.NodeActivated += selection => opened = selection;
        Choose(More(), "Open"); Assert.NotNull(opened); Assert.Equal("remote-project", opened.ProjectId); Assert.Equal("storm-fixture", opened.RemoteDeviceId);
        static IEnumerable<ProjectsTreeItem> Flatten(ProjectsTreeItem node) { yield return node; foreach (var child in node.Children) foreach (var nested in Flatten(child)) yield return nested; }
    }

    [Fact]
    public void Disposing_the_shell_removes_open_menu_overlays()
    {
        OpenMenu(); _shell.Dispose(); Assert.Empty(Tui.Top.Subviews.OfType<ShellActionMenu>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Page_prompts_use_Tab_and_visible_OK_Cancel_controls(bool accept)
    {
        _shell.Navigate("goals"); Pump();
        var waiting = _shell.Goals.PromptForTextAsync("Goal description:"); Pump();
        var field = _shell.Goals.Root.Subviews.OfType<TextField>().Single(); field.Text = "Draft goal";
        Assert.True(field.HasFocus);
        Click(MenuButton); Assert.Empty(Tui.Top.Subviews.OfType<ShellActionMenu>());
        Click(Find(Pane).OfType<Button>().Single(button => button.Text.ToString() == "More")); Assert.Empty(Tui.Top.Subviews.OfType<ShellActionMenu>());
        field.SetFocus();
        Press(Key.Tab); Assert.True(Find(_shell.Goals.Root).OfType<Button>().Single(button => button.Text.ToString() == "OK").HasFocus);
        if (!accept) Press(Key.Tab);
        Press(Key.Enter);
        Assert.Equal(accept ? "Draft goal" : null, await waiting.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Empty(_shell.Goals.Root.Subviews.OfType<TextField>());
        Assert.DoesNotContain(Find(_shell.Goals.Root).OfType<Button>(), button => button.Text.ToString() is "OK" or "Cancel");
    }

    [Theory]
    [InlineData(50, 20)]
    [InlineData(80, 24)]
    public void Navigation_controls_and_prompt_panel_fit_supported_terminal_sizes(int width, int height)
    {
        Tui.Top.Width = width; Tui.Top.Height = height; Pump();
        var menu = OpenMenu(); Pump();
        Assert.True(menu.Frame.Width <= width); Assert.True(menu.Frame.Height <= height);
        void AssertButtonRow(Dialog dialog)
        {
            var list = Find(dialog).OfType<ListView>().Single();
            foreach (var button in Find(dialog).OfType<Button>())
            {
                Assert.True(button.Frame.Top >= list.Frame.Bottom, $"{button.Text} overlaps the menu list.");
                Assert.True(button.Frame.Right <= button.SuperView!.Bounds.Width);
                Assert.True(button.Frame.Bottom <= button.SuperView.Bounds.Height);
            }
        }
        AssertButtonRow(menu); Press(Key.Esc);
        _shell.Navigate("goals"); Pump(); _ = _shell.Goals.PromptForTextAsync("An explicit working folder:"); Pump();
        var frame = _shell.Goals.Root.Subviews.OfType<FrameView>().Single(panel => panel.Title.ToString() == "Input");
        foreach (var control in _shell.Goals.Root.Subviews.Where(view => view is TextField || view is Button button && button.Text.ToString() is "OK" or "Cancel"))
        {
            Assert.True(control.Frame.Left >= frame.Frame.Left && control.Frame.Right <= frame.Frame.Right);
            Assert.True(control.Frame.Top >= frame.Frame.Top && control.Frame.Bottom <= frame.Frame.Bottom);
        }
        Press(Key.BackTab); Press(Key.Enter); // Cancel is reachable in reverse order as well.
        Assert.Empty(_shell.Goals.Root.Subviews.OfType<TextField>());
        Click(Find(_shell.Goals.Root).OfType<Button>().Single(button => button.Text.ToString() == "Actions"));
        var pageMenu = Find(_shell.Goals.Root).OfType<Dialog>().Single(dialog => dialog.Visible); Pump();
        AssertButtonRow(pageMenu); Press(Key.Esc);
    }
}
