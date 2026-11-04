using System.Reflection;
using Automaton.Cli.Pages;
using Automaton.Cli.Services;
using Automaton.Cli.Shell;
using Automaton.Core.Interfaces;
using Terminal.Gui;
using Xunit;
using CliApplication = Automaton.Cli.Services.Application;
using Tui = Terminal.Gui.Application;

namespace Automaton.Cli.Tests;

[Collection("Tui")]
public sealed class ChangeReviewPageTests : IDisposable
{
    private readonly SynchronizationContext? _previous = SynchronizationContext.Current;
    private readonly AppShell _shell = new();
    private readonly List<bool> _loads = [];
    public ChangeReviewPageTests()
    {
        Tui.Init(new FakeDriver()); _shell.InitializeUi(); SynchronizationContext.SetSynchronizationContext(_previous);
        _shell.Review.Configure((working, _) =>
        {
            _loads.Add(working);
            return Task.FromResult(new CliReviewResult("/offline/example", working ? "Working tree against HEAD" : "Latest local turn",
                [new("one.cs", "Pre-existing edits; changed again", "modified", "--- a/one.cs\n+++ b/one.cs\n-old\n+new\n"),
                 new("two.cs", "Clean at turn start", "added", "safe\u001b[31m\n+new\n")], "Observation only; no staging or writes.", true));
        });
        UiActionTestDriver.ChooseShell("Review changes"); Until(() => Rows.Any(row => row.Key == "file:one.cs"));
    }
    public void Dispose() { _shell.Dispose(); Tui.Shutdown(); SynchronizationContext.SetSynchronizationContext(_previous); }
    private ListView List => _shell.Review.Root.Subviews.OfType<ListView>().Single();
    private PageListItem[] Rows => List.Source?.ToList().Cast<PageListItem>().ToArray() ?? [];
    private static IEnumerable<View> Find(View view) => view.Subviews.SelectMany(child => new[] { child }.Concat(Find(child)));
    private static void Pump() { for (var i = 0; i < 6; i++) { Tui.Top.LayoutSubviews(); Tui.MainLoop.MainIteration(); } }
    private static void Until(Func<bool> ready) { for (var i = 0; i < 600 && !ready(); i++) { Pump(); Thread.Sleep(5); } Assert.True(ready()); }
    private static void Click(Button button) { button.SetFocus(); button.ProcessKey(new(Key.Enter, new())); Pump(); }
    private ListView OpenActions()
    {
        Click(_shell.Review.Root.Subviews.OfType<Button>().Single(button => button.Text.ToString() == "Actions"));
        return Find(_shell.Review.Root.Subviews.OfType<Dialog>().Single()).OfType<ListView>().Single();
    }
    private void Choose(string title)
    {
        var choices = OpenActions(); choices.SelectedItem = choices.Source.ToList().Cast<object>().Select(item => item.ToString()).ToList().IndexOf(title);
        Assert.True(choices.SelectedItem >= 0); choices.SetFocus(); choices.ProcessKey(new(Key.Enter, new())); Pump();
    }
    [Theory]
    [InlineData(50, 20)]
    [InlineData(80, 25)]
    public void Menu_and_Enter_open_wrapped_read_only_diffs_with_distinct_close_controls(int width, int height)
    {
        ((FakeDriver)Tui.Driver).SetBufferSize(width, height); Tui.Top.Frame = new(0, 0, width, height); Pump();
        List.SelectedItem = Array.FindIndex(Rows, row => row.Key == "file:one.cs"); List.SetFocus(); Tui.Top.ProcessKey(new(Key.Enter, new()));
        Until(() => _shell.Review.HasActiveDialog); var text = Find(_shell.Review.Root).OfType<TextView>().Single();
        Assert.True(text.ReadOnly); Assert.True(text.WordWrap); Assert.Contains("Pre-existing edits", text.Text.ToString()); Assert.Contains("+new", text.Text.ToString());
        var close = Find(_shell.Review.Root).OfType<Button>().Single(button => button.Text.ToString() == "Close"); Assert.InRange(close.Frame.Bottom, 1, close.SuperView!.Bounds.Height);
        Click(close); Assert.False(_shell.Review.HasActiveDialog);
    }
    [Fact]
    public void Visible_Actions_changes_views_and_bare_letters_do_not_invoke_actions()
    {
        foreach (var key in "vrc") Tui.Top.ProcessKey(new((Key)key, new())); Pump(); Assert.All(_loads, working => Assert.False(working));
        Choose("Show working tree against HEAD"); Until(() => Rows[0].Text == "Working tree against HEAD"); Assert.True(_loads.Last());
        Choose("Show latest local turn"); Until(() => Rows[0].Text == "Latest local turn"); Assert.False(_loads.Last());
    }
    [Fact]
    public void Captured_action_target_is_stable_and_terminal_controls_are_neutralized()
    {
        List.SelectedItem = Array.FindIndex(Rows, row => row.Key == "file:two.cs"); var choices = OpenActions();
        List.SelectedItem = Array.FindIndex(Rows, row => row.Key == "file:one.cs");
        choices.SelectedItem = 0; choices.SetFocus(); choices.ProcessKey(new(Key.Enter, new())); Until(() => _shell.Review.HasActiveDialog);
        var text = Find(_shell.Review.Root).OfType<TextView>().Single().Text.ToString()!; Assert.Contains("safe", text); Assert.DoesNotContain('\u001b', text); Assert.DoesNotContain("-old", text);
    }
    [Fact]
    public async Task Failed_turn_review_remains_bound_to_its_local_chat_and_cannot_inspect_a_peer_folder()
    {
        await using var app = new CliApplication(new() { DefaultProvider = "fixture", Providers = new() { ["fixture"] = new() { Type = "mock" } } });
        var root = Path.Combine(CliTestEnvironment.HomeDirectory, "review-app-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        ChangeReviewTests.Execute(root, "git", "init", "--quiet"); await File.WriteAllTextAsync(Path.Combine(root, "file"), "before\n");
        ChangeReviewTests.Execute(root, "git", "add", "--all"); ChangeReviewTests.Execute(root, "git", "-c", "user.name=CLI fixture", "-c", "user.email=fixture@example.invalid", "commit", "-qm", "fixture");
        var context = new ToolContext { Directory = root, ConversationStateId = "first" }; app.ConfigureChangeReview(_shell, context);
        var turns = (CliTurnCoordinator)typeof(CliApplication).GetField("_turns", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(app)!;
        CliReviewBaseline? baseline = null;
        await Assert.ThrowsAsync<InvalidOperationException>(() => turns.RunAsync(_shell.Chat, context, default, async token =>
        {
            baseline = await app.BeginChangeReviewAsync(context, token); await File.WriteAllTextAsync(Path.Combine(root, "file"), "after failure\n", token); throw new InvalidOperationException("fixture failed after write");
        }, () => app.FinishChangeReviewAsync(baseline, default)));
        _shell.Review.Refresh(); Until(() => Rows.Any(row => row.Key == "file:file"));
        context.ConversationStateId = "second"; _shell.Review.Refresh(); Until(() => Rows.All(row => row.Key != "file:file"));
        List.SelectedItem = 0; List.SetFocus(); Tui.Top.ProcessKey(new(Key.Enter, new())); Until(() => _shell.Review.HasActiveDialog);
        Assert.Contains("No captured local turn", Find(_shell.Review.Root).OfType<TextView>().Single().Text.ToString());
        _shell.Review.HandleDialogKeys(new(new(Key.Esc, new()))); Pump();
        typeof(CliApplication).GetField("_activeRemoteSession", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(app, ("fixture-peer", "Fixture peer"));
        Choose("Show working tree against HEAD"); Until(() => Rows[0].Text.StartsWith("Review changes")); List.SelectedItem = 0; List.SetFocus(); Tui.Top.ProcessKey(new(Key.Enter, new())); Until(() => _shell.Review.HasActiveDialog);
        Assert.Contains("Peer-owned folders cannot", Find(_shell.Review.Root).OfType<TextView>().Single().Text.ToString());
    }

    [Fact]
    public async Task Inspection_admission_is_bounded_and_shutdown_waits_for_its_actual_cleanup()
    {
        await using var app = new CliApplication(new() { DefaultProvider = "fixture", Providers = new() { ["fixture"] = new() { Type = "mock" } } });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var cleaning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inspection = app.InspectOwnedAsync(async token =>
        {
            entered.SetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { cleaning.SetResult(); await release.Task; }
            return new("fixture", "fixture", [], "fixture", true);
        }, default);
        await entered.Task;
        try
        {
            var refused = await app.InspectOwnedAsync(_ => throw new Exception("Must not start a concurrent inspection"), default);
            Assert.False(refused.Complete); Assert.Contains("already running", refused.Notice);
            var shutdown = app.DisposeAsync().AsTask(); await cleaning.Task.WaitAsync(TimeSpan.FromSeconds(5)); Assert.False(shutdown.IsCompleted); Assert.False(inspection.IsCompleted);
            release.SetResult(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => inspection); await shutdown;
            var closed = await app.InspectOwnedAsync(_ => throw new Exception("Must not start after shutdown"), default); Assert.Contains("shutdown", closed.Notice);
        }
        finally { release.TrySetResult(); }
    }
}
