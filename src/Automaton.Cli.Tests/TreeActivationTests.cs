using System.Reflection;
using Automaton.Cli.Pages;
using Automaton.Cli.Shell;
using Automaton.Cli.Services;
using Automaton.Cli.Widgets;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Terminal.Gui;
using Terminal.Gui.Trees;
using Xunit;
using Tui = Terminal.Gui.Application;

namespace Automaton.Cli.Tests;

[Collection("Tui")]
public sealed class TreeActivationTests : IDisposable
{
    private readonly SynchronizationContext? _context = SynchronizationContext.Current;
    private readonly AppShell _shell;
    public TreeActivationTests() { Tui.Init(new FakeDriver()); _shell = new(); _shell.InitializeUi(); Pump(); SynchronizationContext.SetSynchronizationContext(_context); }
    public void Dispose() { _shell.Dispose(); Tui.Shutdown(); SynchronizationContext.SetSynchronizationContext(_context); }
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static void Pump() { for (var i = 0; i < 8; i++) Tui.MainLoop?.MainIteration(); }
    private static void Complete(Task task)
    {
        for (var i = 0; i < 600 && !task.IsCompleted; i++) { Pump(); Thread.Sleep(5); }
        Assert.True(task.IsCompleted, "Activation did not finish after UI processing."); task.GetAwaiter().GetResult(); Pump();
    }
    private void Activate(string state = "storm-state") => typeof(AppShell).GetMethod("OnProjectsTreeActivated", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(_shell,
        [new ProjectsTreeSelection { RemoteDeviceId = "storm-fixture", RemoteDeviceName = "DESKTOP-DEMO", RemoteStateId = state, RemoteStateName = state }]);
    private ContentHost Content => Tui.Top.Subviews.OfType<ContentHost>().Single();
    private ComposerView Composer => (ComposerView)typeof(ChatPage).GetField("_inputField", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(_shell.Chat)!;
    private void Submit() => typeof(ChatPage).GetMethod("SubmitInput", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(_shell.Chat, null);

    [Fact]
    public async Task Peer_browser_keeps_drafts_unsent_until_a_peer_chat_is_selected()
    {
        _shell.Chat.SetPeerSelectionRequired(true); Pump();
        Composer.Text = "Do not send locally"; Submit();
        Assert.False(Composer.Enabled); Assert.False(_shell.Chat.TryDequeueQueuedInput(out _));
        Assert.Equal("Do not send locally", Composer.Text);
        _shell.Chat.SetPeerSelectionRequired(false); Pump();
        var input = _shell.Chat.ReadInputAsync(); Submit();
        Assert.Equal("Do not send locally", (await input.WaitAsync(TimeSpan.FromSeconds(2)))!.Text);
    }

    [Fact]
    public void A_successful_tree_activation_returns_from_another_page_only_after_the_handler_and_ui_commit()
    {
        _shell.Navigate("devices"); Pump(); var release = Signal(); var entered = Signal();
        _shell.SetProjectsTreeHandler(async (selection, token) =>
        {
            Assert.Equal("storm-fixture", selection.RemoteDeviceId); Assert.Equal("storm-state", selection.RemoteStateId);
            entered.TrySetResult(); await release.Task.WaitAsync(token); _shell.Chat.AddAssistantMessage("Loaded owner transcript");
        });
        Activate(); var completion = _shell.TreeActivationCompletion;
        try { Complete(entered.Task); Assert.False(completion.IsCompleted); Assert.Same(_shell.Devices, Content.Current); }
        finally { release.TrySetResult(); Complete(completion); }
        Assert.Same(_shell.Chat, Content.Current);
    }

    [Fact]
    public void Failed_activation_preserves_the_current_page_and_surfaces_the_reason()
    {
        _shell.Navigate("devices"); Pump();
        _shell.SetProjectsTreeHandler((_, _) => throw new IOException("Owner transcript unavailable"));
        Activate(); Complete(_shell.TreeActivationCompletion);
        Assert.Same(_shell.Devices, Content.Current);
        var status = Tui.Top.Subviews.OfType<Automaton.Cli.Shell.StatusBar>().Single();
        Assert.Contains("Owner transcript unavailable", status.Subviews.OfType<Label>().Single().Text.ToString());
    }

    [Fact]
    public void Repeated_tree_activation_is_refused_instead_of_starting_a_second_owner_change()
    {
        var release = Signal(); var entered = Signal(); var calls = 0;
        _shell.SetProjectsTreeHandler(async (_, token) => { Interlocked.Increment(ref calls); entered.TrySetResult(); await release.Task.WaitAsync(token); });
        Activate("first"); var first = _shell.TreeActivationCompletion;
        try { Complete(entered.Task); Activate("second"); Assert.Same(first, _shell.TreeActivationCompletion); Assert.Equal(1, calls); }
        finally { release.TrySetResult(); Complete(first); }
    }

    [Fact]
    public void Disposal_cancels_an_active_tree_fetch_and_completes_its_owned_readiness_task()
    {
        var entered = Signal(); CancellationToken captured = default;
        _shell.SetProjectsTreeHandler(async (_, token) => { captured = token; entered.TrySetResult(); await Task.Delay(Timeout.Infinite, token); });
        Activate(); var completion = _shell.TreeActivationCompletion; Complete(entered.Task); _shell.Dispose(); Complete(completion);
        Assert.True(captured.IsCancellationRequested);
    }

    [Fact]
    public async Task Tree_activation_uses_host_admission_and_a_refusal_never_invokes_the_handler()
    {
        var host = new WorkProbe(); var calls = 0;
        _shell.SetProjectsTreeHandler((_, _) => { calls++; return Task.CompletedTask; }, host);
        Activate(); var readiness = _shell.TreeActivationCompletion;
        Assert.NotNull(host.Work); Assert.False(readiness.IsCompleted); Assert.Equal(0, calls);
        var owned = host.Work!(default); Complete(readiness); await owned;
        Assert.Equal(1, calls);
        host.Refuse = true; Activate("refused"); Complete(_shell.TreeActivationCompletion); Assert.Equal(1, calls);
    }

    private sealed class PausedContext : SynchronizationContext
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _pending = new();
        public override void Post(SendOrPostCallback callback, object? state) => _pending.Enqueue((callback, state));
        internal void Drain() { while (_pending.TryDequeue(out var work)) work.Callback(work.State); }
    }

    [Fact]
    public async Task Hosted_tree_fetch_continues_without_capturing_the_calling_terminal_context()
    {
        await using var host = new CliHostedWork(default);
        var paused = new PausedContext(); var entered = Signal(); var resume = Signal(); var fetched = Signal();
        _shell.SetProjectsTreeHandler(async (_, token) =>
        {
            entered.TrySetResult(); await resume.Task.WaitAsync(token); fetched.TrySetResult();
        }, host);
        var previous = SynchronizationContext.Current;
        try
        {
            SynchronizationContext.SetSynchronizationContext(paused); Activate();
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
        try
        {
            Complete(entered.Task); resume.TrySetResult();
            Complete(fetched.Task); Complete(_shell.TreeActivationCompletion);
        }
        finally
        {
            resume.TrySetResult(); paused.Drain(); Complete(_shell.TreeActivationCompletion);
        }
    }

    [Fact]
    public async Task A_committed_owner_change_clears_the_old_draft_before_submissions_are_enabled()
    {
        Composer.Text = "Private old-chat draft";
        var scope = _shell.Chat.BeginConversationSwitch(); _shell.Chat.ClearConversation();
        Composer.Text = "A raced edit while switching"; Submit(); Assert.False(_shell.Chat.TryDequeueQueuedInput(out _));
        var finish = _shell.Chat.EndConversationSwitchAsync(scope, default); Assert.False(finish.IsCompleted); Complete(finish);
        Assert.Equal("", Composer.Text);
        var read = _shell.Chat.ReadInputAsync(); Composer.Text = "New owner input"; Submit();
        Assert.Equal("New owner input", (await read.WaitAsync(TimeSpan.FromSeconds(2)))!.Text);
    }

    [Fact]
    public void A_failed_owner_change_preserves_the_draft_and_a_same_chat_operation_does_not_wait_for_ui()
    {
        Composer.Text = "Keep this draft"; var scope = _shell.Chat.BeginConversationSwitch();
        var finish = _shell.Chat.EndConversationSwitchAsync(scope, default);
        Assert.True(finish.IsCompleted); Complete(finish); Assert.Equal("Keep this draft", Composer.Text);
    }

    [Fact]
    public void A_clear_callback_does_not_erase_text_edited_after_a_non_switch_scope_change()
    {
        Composer.Text = "Old draft"; _shell.Chat.ClearConversation(); Composer.Text = "New-scope draft"; Pump();
        Assert.Equal("New-scope draft", Composer.Text);
    }

    private sealed class WorkProbe : IHostedWork
    {
        internal bool Refuse; internal Func<CancellationToken, Task>? Work;
        public bool TryRun(string name, Func<CancellationToken, Task> operation) { if (Refuse) return false; Work = operation; return true; }
    }

    [Fact]
    public void Active_remote_selection_uses_the_visible_filtered_node_instead_of_its_unfiltered_original()
    {
        var topology = new DeviceTopologyService();
        topology.UpdateTopology("master", [new ConnectedDeviceInfo { DeviceId = "storm-fixture", DeviceName = "DESKTOP-DEMO" }]);
        using var cache = new RemoteTreeCache(null, topology);
        cache.ApplySnapshotForTest("storm-fixture", new RemoteTreeSnapshot
        {
            Projects = [new() { Id = "project", Name = "Demo", Path = "C:/demo", ThreadCount = 1 }],
            Threads = [new() { Id = "storm-state", Name = "Filtered conversation", ProjectId = "project", ProjectPath = "C:/demo" }]
        });
        var pane = Tui.Top.Subviews.OfType<TreePane>().Single(); pane.AttachData(null, topology, cache);
        var search = Descendants(pane).OfType<TextField>().Single(); search.Text = "Filtered";
        pane.SetCurrent(new() { RemoteDeviceId = "storm-fixture", RemoteStateId = "storm-state" });
        var selected = Descendants(pane).OfType<TreeView<ProjectsTreeItem>>().Single().SelectedObject;
        Assert.NotNull(selected); Assert.Equal("storm-fixture", selected.RemoteDeviceId); Assert.Equal("storm-state", selected.RemoteStateId);
    }

    private static IEnumerable<View> Descendants(View view)
    {
        foreach (var child in view.Subviews) { yield return child; foreach (var nested in Descendants(child)) yield return nested; }
    }
}
