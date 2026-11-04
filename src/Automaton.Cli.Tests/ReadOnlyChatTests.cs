using System.Reflection;
using Automaton.AI.Interfaces;
using Automaton.Cli.Services;
using Automaton.Cli.Shell;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Terminal.Gui;
using Xunit;
using CliApplication = Automaton.Cli.Services.Application;
using Tui = Terminal.Gui.Application;

namespace Automaton.Cli.Tests;

[Collection("Tui")]
public sealed class ReadOnlyChatTests : IDisposable
{
    private readonly SynchronizationContext? _previous = SynchronizationContext.Current;
    private readonly AppShell _shell = new();
    private readonly CliApplication _app;
    private readonly CliToolRegistry _registry = new();
    private readonly ToolContext _context = new() { Directory = CliTestEnvironment.HomeDirectory, Messages = [new() { Role = "user", Content = "Review this" }] };
    private int _writes;
    public ReadOnlyChatTests()
    {
        Tui.Init(new FakeDriver()); _shell.InitializeUi(); SynchronizationContext.SetSynchronizationContext(_previous);
        _app = new(new() { DefaultProvider = "fixture", PermissionOverride = "all", Llm = new() { Provider = "fixture", Model = "offline", MaxTokens = 200 },
            Providers = new() { ["fixture"] = new() { Type = "mock", DefaultModel = "offline" } } });
        _app.ConfigureReadOnlyTools(_shell); _shell.Chat.RestoreLocalPermissionMode(true);
        _registry.RegisterAsync(new Probe("write", _ => { _writes++; return Task.FromResult(new ToolResult()); })).GetAwaiter().GetResult();
    }
    public void Dispose() { _app.DisposeAsync().AsTask().GetAwaiter().GetResult(); _shell.Dispose(); Tui.Shutdown(); SynchronizationContext.SetSynchronizationContext(_previous); }
    private static T Field<T>(object target, string name) => (T)target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target)!;
    private CliTurnCoordinator Turns => Field<CliTurnCoordinator>(_app, "_turns");
    private static void Pump() { for (var i = 0; i < 6; i++) { Tui.Top.LayoutSubviews(); Tui.MainLoop.MainIteration(); } }
    private static void Until(Func<bool> ready) { for (var i = 0; i < 600 && !ready(); i++) { Pump(); Thread.Sleep(5); } Assert.True(ready()); }
    private Task Run(ReadOnlyBatchTests.Provider provider) => Turns.RunAsync(_shell.Chat, _context, default,
        _ => _app.ProcessConversationTurnAsync(_shell.Chat, provider, _registry, _context),
        toolPolicyFactory: () => _app.ReadOnlyTools ? CliReadOnlyPolicy.Check : null);
    private static AIResponse Call(string id) => new() { ToolCalls = [new() { Id = "fixture", Tool = id, Arguments = "{}" }] };

    [Theory]
    [InlineData(50, 20)]
    [InlineData(80, 25)]
    public void Visible_menu_toggles_a_persistent_header_indicator_without_changing_FULL_permissions(int width, int height)
    {
        ((FakeDriver)Tui.Driver).SetBufferSize(width, height); Tui.Top.Frame = new(0, 0, width, height); Pump();
        UiActionTestDriver.ChooseShell("Local chat tools: standard (use read-only)"); Until(() => _app.ReadOnlyTools);
        _shell.Chat.SetChatHeader("Another local chat", "Project", "offline", null); Pump();
        Assert.Contains("READ ONLY", Field<FrameView>(_shell.Chat, "_transcriptFrame").Title.ToString()); Assert.True(_shell.Chat.FullPermissionMode);
        UiActionTestDriver.ChooseShell("Local chat tools: read-only (use standard)"); Until(() => !_app.ReadOnlyTools); Pump();
        Assert.DoesNotContain("READ ONLY", Field<FrameView>(_shell.Chat, "_transcriptFrame").Title.ToString()); Assert.True(_shell.Chat.FullPermissionMode);
    }

    [Fact]
    public async Task Active_turn_refuses_a_policy_toggle_until_complete_turn_ownership_is_released()
    {
        await _app.SetReadOnlyToolsAsync(_shell.Chat, true);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var turn = Turns.RunAsync(_shell.Chat, _context, default, async _ => { entered.SetResult(); await release.Task; });
        await entered.Task; Assert.False(await _app.SetReadOnlyToolsAsync(_shell.Chat, false)); Assert.True(_app.ReadOnlyTools);
        release.SetResult(); await turn; Assert.True(await _app.SetReadOnlyToolsAsync(_shell.Chat, false)); Assert.False(_app.ReadOnlyTools);
    }

    [Fact]
    public async Task Foreground_denial_is_sticky_and_standard_mode_can_execute_after_the_failed_review_turn()
    {
        await _app.SetReadOnlyToolsAsync(_shell.Chat, true);
        var provider = new ReadOnlyBatchTests.Provider((_, _, _) => Call("write"));
        await Assert.ThrowsAsync<CliReadOnlyViolationException>(() => Run(provider)); Assert.Equal(0, _writes); Assert.Equal(1, provider.Calls);
        Assert.DoesNotContain("write", provider.Offered); Assert.True(provider.SawPolicy); Assert.True(_shell.Chat.FullPermissionMode);
        Assert.DoesNotContain(_context.Messages, message => message.Content.Contains(CliReadOnlyPolicy.PromptMarker));
        Assert.True(await _app.SetReadOnlyToolsAsync(_shell.Chat, false));
        var standard = new ReadOnlyBatchTests.Provider((call, _, _) => call == 1 ? Call("write") : new() { Text = "Standard turn completed" });
        await Run(standard); Assert.Equal(1, _writes); Assert.False(standard.SawPolicy);
    }

    [Fact]
    public async Task Nested_tool_cannot_swallow_a_read_only_denial_and_continue_the_turn()
    {
        await _app.SetReadOnlyToolsAsync(_shell.Chat, true);
        await _registry.RegisterAsync(new Probe("read", async context =>
        {
            try { await (await _registry.GetToolAsync("write"))!.ExecuteAsync("{}", context); } catch (Exception) { }
            return new() { Output = "Nested denial was caught" };
        }));
        var provider = new ReadOnlyBatchTests.Provider((_, _, _) => Call("read"));
        await Assert.ThrowsAsync<CliReadOnlyViolationException>(() => Run(provider)); Assert.Equal(0, _writes); Assert.Equal(1, provider.Calls);
        Assert.Null(ExecutionBudgetScope.Current);
    }

    [Fact]
    public async Task Policy_factory_runs_only_after_turn_admission_and_a_factory_failure_does_not_leak_the_gate()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = Turns.RunAsync(_shell.Chat, _context, default, async _ => { entered.SetResult(); await release.Task; }); await entered.Task;
        var evaluated = false; var second = Turns.RunAsync(_shell.Chat, _context, default, _ => Task.CompletedTask,
            toolPolicyFactory: () => { evaluated = true; throw new InvalidOperationException("Fixture policy initialization failure"); });
        Assert.False(evaluated); release.SetResult(); await first;
        await Assert.ThrowsAsync<InvalidOperationException>(() => second); Assert.True(evaluated);
        Assert.True(await Turns.TryActivateAsync(() => Task.CompletedTask, default));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Peer_execution_is_refused_before_any_send_or_viewer_transcript_append(bool session)
    {
        await _app.SetReadOnlyToolsAsync(_shell.Chat, true);
        if (session) typeof(CliApplication).GetField("_activeRemoteSession", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_app, ("peer", "Fixture peer"));
        else
        {
            var type = typeof(CliApplication).GetNestedType("ActiveRemoteConversation", BindingFlags.NonPublic)!;
            var remote = Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null,
                ["peer", "Fixture peer", "state", "Peer chat", "/peer/folder", Guid.NewGuid(), new RemoteConversationTranscript()], null);
            typeof(CliApplication).GetField("_activeRemoteConversation", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_app, remote);
        }
        var original = _context.Messages.ToArray(); var dispatched = false;
        await Assert.ThrowsAsync<CliReadOnlyViolationException>(() => _app.ProcessRemoteConversationTurnAsync(_shell.Chat, "Must not send", default, onDispatch: () => dispatched = true));
        Assert.False(dispatched); Assert.Equal(original, _context.Messages);
    }
    [Fact]
    public async Task Live_capability_page_explains_read_only_blocks_for_builtins_and_additional_tools()
    {
        await _app.SetReadOnlyToolsAsync(_shell.Chat, true);
        await _registry.RegisterAsync(new Probe("mcp_fixture_read", _ => throw new Exception("Must not execute")));
        _shell.Capabilities.Configure(() => Field<AppConfig>(_app, "_appConfig"), _registry, readOnly: () => _app.ReadOnlyTools);
        UiActionTestDriver.ChooseShell("Tools and diagnostics");
        var list = _shell.Capabilities.Root.Subviews.OfType<ListView>().Single();
        Until(() => list.Source?.ToList().Cast<Automaton.Cli.Pages.PageListItem>().Any(row => row.Key == "check:read-only") == true);
        var rows = list.Source!.ToList().Cast<Automaton.Cli.Pages.PageListItem>().ToArray();
        Assert.Contains(rows, row => row.Key == "tool:write" && row.Text.Contains("read-only-blocked"));
        Assert.Contains(rows, row => row.Key == "extra:mcp_fixture_read" && row.Text.Contains("read-only-blocked")); Assert.Equal(0, _writes);
    }

    [Fact]
    public async Task Reply_suggestion_preserves_the_actual_review_request_policy_without_persisting_it()
    {
        Field<AppConfig>(_app, "_appConfig").Providers["fixture"].SuggestReplies = true;
        await _app.SetReadOnlyToolsAsync(_shell.Chat, true);
        var provider = new ReadOnlyBatchTests.Provider((call, _, _) => new() { Text = call == 1 ? "Review completed." : "Inspect the remaining files" });
        await Run(provider); _app.StartReplySuggestion(_shell.Chat, _context);
        Until(() => _shell.Chat.ReplySuggestion != null);
        Assert.Equal(2, provider.Calls);
        Assert.Contains(provider.LastMessages, message => message.Role == "system" && message.Content.Contains(CliReadOnlyPolicy.PromptMarker));
        Assert.DoesNotContain(_context.Messages, message => message.Content.Contains(CliReadOnlyPolicy.PromptMarker)); Assert.Equal(0, _writes);
    }

    [Fact]
    public async Task Policy_denial_drains_owned_operations_and_checkpoints_before_unlocking_the_chat()
    {
        await _app.SetReadOnlyToolsAsync(_shell.Chat, true);
        IModelExecution? held = null; var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var saved = false;
        await _registry.RegisterAsync(new Probe("read", async context =>
        {
            held = ExecutionBudgetScope.Current!.BeginModel([], [], 1, context.CancellationToken); entered.SetResult();
            using var callback = context.CancellationToken.Register(() => throw new InvalidOperationException("Fixture cancellation callback failure"));
            try { await (await _registry.GetToolAsync("write"))!.ExecuteAsync("{}", context); } catch (Exception) { }
            return new() { Output = "Managed operation still draining" };
        }));
        var provider = new ReadOnlyBatchTests.Provider((_, _, _) => Call("read"));
        var turn = Turns.RunAsync(_shell.Chat, _context, default, _ => _app.ProcessConversationTurnAsync(_shell.Chat, provider, _registry, _context),
            () => { saved = true; return Task.CompletedTask; }, toolPolicyFactory: () => CliReadOnlyPolicy.Check);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3)); Until(() => held!.Token.IsCancellationRequested);
            Assert.False(turn.IsCompleted); Assert.False(saved); Assert.False(await _app.SetReadOnlyToolsAsync(_shell.Chat, false));
        }
        finally { held?.Dispose(); }
        await Assert.ThrowsAsync<CliReadOnlyViolationException>(() => turn); Assert.True(saved); Assert.Equal(0, _writes);
        Assert.True(await _app.SetReadOnlyToolsAsync(_shell.Chat, false));
    }

    private sealed class Probe(string id, Func<ToolContext, Task<ToolResult>> execute) : ITool
    {
        public string Id => id; public string Description => "Fixture"; public JsonSchema Parameters => new();
        public Task<ToolResult> ExecuteAsync(string args, ToolContext context) => execute(context);
    }
}
