using System.Reflection;
using System.Text.Json;
using Automaton.AI.Interfaces;
using Automaton.Cli.Pages;
using Automaton.Cli.Services;
using Automaton.Cli.Shell;
using Automaton.Cli.Widgets;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Streaming;
using Terminal.Gui;
using Xunit;
using Tui = Terminal.Gui.Application;
using CliApplication = Automaton.Cli.Services.Application;

namespace Automaton.Cli.Tests;

[Collection("Tui")]
public sealed class ReplySuggestionTests : IDisposable
{
    private readonly SynchronizationContext? _previous = SynchronizationContext.Current;
    private readonly AppShell _shell;
    public ReplySuggestionTests() { Tui.Init(new FakeDriver()); _shell = new(); _shell.InitializeUi(); Pump(); SynchronizationContext.SetSynchronizationContext(_previous); }
    public void Dispose() { _shell.Dispose(); Tui.Shutdown(); SynchronizationContext.SetSynchronizationContext(_previous); }
    private static void Pump() { for (var i = 0; i < 6; i++) { Tui.Top.LayoutSubviews(); Tui.MainLoop.MainIteration(); } }
    private static void Until(Func<bool> ready) { for (var i = 0; i < 600 && !ready(); i++) { Pump(); Thread.Sleep(5); } Assert.True(ready()); }
    private static IEnumerable<View> Find(View view) => view.Subviews.SelectMany(child => new[] { child }.Concat(Find(child)));
    private ComposerView Composer => Find(_shell.Chat.Root).OfType<ComposerView>().Single();
    private static ProviderConfig Config => new() { Type = "mock", DefaultModel = "fixture", SuggestReplies = true, ReasoningEffortLevels = ["low", "high"] };
    private static CliReplySuggestionRequest Capture(IAIProvider provider, ProviderConfig? config = null, int? output = 400)
        => CliReplySuggestionRequest.Capture(provider, "fixture", "fixture-model", config ?? Config, null, 0.2, output,
            [new Message { Id = "system", Role = "system", Content = "Keep the original prefix" }, new Message { Id = "user", Role = "user", Content = "Help with tests\n[Goal digest] exact context" }],
            new() { ["read"] = new() }, new() { Id = "answer", Role = "assistant", Content = "The tests pass." })!;

    [Fact]
    public async Task Suggestion_request_preserves_the_exact_prefix_reply_and_tools_without_writing_context()
    {
        var messages = new List<Message> { new() { Id = "user", Role = "user", Content = "Exact goal digest" } };
        var schemas = new Dictionary<string, JsonSchema> { ["fixture-tool"] = new() };
        var reply = new Message { Id = "answer", Role = "assistant", Content = "Finished work" };
        var before = JsonSerializer.Serialize(new { messages, schemas, reply });
        var provider = new Provider(); var request = CliReplySuggestionRequest.Capture(provider, "fixture", "same-model", Config, null, 0.4, 200, messages, schemas, reply)!;
        messages[0].Content = "Mutated after capture"; schemas.Clear(); reply.Content = "Mutated reply";
        var result = await request.GenerateAsync(new Factory(provider), default);
        Assert.Equal("Run the tests", result.Suggestion); Assert.Equal(1, provider.Calls);
        Assert.Equal("same-model", provider.Model); Assert.Equal(200, provider.Output);
        Assert.Equal("Exact goal digest", provider.Messages![0].Content); Assert.Equal("Finished work", provider.Messages[1].Content);
        Assert.Equal(ReplySuggestions.Instruction, provider.Messages[2].Content); Assert.Contains("fixture-tool", provider.Tools!.Keys);
        Assert.Equal("Mutated after capture", messages[0].Content); Assert.Equal("Mutated reply", reply.Content);
        Assert.DoesNotContain(ReplySuggestions.Instruction, before);
    }

    [Fact]
    public async Task Supported_thinking_off_uses_a_clone_and_the_small_output_budget()
    {
        var config = Config; config.ReasoningEffortLevels = ["none", "high"]; config.RequestParameters["reasoning_effort"] = JsonSerializer.SerializeToElement("high");
        var provider = new Provider(); var factory = new Factory(provider); var before = JsonSerializer.Serialize(config);
        var result = await Capture(provider, config).GenerateAsync(factory, default);
        Assert.NotNull(result.Suggestion); Assert.Equal(96, provider.Output); Assert.Equal(1, factory.Calls);
        Assert.Equal("none", factory.Config!.RequestParameters["reasoning_effort"].GetString()); Assert.Equal(before, JsonSerializer.Serialize(config));
    }

    [Fact]
    public void Disabled_incomplete_or_oversized_snapshots_skip_the_optional_request()
    {
        var provider = new Provider(); var config = Config; config.SuggestReplies = false;
        Assert.Null(CliReplySuggestionRequest.Capture(provider, "fixture", "model", config, null, null, 96, [], [], new() { Role = "assistant", Content = "Ready" }));
        config.SuggestReplies = true;
        Assert.Null(CliReplySuggestionRequest.Capture(provider, "fixture", "model", config, null, null, 96, [], [], new() { Role = "tool", Content = "Not finished" }));
        Assert.Null(CliReplySuggestionRequest.Capture(provider, "fixture", "model", config, null, null, 96,
            [new() { Role = "user", Content = new string('x', CliReplySuggestionRequest.MaximumSnapshotBytes) }], [], new() { Role = "assistant", Content = "Ready" }));
        Assert.Equal(0, provider.Calls);
    }

    [Theory]
    [InlineData("NONE")]
    [InlineData("\u001b[31munsafe")]
    [InlineData("hidden\u202ecommand")]
    [InlineData("")]
    public void Empty_or_terminal_control_suggestions_are_not_offered(string text) => Assert.Null(CliReplySuggestions.Clean(text).Suggestion);

    [Fact]
    public async Task Tool_calls_from_a_suggestion_are_ignored_and_never_executed()
    {
        var provider = new Provider { Response = new() { ToolCalls = [new() { Id = "never", Tool = "shell", Arguments = "{}" }] } };
        Assert.Null((await Capture(provider).GenerateAsync(new Factory(provider), default)).Suggestion); Assert.Equal(1, provider.Calls);
    }

    [Fact]
    public async Task Suggestion_deadline_cancels_the_provider_without_failing_the_completed_turn()
    {
        var cancelled = false; var provider = new Provider { Wait = async token => { try { await Task.Delay(Timeout.Infinite, token); } finally { cancelled = token.IsCancellationRequested; } } };
        var result = await Capture(provider).GenerateAsync(new Factory(provider), default, TimeSpan.FromMilliseconds(30));
        Assert.Null(result.Suggestion); Assert.True(cancelled); Assert.Equal(1, provider.Calls);
    }

    [Fact]
    public async Task Optional_request_allowance_stops_a_transport_retry_before_another_attempt()
    {
        var retried = false;
        var provider = new Provider { Wait = _ => { ExecutionBudgetScope.Current!.BeforeModelRequest(); retried = true; return Task.CompletedTask; } };
        Assert.Null((await Capture(provider).GenerateAsync(new Factory(provider), default)).Suggestion);
        Assert.False(retried); Assert.Equal(1, provider.Calls);
    }

    [Fact]
    public async Task Optional_output_limit_rejects_a_runaway_response()
    {
        var provider = new Provider { Response = new() { Text = new string('x', 20_000) } };
        Assert.Null((await Capture(provider).GenerateAsync(new Factory(provider), default)).Suggestion); Assert.Equal(1, provider.Calls);
    }

    [Theory]
    [InlineData("draft")]
    [InlineData("pending-send")]
    [InlineData("attachments")]
    [InlineData("closed")]
    public async Task Existing_user_work_or_a_closed_input_loop_prevents_a_suggestion_request(string condition)
    {
        if (condition is "draft" or "pending-send") Composer.SetText("My own input", true);
        if (condition == "pending-send") { Composer.SetFocus(); Tui.Top.ProcessKey(new(Key.Enter, new())); Pump(); }
        if (condition == "attachments") ((List<string>)typeof(ChatPage).GetField("_attachmentPaths", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_shell.Chat)!).Add("fixture-pending-file");
        if (condition == "closed") _shell.Chat.SignalInputLoopEnd();
        var calls = 0;
        await _shell.Chat.GenerateReplySuggestionAsync(_ => { calls++; return Task.FromResult(new ReplySuggestionBody { Suggestion = "Should not generate" }); }, default);
        Assert.Equal(0, calls); Assert.Null(_shell.Chat.ReplySuggestion);
    }

    [Fact]
    public async Task Overlapping_optional_requests_cancel_the_old_job_without_starting_another()
    {
        var result = new TaskCompletionSource<ReplySuggestionBody>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0; CancellationToken seen = default;
        var first = _shell.Chat.GenerateReplySuggestionAsync(token => { calls++; seen = token; return result.Task; }, default);
        var second = _shell.Chat.GenerateReplySuggestionAsync(_ => { calls++; return Task.FromResult(new ReplySuggestionBody { Suggestion = "Second" }); }, default);
        Assert.True(seen.IsCancellationRequested); Assert.Equal(1, calls);
        result.SetResult(new() { Suggestion = "Old" }); await Task.WhenAll(first, second); Pump(); Assert.Null(_shell.Chat.ReplySuggestion);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Provider_suggestion_switch_is_a_validated_draft_and_reset_preserves_other_metadata(bool providersOnly)
    {
        var config = CliConfigurationEditTests.Configuration();
        var form = new SettingsDialog(config, new(), new(), "fixture-profile", providersOnly: providersOnly); var view = form.BuildView(); Tui.Top.Add(view); Pump();
        var tabs = Find(view).OfType<TabView>().Single(); tabs.SelectedTab = tabs.Tabs.Single(tab => tab.Text.ToString() == "Model options"); Pump();
        var options = (CheckBox)typeof(SettingsDialog).GetField("_providerSuggestReplies", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(form)!;
        Assert.True(options.Checked); options.SetFocus(); Tui.Top.ProcessKey(new(Key.Enter, new())); Pump(); Assert.False(options.Checked);
        var parameters = (TextView)typeof(SettingsDialog).GetField("_providerParametersField", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(form)!;
        var original = parameters.Text; parameters.Text = "invalid json";
        void Save() { var button = Find(view).OfType<Button>().Single(item => item.Text.ToString() == "Save"); button.ProcessKey(new(Key.Enter, new())); }
        Save(); Assert.Null(form.Result); Assert.True(config.Providers["Cloud.Model"].SuggestReplies);
        parameters.Text = original; Save(); Assert.False(form.Result!.Config!.Providers["Cloud.Model"].SuggestReplies);
        Assert.True(form.Result.Config.Providers["Cloud.Model"].IsCloud); Assert.True(config.Providers["Cloud.Model"].SuggestReplies);
        tabs.SelectedTab = tabs.Tabs.Single(tab => tab.Text.ToString() == "Providers"); Pump();
        Find(view).OfType<Button>().Single(button => button.Text.ToString() == "Reset").ProcessKey(new(Key.Enter, new())); Pump(); Assert.True(options.Checked);
    }

    [Fact]
    public async Task Ghost_text_requires_explicit_menu_acceptance_then_a_separate_send()
    {
        await _shell.Chat.GenerateReplySuggestionAsync(_ => Task.FromResult(new ReplySuggestionBody { Suggestion = "Run the tests" }), default); Pump();
        Assert.Equal("", Composer.Text); Assert.Contains("Run the tests", Composer.Placeholder);
        Composer.SetFocus(); Tui.Top.ProcessKey(new(Key.Enter, new())); Pump();
        Assert.Equal("", Composer.Text); Assert.False(_shell.Chat.ReplySuggestion == null);
        UiActionTestDriver.ChooseShell("Use suggested reply"); Pump();
        Assert.Equal("Run the tests", Composer.Text); Assert.Null(_shell.Chat.ReplySuggestion); Assert.True(Composer.HasFocus);
        Assert.False(_shell.Chat.TryDequeueQueuedInput(out _));
        Composer.SetText("Run only the focused tests", true);
        Tui.Top.ProcessKey(new(Key.Enter, new())); Pump();
        var input = await _shell.Chat.ReadInputAsync(default); Assert.Equal("Run only the focused tests", input.Text);
    }

    [Theory]
    [InlineData("typing")]
    [InlineData("switch")]
    [InlineData("turn")]
    [InlineData("automation")]
    [InlineData("navigate")]
    public async Task New_user_activity_cancels_and_discards_a_late_noncooperative_suggestion(string activity)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = new TaskCompletionSource<ReplySuggestionBody>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken seen = default;
        var pending = _shell.Chat.GenerateReplySuggestionAsync(token => { seen = token; entered.SetResult(); return result.Task; }, default);
        await entered.Task;
        if (activity == "typing") { Composer.SetText("My own draft", true); Composer.SetText("", true); }
        else if (activity == "switch") _shell.Chat.ClearConversation();
        else if (activity == "turn") _shell.Chat.SetAssistantBusy(true);
        else if (activity == "automation") _shell.Chat.SetAutomationEnabled(true);
        else { _shell.Navigate("goals"); Pump(); }
        Assert.True(seen.IsCancellationRequested);
        result.SetResult(new() { Suggestion = "Stale command" }); await pending.WaitAsync(TimeSpan.FromSeconds(3)); Pump();
        Assert.Null(_shell.Chat.ReplySuggestion); Assert.Equal("", Composer.Text);
    }

    [Fact]
    public async Task Owner_revision_changes_block_both_late_results_and_acceptance_of_an_old_ghost()
    {
        var current = true;
        await _shell.Chat.GenerateReplySuggestionAsync(_ => Task.FromResult(new ReplySuggestionBody { Suggestion = "Use old owner data" }), default, () => current); Pump();
        current = false; Assert.False(_shell.Chat.UseReplySuggestion()); Assert.Equal("", Composer.Text); Assert.Null(_shell.Chat.ReplySuggestion);
    }

    [Fact]
    public async Task Application_captures_the_final_request_and_generates_only_after_an_explicit_success_path()
    {
        var config = new AppConfig { DefaultProvider = "fixture", Llm = new() { Provider = "fixture", Model = "fixture-model" }, Providers = new() { ["fixture"] = Config } };
        await using var app = new CliApplication(config); var provider = new Provider { Response = new() { Text = "Finished answer" } };
        var context = new ToolContext { Messages = [new() { Id = "user", Role = "user", Content = "Please help" }] };
        await app.ProcessConversationTurnAsync(_shell.Chat, provider, new ToolRegistry(), context);
        Assert.Equal(1, provider.Calls); Assert.Null(_shell.Chat.ReplySuggestion);
        provider.Response = new() { Text = "Run the tests" };
        app.StartReplySuggestion(_shell.Chat, context); Until(() => _shell.Chat.ReplySuggestion != null);
        Assert.Equal(2, provider.Calls); Assert.Equal("Run the tests", _shell.Chat.ReplySuggestion);
        Assert.Equal(ReplySuggestions.Instruction, provider.Messages!.Last().Content);
        Assert.Equal("Finished answer", provider.Messages[^2].Content);
        Assert.Single(provider.Messages, message => message.Content == "Finished answer");
        Assert.DoesNotContain(context.Messages, message => message.Content == ReplySuggestions.Instruction);
    }

    [Theory]
    [InlineData("menu")]
    [InlineData("help")]
    public async Task Foreground_overlays_prevent_background_suggestion_acceptance(string overlay)
    {
        await _shell.Chat.GenerateReplySuggestionAsync(_ => Task.FromResult(new ReplySuggestionBody { Suggestion = "Explicit draft only" }), default); Pump();
        if (overlay == "help") UiActionTestDriver.ChooseShell("Help");
        else Find(Tui.Top).OfType<Button>().Single(button => button.Text.ToString() == "Menu").ProcessKey(new(Key.Enter, new()));
        Pump(); Assert.False(_shell.Chat.UseReplySuggestion()); Assert.Equal("", Composer.Text);
        Tui.Top.ProcessKey(new(Key.Esc, new())); Pump(); Assert.True(_shell.Chat.UseReplySuggestion()); Assert.Equal("Explicit draft only", Composer.Text);
    }

    [Fact]
    public async Task Application_shutdown_cancels_and_drains_its_optional_model_request()
    {
        var config = new AppConfig { DefaultProvider = "fixture", Llm = new() { Provider = "fixture", Model = "fixture-model" }, Providers = new() { ["fixture"] = Config } };
        await using var app = new CliApplication(config); var provider = new Provider { Response = new() { Text = "Finished answer" } };
        var context = new ToolContext { Messages = [new() { Role = "user", Content = "Please help" }] };
        await app.ProcessConversationTurnAsync(_shell.Chat, provider, new ToolRegistry(), context);
        var cancelled = false; provider.Wait = async token => { try { await Task.Delay(Timeout.Infinite, token); } finally { cancelled = token.IsCancellationRequested; } };
        app.StartReplySuggestion(_shell.Chat, context); Until(() => provider.Calls == 2);
        await app.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3)); Pump();
        Assert.True(cancelled); Assert.Null(_shell.Chat.ReplySuggestion); Assert.Equal("", Composer.Text);
    }

    [Fact]
    public async Task Deferred_empty_draft_cleanup_preserves_a_suggestion_generated_for_the_new_chat_scope()
    {
        await Task.Run(_shell.Chat.ClearConversation);
        await _shell.Chat.GenerateReplySuggestionAsync(_ => Task.FromResult(new ReplySuggestionBody { Suggestion = "Inspect the remaining files" }), default);
        Assert.Equal("Inspect the remaining files", _shell.Chat.ReplySuggestion);
        Pump(); Assert.Equal("Inspect the remaining files", _shell.Chat.ReplySuggestion); Assert.Equal("", Composer.Text);
    }

    private sealed class Provider : IAIProvider
    {
        internal int Calls; internal AIResponse Response = new() { Text = "User: \"Run the tests\"" };
        internal Func<CancellationToken, Task>? Wait;
        internal List<Message>? Messages; internal Dictionary<string, JsonSchema>? Tools; internal string? Model; internal int? Output;
        public string Id => "suggestion-fixture";
        public async Task<AIResponse> GenerateResponseAsync(List<Message> messages, Dictionary<string, JsonSchema> tools, string model,
            double? temperature = null, int? maxTokens = null, CancellationToken cancellationToken = default,
            Action<string>? textDeltaCallback = null, RawStreamRecorder? rawStreamRecorder = null)
        { Calls++; Messages = messages; Tools = tools; Model = model; Output = maxTokens; if (Wait != null) await Wait(cancellationToken); return Response; }
    }
    private sealed class Factory(IAIProvider provider) : IProviderFactory
    { internal int Calls; internal ProviderConfig? Config; public IAIProvider CreateProvider(string providerId, ProviderConfig config) { Calls++; Config = config; return provider; } }
}
