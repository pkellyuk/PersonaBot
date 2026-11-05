using System.Collections;
using System.Reflection;
using System.Text.Json;
using Automaton.Cli.Pages;
using Automaton.Cli.Services;
using Automaton.Cli.Shell;
using Automaton.Cli.Widgets;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Terminal.Gui;
using Terminal.Gui.Trees;
using SkiaSharp;
using Xunit;
using CliApplication = Automaton.Cli.Services.Application;
using Tui = Terminal.Gui.Application;

namespace Automaton.Cli.Tests;

[Collection("Tui")]
public sealed class RemoteReconciliationTests : IDisposable
{
    private readonly SynchronizationContext? _previous = SynchronizationContext.Current;
    private readonly AppShell _shell;
    public RemoteReconciliationTests()
    {
        Tui.Init(new FakeDriver()); _shell = new AppShell(); _shell.InitializeUi(); Pump();
        SynchronizationContext.SetSynchronizationContext(_previous);
    }
    public void Dispose() { _shell.Dispose(); Tui.Shutdown(); SynchronizationContext.SetSynchronizationContext(_previous); }

    [Fact]
    public async Task Fetch_uses_correlated_metadata_RPC_without_running_local_commands_or_showing_prompts()
    {
        using var wire = new Wire();
        var transcript = await wire.Client.FetchAsync("peer", "Peer", "remote-state", "Chat", default);
        Assert.Equal("/peer/project/subdir", transcript.Directory);
        Assert.Equal("peer-model", transcript.ResolvedModelId);
        Assert.Equal(SessionInputBody.KindConversationGet, Assert.Single(wire.Inputs).Kind);
        Assert.Equal(0, wire.LocalCalls);
    }

    [Fact]
    public async Task Wrong_conversation_is_rejected()
    {
        using var wire = new Wire { Snapshot = Snapshot("wrong-state") };
        await Assert.ThrowsAsync<InvalidDataException>(() => wire.Client.FetchAsync("peer", "Peer", "remote-state", "Chat", default));
    }

    [Fact]
    public async Task Reply_suggestion_targets_only_the_captured_peer_and_does_not_occupy_the_interactive_bridge()
    {
        using var wire = new Wire(); ConnectionEnvelope? pending = null;
        wire.OnInput = request =>
        {
            var input = ConnectionMessageSerializer.DeserializeBody<SessionInputBody>(request)!;
            Assert.Equal("peer", request.TargetDeviceId);
            if (input.Kind == SessionInputBody.KindConversationSuggestReply) pending = request;
            else wire.Reply(request, wire.Snapshot);
        };
        var suggestion = wire.Client.SuggestAsync("peer", "Peer", "remote-state", "Chat", "remote-folder", default);
        var transcript = await wire.Client.FetchAsync("peer", "Peer", "remote-state", "Chat", default);
        Assert.Equal("remote-state", transcript.StateId); Assert.NotNull(pending); Assert.False(suggestion.IsCompleted);
        wire.Deliver(wire.Event(pending, new() { Kind = "status", Chunk = "{\"suggestion\":\"Run the focused tests\"}" }));
        Assert.Equal("Run the focused tests", (await suggestion).Suggestion);
        var request = Assert.Single(wire.Inputs, input => input.Kind == SessionInputBody.KindConversationSuggestReply);
        Assert.Equal("remote-state", request.StateId); Assert.Equal("remote-folder", request.FallbackWorkingDirectory);
        Assert.Equal(0, wire.LocalCalls); Assert.Equal(0, wire.Prompts);
    }

    [Theory]
    [InlineData("{\"suggestion\":\"NONE\"}")]
    [InlineData("{\"suggestion\":\"bad\\u001b[31mtext\"}")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{\"suggestion\":\"first\",\"Suggestion\":\"second\"}")]
    public async Task Invalid_or_unsafe_peer_suggestions_are_declined(string output)
    {
        using var wire = new Wire(); wire.OnInput = request => wire.Deliver(wire.Event(request, new() { Kind = "status", Chunk = output }));
        Assert.Null((await wire.Client.SuggestAsync("peer", "Peer", "remote-state", "Chat", "folder", default)).Suggestion);
        Assert.Equal(0, wire.Prompts); Assert.Equal(0, wire.LocalCalls);
    }

    [Fact]
    public async Task Suggestion_timeout_cancels_only_its_exact_peer_query()
    {
        using var wire = new Wire(); ConnectionEnvelope? pending = null; wire.OnInput = request => pending = request;
        var result = await wire.Client.SuggestAsync("peer", "Peer", "remote-state", "Chat", "folder", default, TimeSpan.FromMilliseconds(30));
        Assert.Null(result.Suggestion); var cancel = Assert.Single(wire.Cancels);
        Assert.Equal("peer", cancel.TargetDeviceId);
        Assert.Equal(pending!.Id, ConnectionMessageSerializer.DeserializeBody<SessionCancelBody>(cancel)!.RequestId);
        Assert.Equal(0, wire.Prompts); Assert.Equal(0, wire.LocalCalls);
    }

    [Fact]
    public async Task Application_suggestion_for_a_peer_chat_stays_on_that_owner_and_accepts_only_into_the_draft()
    {
        await using var app = App(); using var wire = new Wire(); Attach(app, wire); await Open(app);
        wire.OnInput = request => wire.Deliver(wire.Event(request, new() { Kind = "status", Chunk = "{\"suggestion\":\"Review the peer results\"}" }));
        app.StartReplySuggestion(_shell.Chat, new ToolContext());
        for (var i = 0; i < 600 && _shell.Chat.ReplySuggestion == null; i++) { Pump(); Thread.Sleep(5); }
        Assert.Equal("Review the peer results", _shell.Chat.ReplySuggestion);
        Assert.Null(Field<object?>(app, "_persistenceService")); Assert.Equal(0, wire.LocalCalls); Assert.Equal(0, wire.Prompts);
        UiActionTestDriver.ChooseShell("Use suggested reply"); Pump();
        Assert.Equal("Review the peer results", Field<ComposerView>(_shell.Chat, "_inputField").Text);
        Assert.Single(wire.Inputs, input => input.Kind == SessionInputBody.KindConversationSuggestReply);
        Assert.DoesNotContain(wire.Inputs, input => input.Kind == SessionInputBody.KindConversationSendStreaming);
    }

    [Fact]
    public async Task Enter_on_an_actual_remote_tree_node_preserves_the_project_alias_through_application_activation()
    {
        const string project = "5261fd41-d3af-42f5-b111-d8d76b33521c";
        const string thread = "d73cdde3-486c-42fe-bde8-334b81ad505d";
        var canonical = $"projects/{project}/{thread}.json";
        await using var app = App(); using var wire = new Wire { Snapshot = Snapshot(canonical, "Saved tree conversation") }; Attach(app, wire);
        var topology = new DeviceTopologyService(); topology.UpdateTopology("master", [new() { DeviceId = "peer", DeviceName = "Peer" }]);
        using var cache = new RemoteTreeCache(null, topology);
        cache.ApplySnapshotForTest("peer", new RemoteTreeSnapshot {
            Projects = [new() { Id = project, Name = "Project", Path = "/peer/project", ThreadCount = 1 }],
            Threads = [new() { Id = thread, Name = "Chat", ProjectId = project, ProjectName = "Project", ProjectPath = "/peer/project" }]
        });
        var pane = Tui.Top.Subviews.OfType<TreePane>().Single(); pane.AttachData(null, topology, cache);
        var node = ShellTreeModel.FindNode(Field<List<ProjectsTreeItem>>(pane, "_nodes"), $"remote-thread:peer:{thread}")!;
        var tree = Field<TreeView<ProjectsTreeItem>>(pane, "_tree");
        pane.SetCurrent(new ProjectsTreeSelection { RemoteDeviceId = "peer", RemoteStateId = thread }); tree.SetFocus();
        Assert.NotNull(node); Assert.Same(node, tree.SelectedObject);
        var context = new ToolContext(); var provider = app.ApplyConversationModelAndEffort(null, null);
        _shell.SetProjectsTreeHandler(async (selection, token) => {
            Assert.Equal(project, selection.ProjectId);
            await (Task<Automaton.AI.Interfaces.IAIProvider>)app.GetType().GetMethod("ApplyProjectsSelectionAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(app, [_shell, _shell.Chat, context, provider, selection, token])!;
        });
        tree.ProcessKey(new KeyEvent(Key.Enter, new KeyModifiers()));
        var completion = _shell.TreeActivationCompletion;
        for (var i = 0; i < 600 && !completion.IsCompleted; i++) { Pump(); Thread.Sleep(5); }
        await completion.WaitAsync(TimeSpan.FromSeconds(3)); Pump();
        var active = Field<object?>(app, "_activeRemoteConversation"); Assert.True(active != null, string.Join("\n", History()));
        Assert.Equal(canonical, active.GetType().GetProperty("StateId")!.GetValue(active));
        Assert.Equal("Chat", Tui.Top.Subviews.OfType<ContentHost>().Single().Current!.Title);
        Assert.Equal(thread, Assert.Single(wire.Inputs).StateId);
        Assert.Contains(History(), entry => entry.Contains("Saved tree conversation"));
    }

    [Theory]
    [InlineData('/')]
    [InlineData('\\')]
    public async Task An_advertised_desktop_thread_can_resolve_to_its_exact_project_state_key(char separator)
    {
        const string project = "5261fd41-d3af-42f5-b111-d8d76b33521c";
        const string thread = "d73cdde3-486c-42fe-bde8-334b81ad505d";
        var canonical = $"projects/{project}/{thread}.json".Replace('/', separator);
        using var wire = new Wire { Snapshot = Snapshot(canonical, "Saved owner transcript") };
        var loaded = await wire.Client.FetchAsync("peer", "Peer", thread, "Advertised chat", default, advertisedProjectId: project);
        Assert.Equal(canonical, loaded.StateId); Assert.Equal("Saved owner transcript", loaded.Messages.Single().Content);
        Assert.Equal(thread, Assert.Single(wire.Inputs).StateId);
        await Assert.ThrowsAsync<InvalidDataException>(() => wire.Client.FetchAsync("peer", "Peer", thread, "Chat", default));
    }

    [Theory]
    [InlineData("wrong-project")]
    [InlineData("wrong-thread")]
    [InlineData("absolute")]
    [InlineData("traversal")]
    [InlineData("extra-segment")]
    [InlineData("wrong-extension")]
    public void A_thread_alias_never_accepts_unrelated_or_noncanonical_state_paths(string variant)
    {
        const string project = "5261fd41-d3af-42f5-b111-d8d76b33521c";
        const string thread = "d73cdde3-486c-42fe-bde8-334b81ad505d";
        var canonical = $"projects/{project}/{thread}.json";
        var returned = variant switch
        {
            "wrong-project" => canonical.Replace(project, Guid.NewGuid().ToString()),
            "wrong-thread" => canonical.Replace(thread, Guid.NewGuid().ToString()),
            "absolute" => "/" + canonical,
            "traversal" => $"projects/{project}/../{thread}.json",
            "extra-segment" => canonical + "/extra",
            _ => canonical.Replace(".json", ".txt")
        };
        Assert.Throws<InvalidDataException>(() => CliRemoteConversationClient.Parse(JsonSerializer.Serialize(Snapshot(returned)), thread, project));
    }

    [Fact]
    public async Task Cancelling_activation_preserves_the_previous_owner_and_late_data_cannot_commit_it()
    {
        await using var app = App(); using var wire = new Wire(); Attach(app, wire);
        var context = new ToolContext { Directory = "previous-folder" }; var persistence = Field<object?>(app, "_persistenceService");
        var provider = app.ApplyConversationModelAndEffort(null, null); using var cancellation = new CancellationTokenSource();
        ConnectionEnvelope? request = null; wire.OnInput = envelope => request = envelope;
        var activation = app.SwitchToRemoteConversationAsync(_shell.Chat, context, provider, "peer", "Peer", "remote-state", "Chat", "/peer/project", cancellation.Token);
        Assert.NotNull(request); Assert.False(activation.IsCompleted); cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => activation.WaitAsync(TimeSpan.FromSeconds(3)));
        wire.Reply(request!, Snapshot("remote-state", "Late owner data"));
        Assert.Equal("previous-folder", context.Directory); Assert.Same(persistence, Field<object?>(app, "_persistenceService"));
        Assert.Null(Field<object?>(app, "_activeRemoteConversation")); Assert.Equal(request!.Id, Assert.Single(wire.Cancels).ReplyTo);
    }

    [Fact]
    public async Task Wrong_peer_cannot_complete_a_fetch_and_the_owner_can_still_reply()
    {
        using var wire = new Wire(); ConnectionEnvelope? request = null;
        wire.OnInput = envelope => request = envelope;
        var fetch = wire.Client.FetchAsync("peer", "Peer", "remote-state", "Chat", default); Assert.NotNull(request);
        wire.Source = "wrong-peer"; wire.Reply(request, Snapshot("remote-state", "forged"));
        Assert.False(fetch.IsCompleted);
        wire.Source = "peer"; wire.Reply(request, Snapshot("remote-state", "owner"));
        Assert.Equal("owner", (await fetch.WaitAsync(TimeSpan.FromSeconds(3))).Messages.Single().Content);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Authenticated_master_routing_failures_reach_the_client_without_prompts_or_local_fallback(bool legacyError)
    {
        using var wire = new Wire { Source = "master" }; wire.Sessions.NotifyRelayConnected("master");
        wire.OnInput = request =>
        {
            var response = wire.Event(request, new SessionEventBody { Kind = "error", Chunk = "The requested peer is not connected." });
            if (legacyError)
            {
                response.Type = ConnectionMessageTypes.Error;
                response.Body = JsonSerializer.SerializeToElement(new ErrorBody { Message = "The requested peer is not connected." });
            }
            wire.Deliver(response);
        };
        var error = await Assert.ThrowsAsync<IOException>(() => wire.Client.FetchAsync("peer", "Peer", "remote-state", "Chat", default).WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Contains("not connected", error.Message); Assert.Equal(0, wire.Prompts); Assert.Equal(0, wire.LocalCalls);
    }

    [Fact]
    public async Task Timeout_cancels_the_original_request_and_a_late_response_cannot_satisfy_a_new_fetch()
    {
        using var wire = new Wire();
        ConnectionEnvelope? old = null;
        wire.OnInput = envelope => old = envelope;
        await Assert.ThrowsAsync<TimeoutException>(() => wire.Client.FetchAsync("peer", "Peer", "remote-state", "Chat", default,
            timeout: TimeSpan.FromMilliseconds(30)));
        Assert.NotNull(old);
        Assert.Equal(old!.Id, Assert.Single(wire.Cancels).ReplyTo);
        wire.OnInput = envelope =>
        {
            wire.Reply(old, Snapshot("remote-state", "stale", 1));
            wire.Reply(envelope, Snapshot("remote-state", "fresh", 2));
        };
        var fresh = await wire.Client.FetchAsync("peer", "Peer", "remote-state", "Chat", default);
        Assert.Equal("fresh", fresh.Messages.Single().Content);
        Assert.Equal(2, fresh.Revision);
    }

    [Fact]
    public async Task Failed_activation_preserves_local_ownership_and_success_uses_the_peers_actual_folder()
    {
        await using var app = App();
        var localFolder = Directory.CreateDirectory(Path.Combine(CliTestEnvironment.HomeDirectory, "remote-activation", Guid.NewGuid().ToString("N"))).FullName;
        var id = "local-before-peer-" + Guid.NewGuid().ToString("N");
        var persistence = new CliConversationPersistence(id); await persistence.LoadStateAsync();
        Assert.True(await persistence.SaveStateAsync(new ConversationState { Directory = localFolder, Worktree = localFolder }));
        var context = new ToolContext();
        var provider = await app.SwitchToSavedChatAsync(_shell.Chat, context, id);
        using var wire = new Wire { Snapshot = Snapshot("different-state") };
        Attach(app, wire);
        await Assert.ThrowsAsync<InvalidDataException>(() => app.SwitchToRemoteConversationAsync(_shell.Chat, context, provider,
            "peer", "Peer", "remote-state", "Chat", "/advertised/project"));
        Assert.Equal(localFolder, context.Directory);
        Assert.Equal(id, Field<CliConversationPersistence>(app, "_persistenceService").StateId);
        wire.Snapshot = Snapshot("remote-state");
        await app.SwitchToRemoteConversationAsync(_shell.Chat, context, provider, "peer", "Peer", "remote-state", "Chat", "/advertised/project");
        Assert.Equal(string.Empty, context.Directory);
        Assert.Null(Field<object?>(app, "_persistenceService"));
        await app.ProcessRemoteConversationTurnAsync(_shell.Chat, "Continue", default);
        var sent = wire.Inputs.Single(input => input.Kind == SessionInputBody.KindConversationSendStreaming);
        Assert.Equal("/peer/project/subdir", sent.FallbackWorkingDirectory);
    }

    [Fact]
    public async Task Final_owner_transcript_repairs_a_stream_gap_and_keeps_queued_input_and_draft()
    {
        await using var app = App(); using var wire = new Wire(); Attach(app, wire);
        var context = new ToolContext(); var provider = app.ApplyConversationModelAndEffort(null, null);
        await app.SwitchToRemoteConversationAsync(_shell.Chat, context, provider, "peer", "Peer", "remote-state", "Chat", "/peer/project");
        wire.OnInput = envelope =>
        {
            wire.Snapshot = Snapshot("remote-state", "Canonical final answer", 8);
            wire.Snapshot.Messages.Insert(0, new() { Id = "user-turn", Role = "user", Content = "Do work" });
            wire.Snapshot.Messages.Insert(1, new() { Id = "tool-result", Role = "tool", Content = "Durable tool result" });
            wire.Sessions.HandleInboundEnvelope(wire.Event(envelope, new SessionEventBody { Kind = "output", Stream = "text", TextSeq = 1, Chunk = "partial" }));
            wire.Sessions.HandleInboundEnvelope(wire.Event(envelope, new SessionEventBody { Kind = "output", Stream = "text", TextSeq = 3, Chunk = "gap" }));
            _shell.Chat.SetAssistantBusy(true);
            var composer = Field<ComposerView>(_shell.Chat, "_inputField");
            composer.Text = "Queued follow-up";
            typeof(ChatPage).GetMethod("SubmitInput", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(_shell.Chat, null);
            composer.Text = "Unsent draft";
            wire.Reply(envelope, wire.Snapshot);
        };
        await app.ProcessRemoteConversationTurnAsync(_shell.Chat, "Do work", default);
        Assert.Equal("Unsent draft", Field<ComposerView>(_shell.Chat, "_inputField").Text);
        Assert.True(_shell.Chat.TryDequeueQueuedInput(out var queued)); Assert.Equal("Queued follow-up", queued);
        var history = History();
        Assert.Single(history, entry => entry.Contains("Canonical final answer"));
        Assert.Single(history, entry => entry.Contains("Do work"));
        Assert.Contains(history, entry => entry.Contains("Durable tool result"));
        Assert.DoesNotContain(history, entry => entry.Contains("partial") || entry.Contains("gap"));
        Assert.Equal(0, wire.LocalCalls);
    }

    [Fact]
    public async Task Fetch_does_not_open_an_unsolicited_question_and_partial_snapshots_fail_explicitly()
    {
        using var wire = new Wire();
        wire.OnInput = envelope =>
        {
            wire.Deliver(wire.Event(envelope, new SessionEventBody { Kind = "question_request", Stream = "question_request",
                Chunk = JsonSerializer.Serialize(new RemoteQuestionRequestBody { RequestId = "unexpected", Request = new QuestionRequest { Question = "Surprise" } }) }));
            wire.Reply(envelope, wire.Snapshot);
        };
        await wire.Client.FetchAsync("peer", "Peer", "remote-state", "Chat", default);
        Assert.Equal(0, wire.Prompts);
        Assert.Equal(1, wire.Unanswered);
        wire.Snapshot.HasMore = true;
        await Assert.ThrowsAsync<InvalidDataException>(() => wire.Client.FetchAsync("peer", "Peer", "remote-state", "Chat", default));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancelled_remote_turn_reconciles_completed_owner_work_without_replaying_the_input(bool withAttachment)
    {
        await using var app = App(); using var wire = new Wire(); Attach(app, wire);
        var context = new ToolContext(); var provider = app.ApplyConversationModelAndEffort(null, null);
        await app.SwitchToRemoteConversationAsync(_shell.Chat, context, provider, "peer", "Peer", "remote-state", "Chat", "/peer/project");
        using var cancellation = new CancellationTokenSource();
        wire.OnInput = request =>
        {
            var body = ConnectionMessageSerializer.DeserializeBody<SessionInputBody>(request)!;
            if (body.Kind == SessionInputBody.KindConversationSendStreaming)
            {
                wire.Snapshot.Messages = [new() { Id = "finished-tool", Role = "tool", Content = "Tool completed before stop" }];
                cancellation.Cancel();
            }
            else wire.Reply(request, wire.Snapshot);
        };
        var dispatched = false;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => app.ProcessRemoteConversationTurnAsync(_shell.Chat, "Do once", cancellation.Token,
            withAttachment ? [new() { FileName = "once.md", Kind = ChatAttachmentKind.Text, TextContent = "File once", ByteSize = 9 }] : null,
            () => dispatched = true));
        Assert.True(dispatched);
        Assert.Single(wire.Inputs, input => input.Kind == SessionInputBody.KindConversationSendStreaming);
        Assert.Single(wire.Cancels);
        Assert.Contains(History(), entry => entry.Contains("Tool completed before stop"));
        Assert.Equal(0, wire.LocalCalls);
    }

    [Fact]
    public async Task Lower_terminal_revision_requires_a_fresh_owner_read_and_does_not_resend_the_turn()
    {
        await using var app = App(); using var wire = new Wire(); Attach(app, wire);
        var context = new ToolContext(); var provider = app.ApplyConversationModelAndEffort(null, null);
        await app.SwitchToRemoteConversationAsync(_shell.Chat, context, provider, "peer", "Peer", "remote-state", "Chat", "/peer/project");
        wire.OnInput = request =>
        {
            wire.Snapshot = Snapshot("remote-state", "Owner state after restore", 1);
            wire.Reply(request, wire.Snapshot);
        };
        await app.ProcessRemoteConversationTurnAsync(_shell.Chat, "Continue", default);
        Assert.Equal(2, wire.Inputs.Count(input => input.Kind == SessionInputBody.KindConversationGet));
        Assert.Single(wire.Inputs, input => input.Kind == SessionInputBody.KindConversationSendStreaming);
        Assert.Contains(History(), entry => entry.Contains("Owner state after restore"));
        Assert.Contains(History(), entry => entry.Contains("no input was replayed"));
    }

    [Fact]
    public async Task Peer_picker_uses_advertised_models_and_configuration_preserves_all_local_settings()
    {
        await using var app = App(); using var wire = new Wire { Snapshot = ModelSnapshot() }; Attach(app, wire);
        await Open(app);
        var before = JsonSerializer.Serialize(Field<AppConfig>(app, "_appConfig"));
        var choices = ModelChoices();
        Assert.Equal(new[] { "Peer default", "Peer large" }, choices.Select(choice => choice.Label));
        wire.OnInput = request =>
        {
            var input = ConnectionMessageSerializer.DeserializeBody<SessionInputBody>(request)!;
            Assert.Equal(SessionInputBody.KindConversationConfigure, input.Kind);
            Assert.Equal("peer-large", input.SelectedProviderKey);
            Assert.Equal("large-model", input.SelectedModelId);
            Assert.Equal("", input.ReasoningEffort);
            Assert.Equal("remote-state", input.StateId);
            Assert.Equal("/peer/project/subdir", input.FallbackWorkingDirectory);
            var saved = ModelSnapshot(); saved.Revision++;
            saved.SelectedProviderKey = "peer-large"; saved.SelectedModelId = "large-model";
            saved.ResolvedProviderKey = "peer-large"; saved.ResolvedModelId = "large-model"; saved.ReasoningEffort = null;
            wire.Reply(request, saved);
        };
        await app.SelectRemoteModelAsync(_shell.Chat, choices[1].Id);
        Assert.Equal("large-model", Field<string>(_shell.Chat, "_headerModel"));
        Assert.Empty(Field<string>(_shell.Chat, "_headerEffort"));
        Assert.Equal(before, JsonSerializer.Serialize(Field<AppConfig>(app, "_appConfig")));
        Assert.Null(Field<object?>(app, "_persistenceService"));
        Assert.Equal(0, wire.LocalCalls);
    }

    [Fact]
    public async Task Default_peer_choice_clears_overrides_and_effort_uses_only_the_advertised_ladder()
    {
        await using var app = App(); using var wire = new Wire { Snapshot = ModelSnapshot() }; Attach(app, wire);
        await Open(app);
        wire.OnInput = request =>
        {
            var input = ConnectionMessageSerializer.DeserializeBody<SessionInputBody>(request)!;
            var saved = ModelSnapshot(); saved.Revision++;
            if (input.SelectedProviderKey != null)
            {
                Assert.Equal("", input.SelectedProviderKey); Assert.Equal("", input.SelectedModelId);
                Assert.Equal("", input.ReasoningEffort); saved.ReasoningEffort = null;
            }
            else { Assert.Equal("max", input.ReasoningEffort); saved.ReasoningEffort = "max"; }
            wire.Reply(request, saved);
        };
        await app.CycleRemoteEffortAsync(_shell.Chat); // high -> max, not xhigh.
        Assert.Equal("max", Field<string>(_shell.Chat, "_headerEffort"));
        await app.SelectRemoteModelAsync(_shell.Chat, ModelChoices()[0].Id);
        Assert.Empty(Field<string>(_shell.Chat, "_headerEffort"));
        Assert.Equal(2, wire.Inputs.Count(input => input.Kind == SessionInputBody.KindConversationConfigure));
    }

    [Theory]
    [InlineData("peer-model", null, "peer-model (managed on peer)")]
    [InlineData(null, "selected-model", "selected-model (managed on peer)")]
    [InlineData("", "", "Peer default (managed on peer)")]
    public async Task Old_peer_without_model_choices_shows_ownership_and_never_offers_local_configuration(
        string? resolved, string? selected, string expected)
    {
        var snapshot = Snapshot("remote-state");
        snapshot.ResolvedModelId = resolved; snapshot.SelectedModelId = selected;
        await using var app = App(); using var wire = new Wire { Snapshot = snapshot }; Attach(app, wire); await Open(app); Pump();
        var selector = Field<ComboBox>(_shell.Chat, "_modelSelector");
        Assert.Equal(expected, selector.Text.ToString()); Assert.False(selector.Enabled);
        Assert.Empty(ModelChoices());
        _shell.Chat.HandleShellCommand(ShellCommand.ShowModelPicker); Pump();
        Assert.Contains(History(), text => text.Contains("Configure models on the owning device"));
        Assert.DoesNotContain(History(), text => text.Contains("Settings > Providers"));
        Assert.Single(wire.Inputs); Assert.Equal(0, wire.LocalCalls);

        // Refreshes and conversation-switch input state must not re-enable an empty picker.
        var scope = _shell.Chat.BeginConversationSwitch();
        await _shell.Chat.EndConversationSwitchAsync(scope, CancellationToken.None); Pump();
        Assert.False(selector.Enabled);
        _shell.Chat.RestoreLocalPermissionMode(false);
        _shell.Chat.SetModelChoices([("local", "local-model")], "local"); Pump();
        Assert.True(selector.Enabled); Assert.Equal("local — local-model", selector.Text.ToString());
        _shell.Chat.SetModelChoices([]); Pump();
        Assert.False(selector.Enabled); Assert.Equal("No models configured", selector.Text.ToString());
    }

    [Fact]
    public async Task Old_peer_without_effort_metadata_is_explicitly_unavailable_without_a_mutation()
    {
        var snapshot = ModelSnapshot(); snapshot.AvailableModels.ForEach(option => option.ReasoningEffortLevels = null);
        await using var app = App(); using var wire = new Wire { Snapshot = snapshot }; Attach(app, wire); await Open(app);
        Assert.Contains("not advertised", (await Assert.ThrowsAsync<InvalidOperationException>(() => app.CycleRemoteEffortAsync(_shell.Chat))).Message);
        Assert.Single(wire.Inputs);
        Assert.Equal("high", Field<string>(_shell.Chat, "_headerEffort"));
    }

    [Fact]
    public async Task A_stale_picker_binding_or_removed_model_cannot_mutate_the_current_peer_chat()
    {
        await using var app = App(); using var wire = new Wire { Snapshot = ModelSnapshot() }; Attach(app, wire); await Open(app);
        var stale = ModelChoices()[1].Id;
        await Open(app); // New selection binding, even for the same state.
        await Assert.ThrowsAsync<InvalidOperationException>(() => app.SelectRemoteModelAsync(_shell.Chat, stale));
        await Assert.ThrowsAsync<InvalidOperationException>(() => app.SelectRemoteModelAsync(_shell.Chat, "mock"));
        Assert.DoesNotContain(wire.Inputs, input => input.Kind == SessionInputBody.KindConversationConfigure);
    }

    [Fact]
    public async Task Busy_turns_and_peer_processing_refuse_settings_before_transmitting()
    {
        await using var app = App(); using var wire = new Wire { Snapshot = ModelSnapshot() }; Attach(app, wire); await Open(app);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var turn = Field<CliTurnCoordinator>(app, "_turns").RunAsync(_shell.Chat, new ToolContext(), default, async _ => { entered.SetResult(); await release.Task; });
        await entered.Task;
        try { await Assert.ThrowsAsync<InvalidOperationException>(() => app.CycleRemoteEffortAsync(_shell.Chat)); }
        finally { release.SetResult(); await turn; }
        wire.Snapshot = ModelSnapshot(); wire.Snapshot.IsProcessing = true; await Open(app);
        await Assert.ThrowsAsync<InvalidOperationException>(() => app.CycleRemoteEffortAsync(_shell.Chat));
        Assert.DoesNotContain(wire.Inputs, input => input.Kind == SessionInputBody.KindConversationConfigure);
    }

    [Fact]
    public async Task Cancellation_reads_the_owner_settings_once_without_replaying_configuration()
    {
        await using var app = App(); using var wire = new Wire { Snapshot = ModelSnapshot() }; Attach(app, wire); await Open(app);
        wire.OnInput = request =>
        {
            var input = ConnectionMessageSerializer.DeserializeBody<SessionInputBody>(request)!;
            if (input.Kind == SessionInputBody.KindConversationConfigure)
            {
                wire.Snapshot = ModelSnapshot(); wire.Snapshot.ReasoningEffort = "max"; wire.Snapshot.Revision++;
                Field<CancellationTokenSource>(_shell.Chat, "_modelCancellation").Cancel();
            }
            else wire.Reply(request, wire.Snapshot);
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => app.CycleRemoteEffortAsync(_shell.Chat));
        Assert.Single(wire.Inputs, input => input.Kind == SessionInputBody.KindConversationConfigure);
        Assert.Equal(2, wire.Inputs.Count(input => input.Kind == SessionInputBody.KindConversationGet));
        Assert.Single(wire.Cancels);
        Assert.Equal("max", Field<string>(_shell.Chat, "_headerEffort"));
        Assert.Null(Field<object?>(_shell.Chat, "_modelCancellation"));
    }

    [Fact]
    public async Task Owner_configuration_is_held_during_a_held_turn_and_then_saves_without_replacing_history()
    {
        using var wire = new Wire();
        var id = "owner-config-" + Guid.NewGuid().ToString("N");
        var persistence = new ConversationPersistenceService(id);
        Assert.True(await persistence.SaveStateAsync(new ConversationState { Directory = CliTestEnvironment.HomeDirectory,
            SelectedProviderKey = "old", Messages = [new() { Role = "user", Content = "Preserve my work" }] }));
        var input = new SessionInputBody { Kind = SessionInputBody.KindConversationConfigure, StateId = id, SelectedProviderKey = "updated", SelectedModelId = "updated-model" };
        Task<RemoteCommandResult> Configure() => (Task<RemoteCommandResult>)typeof(RemoteSessionService)
            .GetMethod("ExecuteConversationConfigureAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(wire.Sessions, [input])!;
        using (await ConversationExecutionGate.EnterAsync(id, default))
        {
            // Held, not refused: accepted and shown at once, but nothing written while the gate is owned.
            var held = await Configure();
            Assert.True(held.Success, held.Output);
            Assert.Equal("updated", JsonSerializer.Deserialize<RemoteConversationTranscript>(held.Output)!.SelectedProviderKey);
            Assert.Equal("old", (await persistence.LoadStateAsync())!.SelectedProviderKey);
        }
        // Once the owner lets go, the held change is written by the host's own writer.
        var deadline = DateTime.UtcNow.AddSeconds(10);
        var state = (await persistence.LoadStateAsync())!;
        while (state.SelectedProviderKey != "updated" && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
            state = (await persistence.LoadStateAsync())!;
        }
        Assert.Equal("updated", state.SelectedProviderKey); Assert.Equal("updated-model", state.SelectedModelId);
        Assert.Null(ConversationSettingsDuringTurn.Peek(id));
        Assert.True((await Configure()).Success);
        state = (await persistence.LoadStateAsync())!;
        Assert.Equal("updated", state.SelectedProviderKey);
        Assert.Equal("Preserve my work", Assert.Single(state.Messages).Content);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rejected_or_malformed_configuration_reads_back_without_changing_local_model(bool malformed)
    {
        await using var app = App(); using var wire = new Wire { Snapshot = ModelSnapshot() }; Attach(app, wire); await Open(app);
        wire.OnInput = request =>
        {
            var input = ConnectionMessageSerializer.DeserializeBody<SessionInputBody>(request)!;
            if (input.Kind != SessionInputBody.KindConversationConfigure) wire.Reply(request, wire.Snapshot);
            else if (malformed) wire.Reply(request, Snapshot("wrong-state"));
            else wire.Deliver(wire.Event(request, new SessionEventBody { Kind = "error", Chunk = "Owner refused settings" }));
        };
        if (malformed) await Assert.ThrowsAsync<InvalidDataException>(() => app.CycleRemoteEffortAsync(_shell.Chat));
        else await Assert.ThrowsAsync<IOException>(() => app.CycleRemoteEffortAsync(_shell.Chat));
        Assert.Equal("peer-model", Field<string>(_shell.Chat, "_headerModel"));
        Assert.Single(wire.Inputs, input => input.Kind == SessionInputBody.KindConversationConfigure);
        Assert.Equal(2, wire.Inputs.Count(input => input.Kind == SessionInputBody.KindConversationGet));
        Assert.Equal("mock", Field<LlmConfig>(app, "_llmConfig").Provider);
    }

    [Fact]
    public async Task Alert_source_routes_to_its_recorded_peer_even_when_a_local_chat_has_the_same_state_id()
    {
        await using var app = App(); using var wire = new Wire(); Attach(app, wire);
        var context = new ToolContext(); var provider = app.ApplyConversationModelAndEffort(null, null);
        var local = new CliConversationPersistence("remote-state"); await local.LoadStateAsync();
        Assert.True(await local.SaveStateAsync(new ConversationState { Directory = CliTestEnvironment.HomeDirectory, Worktree = CliTestEnvironment.HomeDirectory,
            Messages = [new() { Role = "assistant", Content = "Wrong local namesake" }] }));
        var item = await new InboxService().AddAsync(new InboxItem { Message = "Inspect remote work", SourceSessionId = "remote-state" });
        var origins = new CliInboxOrigins(); origins.Record(item.Id, "peer");
        app.ConfigureWorkspacePages(_shell, context, () => provider, value => provider = value);
        var activation = _shell.Inbox.SourceRequested!(await origins.Source(item), default);
        for (var i = 0; i < 600 && !activation.IsCompleted; i++) { Pump(); Thread.Sleep(5); }
        Assert.True(activation.IsCompleted, "The inbox activation did not finish after processing UI work.");
        await activation;
        Assert.Null(Field<object?>(app, "_persistenceService"));
        Assert.Contains(History(), line => line.Contains("Initial owner answer"));
        Assert.DoesNotContain(History(), line => line.Contains("Wrong local namesake"));
        Assert.Single(wire.Inputs, input => input.Kind == SessionInputBody.KindConversationGet);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task Peer_attachments_require_fresh_versioned_support_before_reading_files_or_dispatch(int version)
    {
        await using var app = App(); using var wire = new Wire(); Attach(app, wire); await Open(app);
        wire.Snapshot.AttachmentCapabilities = version == 0 ? null : new() { Version = version, Images = true };
        await Assert.ThrowsAsync<InvalidOperationException>(() => app.PreparePeerAttachmentsAsync(["missing.png"], default));
        Assert.Equal(2, wire.Inputs.Count); Assert.All(wire.Inputs, input => Assert.Equal(SessionInputBody.KindConversationGet, input.Kind));
        Assert.Equal(0, wire.LocalCalls);
    }

    [Fact]
    public async Task Fresh_peer_provider_capabilities_refuse_images_without_a_send()
    {
        var folder = Directory.CreateDirectory(Path.Combine(CliTestEnvironment.HomeDirectory, "peer-attach", Guid.NewGuid().ToString("N"))).FullName;
        var path = Path.Combine(folder, "image.png"); using (var image = new SKBitmap(2, 2)) File.WriteAllBytes(path, image.Encode(SKEncodedImageFormat.Png, 100).ToArray());
        await using var app = App(); using var wire = new Wire(); Attach(app, wire);
        wire.Snapshot.AttachmentCapabilities = new() { Images = true }; await Open(app);
        wire.Snapshot.AttachmentCapabilities = new() { Images = false };
        await Assert.ThrowsAsync<InvalidOperationException>(() => app.PreparePeerAttachmentsAsync([path], default));
        Assert.DoesNotContain(wire.Inputs, input => input.Kind == SessionInputBody.KindConversationSendStreaming);
        Assert.False(Directory.Exists(Path.Combine(folder, ".automaton")));
    }

    [Fact]
    public async Task Peer_attachment_only_send_keeps_payloads_on_the_wire_and_stages_only_on_the_owner()
    {
        var sender = Directory.CreateDirectory(Path.Combine(CliTestEnvironment.HomeDirectory, "sender", Guid.NewGuid().ToString("N"))).FullName;
        var owner = Directory.CreateDirectory(Path.Combine(CliTestEnvironment.HomeDirectory, "owner", Guid.NewGuid().ToString("N"))).FullName;
        var textPath = Path.Combine(sender, "notes with spaces.md"); await File.WriteAllTextAsync(textPath, "α😀 notes");
        var binaryPath = Path.Combine(sender, "report.pdf"); await File.WriteAllBytesAsync(binaryPath, [0, 1, 2, 3]);
        var imagePath = Path.Combine(sender, "image.png"); using (var image = new SKBitmap(2, 2)) File.WriteAllBytes(imagePath, image.Encode(SKEncodedImageFormat.Png, 100).ToArray());
        await using var app = App(); using var wire = new Wire(); Attach(app, wire);
        wire.Snapshot.AttachmentCapabilities = new() { Images = true }; wire.Snapshot.Directory = owner; await Open(app);
        var prepared = await app.PreparePeerAttachmentsAsync([textPath, binaryPath, imagePath], default);
        Assert.False(Directory.Exists(Path.Combine(sender, ".automaton"))); Assert.False(Directory.Exists(Path.Combine(owner, ".automaton")));
        var sends = 0;
        wire.OnInput = request =>
        {
            var input = ConnectionMessageSerializer.DeserializeBody<SessionInputBody>(request)!;
            Assert.Equal(SessionInputBody.KindConversationSendStreaming, input.Kind); Assert.Equal(1, input.AttachmentProtocolVersion);
            Assert.Equal(owner, input.FallbackWorkingDirectory); Assert.Empty(input.UserMessage!);
            var attachments = input.Attachments!; Assert.Equal(3, attachments.Count);
            RemoteAttachmentPolicy.Validate(attachments, wire.Snapshot.AttachmentCapabilities);
            var content = AttachmentMaterializer.Materialize(attachments, input.UserMessage!, owner);
            Assert.Contains("α😀 notes", content); Assert.NotEmpty(attachments[2].Base64Data!);
            Assert.Equal(new byte[] { 0, 1, 2, 3 }, File.ReadAllBytes(attachments[1].StagedPath!));
            Assert.StartsWith(owner, attachments[1].StagedPath!);
            wire.Snapshot.Messages = [new() { Id = "user-with-files", Role = "user", Content = content, Attachments = RemoteConversationTranscriptMessage.Describe(attachments) }];
            sends++; wire.Reply(request, wire.Snapshot);
        };
        var dispatched = false;
        await app.ProcessRemoteConversationTurnAsync(_shell.Chat, "", default, prepared, () => dispatched = true);
        Assert.True(dispatched); Assert.Equal(1, sends); Assert.Equal(0, wire.LocalCalls);
        var queue = string.Join("\n", wire.Sessions.GetInboundStateUpdateSnapshot().Select(item => item.BodyJson));
        Assert.Contains("report.pdf", queue); Assert.DoesNotContain(prepared[2].Base64Data!, queue); Assert.DoesNotContain("base64Data", queue);
        Assert.False(Directory.Exists(Path.Combine(sender, ".automaton")));
        Assert.Null(Field<object?>(app, "_persistenceService"));
    }

    private async Task Open(CliApplication app)
        => await app.SwitchToRemoteConversationAsync(_shell.Chat, new ToolContext(), app.ApplyConversationModelAndEffort(null, null),
            "peer", "Peer", "remote-state", "Chat", "/peer/project");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Model_picker_and_Models_page_keys_select_the_peer_option(bool modelsPage)
    {
        await using var app = App(); using var wire = new Wire { Snapshot = ModelSnapshot() }; Attach(app, wire); await Open(app);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Select(string id)
        {
            try { await app.SelectRemoteModelAsync(_shell.Chat, id); completed.SetResult(); }
            catch (Exception ex) { completed.SetException(ex); }
        }
        _shell.Chat.SetModelPickerHandler(Select);
        app.ConfigureModelPage(_shell.Models, Select);
        wire.OnInput = request =>
        {
            var input = ConnectionMessageSerializer.DeserializeBody<SessionInputBody>(request)!;
            Assert.Equal("peer-large", input.SelectedProviderKey);
            var snapshot = ModelSnapshot(); snapshot.SelectedProviderKey = "peer-large"; snapshot.SelectedModelId = "large-model";
            snapshot.ResolvedModelId = "large-model"; snapshot.ReasoningEffort = null; snapshot.Revision++;
            wire.Reply(request, snapshot);
        };
        if (modelsPage)
        {
            _shell.Navigate("models");
            var list = (ListView)typeof(ListPageBase).GetField("_listView", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_shell.Models)!;
            var deadline = DateTime.UtcNow.AddSeconds(3);
            while (list.Source?.Count != 2 && DateTime.UtcNow < deadline) { Pump(); await Task.Delay(1); }
            Assert.Equal(2, list.Source?.Count);
            Assert.Contains("[peer] Peer large", list.Source!.ToList()[1]!.ToString());
            list.SelectedItem = 1;
            UiActionTestDriver.TryAction(_shell.Models, Key.S);
        }
        else
        {
            _shell.Chat.HandleShellCommand(ShellCommand.ShowModelPicker); Pump();
            var list = Field<ListView>(_shell.Chat, "_modelPickerList"); list.SelectedItem = 1;
            list.ProcessKey(new KeyEvent(Key.Enter, new KeyModifiers()));
        }
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(3)); Pump();
        Assert.Equal("large-model", Field<string>(_shell.Chat, "_headerModel"));
        Assert.Single(wire.Inputs, input => input.Kind == SessionInputBody.KindConversationConfigure);
    }
    private List<(string Id, string Label)> ModelChoices() => Field<IEnumerable>(_shell.Chat, "_modelChoices").Cast<object>()
        .Select(choice => ((string)choice.GetType().GetProperty("ProviderId")!.GetValue(choice)!, (string)choice.GetType().GetProperty("Label")!.GetValue(choice)!)).ToList();

    [Theory]
    [InlineData(null)]
    [InlineData("remote-state")]
    [InlineData("missing-state")]
    public async Task Scoped_startup_browses_or_opens_only_an_exact_advertised_chat(string? chatId)
    {
        await using var app = App(); using var wire = new Wire(); Attach(app, wire);
        var startup = new CliDeviceCommand("connect", "peer", ChatId: chatId);
        Set(app, "_peerStartup", startup);
        var topology = new DeviceTopologyService(); topology.UpdateTopology("relay", [new() { DeviceId = "peer" }]);
        Set(app, "_deviceTopologyService", topology);
        _shell.AttachTreeServices(wire.Sessions, topology, "peer"); Pump();
        _shell.RemoteTrees!.ApplySnapshotForTest("peer", new RemoteTreeSnapshot
        {
            Projects = [new() { Id = "project", Name = "Peer project", Path = "/peer/project", ThreadCount = 1 }],
            Threads = [new() { Id = "remote-state", Name = "Peer chat", ProjectId = "project", ProjectPath = "/peer/project" }]
        });
        _shell.Chat.SetPeerSelectionRequired(true); Pump();
        var provider = new CliUnconfiguredProvider("Local execution forbidden");
        var open = (Task<Automaton.AI.Interfaces.IAIProvider>)typeof(CliApplication).GetMethod("ActivatePeerStartupAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(app, [_shell, _shell.Chat, new ToolContext(), provider, startup, CancellationToken.None])!;
        if (chatId == "missing-state") await Assert.ThrowsAsync<CliDeviceUnavailableException>(() => open);
        else Assert.Same(provider, await open);
        Pump();
        Assert.Equal(chatId == "remote-state" ? 1 : 0, wire.Inputs.Count);
        if (chatId == "remote-state")
        {
            Assert.Equal(SessionInputBody.KindConversationGet, Assert.Single(wire.Inputs).Kind);
            Assert.False(Field<bool>(_shell.Chat, "_peerSelectionRequired"));
            Assert.Equal("peer-model", Field<string>(_shell.Chat, "_headerModel"));
            Assert.True(Field<ComposerView>(_shell.Chat, "_inputField").HasFocus);
            var tree = Descendants(Tui.Top.Subviews.OfType<TreePane>().Single()).OfType<TreeView<ProjectsTreeItem>>().Single();
            Assert.Equal("remote-state", tree.SelectedObject?.RemoteStateId);
        }
        else Assert.True(Field<bool>(_shell.Chat, "_peerSelectionRequired"));
        Assert.Equal(0, wire.LocalCalls);
        await Assert.ThrowsAsync<InvalidOperationException>(() => app.SwitchToSavedChatAsync(_shell.Chat, new(), "local-state"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => app.SwitchToRemoteConversationAsync(_shell.Chat, new(), provider, "other-peer", "Other", "remote-state", "Other", "/other"));
        Assert.Equal(chatId == "remote-state" ? 1 : 0, wire.Inputs.Count);
    }
    private static RemoteConversationTranscript ModelSnapshot()
    {
        var snapshot = Snapshot("remote-state");
        snapshot.AvailableModels = [new() { IsDefault = true, Label = "Peer default", ReasoningEffortLevels = ["none", "low", "high", "max"] },
            new() { ProviderKey = "peer-large", ModelId = "large-model", Label = "Peer large", ReasoningEffortLevels = ["low", "high"] }];
        return snapshot;
    }

    [Fact]
    public async Task Scoped_runtime_with_no_local_provider_does_not_onboard_restore_or_start_background_execution()
    {
        await using var app = new CliApplication(new AppConfig { Providers = [] });
        Set(app, "_peerStartup", new CliDeviceCommand("connect", "peer", TimeoutSeconds: 3));
        var services = Field<IServiceProvider>(app, "_serviceProvider");
        var sessions = (RemoteSessionService)services.GetService(typeof(RemoteSessionService))!;
        var topology = (DeviceTopologyService)services.GetService(typeof(DeviceTopologyService))!;
        topology.UpdateTopology("relay", [new() { DeviceId = "peer", DeviceName = "Peer" }, new() { DeviceId = "other" }]);
        var targets = new List<string?>();
        sessions.OutboundMessageCreated += (_, text) =>
        {
            var request = ConnectionMessageSerializer.DeserializeEnvelope(text)!;
            if (request.Type != ConnectionMessageTypes.GetTree) return;
            targets.Add(request.TargetDeviceId);
            sessions.HandleInboundEnvelope(ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.TreeResponse, "peer",
                new TreeResponseBody { Revision = 1, SessionId = "fresh", Snapshot = new() { Projects = [], Threads = [] } }, sessions.LocalDeviceId, request.Id));
        };
        using var stop = new CancellationTokenSource();
        var loop = Task.Run(async () => await (Task)typeof(CliApplication).GetMethod("RunConversationLoopAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(app, [_shell, _shell.Chat, stop.Token])!);
        try
        {
            var tree = Tui.Top.Subviews.OfType<TreePane>().Single();
            var widget = Descendants(tree).OfType<TreeView<ProjectsTreeItem>>().Single();
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (widget.SelectedObject?.RemoteDeviceId != "peer" && !loop.IsCompleted && DateTime.UtcNow < deadline) { Pump(); await Task.Delay(5); }
            if (loop.IsCompleted) await loop;
            Assert.Equal("peer", widget.SelectedObject?.RemoteDeviceId);
            Assert.True(Field<bool>(_shell.Chat, "_peerSelectionRequired"));
            Assert.Null(Field<object?>(app, "_persistenceService")); Assert.Null(Field<object?>(app, "_ownedSearchIndexer"));
            Assert.False(Field<CalendarSchedulerService>(app, "_scheduler").IsRunning);
            Assert.All(targets, target => Assert.Equal("peer", target)); Assert.NotEmpty(targets);
            Assert.DoesNotContain(History(), text => text.Contains("Restored conversation"));
        }
        finally
        {
            stop.Cancel();
            try { await loop.WaitAsync(TimeSpan.FromSeconds(3)); } catch (OperationCanceledException) { }
            Pump();
        }
    }

    private static IEnumerable<View> Descendants(View view)
    {
        foreach (var child in view.Subviews) { yield return child; foreach (var nested in Descendants(child)) yield return nested; }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Scoped_startup_deadline_and_cancellation_leave_input_disabled_and_never_open_a_local_chat(bool cancel)
    {
        await using var app = App(); using var wire = new Wire(); Attach(app, wire);
        var startup = new CliDeviceCommand("connect", "peer", TimeoutSeconds: 1);
        Set(app, "_peerStartup", startup); var topology = new DeviceTopologyService(); Set(app, "_deviceTopologyService", topology);
        _shell.AttachTreeServices(wire.Sessions, topology, "peer"); Pump(); _shell.Chat.SetPeerSelectionRequired(true);
        using var stop = new CancellationTokenSource(); if (cancel) stop.Cancel();
        var open = (Task<Automaton.AI.Interfaces.IAIProvider>)typeof(CliApplication).GetMethod("ActivatePeerStartupAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(app, [_shell, _shell.Chat, new ToolContext(), new CliUnconfiguredProvider("No local model"), startup, stop.Token])!;
        if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => open);
        else await Assert.ThrowsAsync<TimeoutException>(() => open);
        Assert.True(Field<bool>(_shell.Chat, "_peerSelectionRequired")); Assert.Empty(wire.Inputs); Assert.Equal(0, wire.LocalCalls);
    }

    private static CliApplication App() => new(new AppConfig { DefaultProvider = "mock", Providers = new()
    { ["mock"] = new ProviderConfig { Type = "mock", DefaultModel = "model" } } });
    private static RemoteConversationTranscript Snapshot(string state, string text = "Initial owner answer", long revision = 5) => new()
    {
        StateId = state, SessionId = "remote-session", Directory = "/peer/project/subdir", Worktree = "/peer/project",
        ResolvedModelId = "peer-model", ReasoningEffort = "high", Revision = revision,
        Messages = [new() { Id = "answer", Role = "assistant", Content = text }]
    };
    private static T Field<T>(object target, string name) => (T)target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target)!;
    private static void Set(object target, string name, object value) => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);
    private static void Attach(CliApplication app, Wire wire)
    { Set(app, "_remoteSessionService", wire.Sessions); Set(app, "_remoteInteractions", wire.Bridge); Set(app, "_remoteConversations", wire.Client); }
    private List<string> History() => Field<IEnumerable>(_shell.Chat, "_history").Cast<object>().Select(item => item.ToString()!).ToList();
    private static void Pump() { for (var i = 0; i < 8; i++) Tui.MainLoop?.MainIteration(); }

    private sealed class Wire : IRemoteCommandHandler, IDisposable
    {
        internal readonly RemoteSessionService Sessions;
        internal readonly CliRemoteInteractionBridge Bridge;
        internal readonly CliRemoteConversationClient Client;
        internal readonly List<SessionInputBody> Inputs = [];
        internal readonly List<ConnectionEnvelope> Cancels = [];
        internal string Source = "peer";
        internal RemoteConversationTranscript Snapshot = RemoteReconciliationTests.Snapshot("remote-state");
        internal Action<ConnectionEnvelope>? OnInput;
        internal int LocalCalls, Prompts, Unanswered;
        private readonly string _local;
        public Wire()
        {
            var identity = new DeviceIdentityService(); _local = identity.LoadOrCreate().DeviceId;
            Sessions = new(identity, this);
            Bridge = new(_local, (_, _) => { Prompts++; return Task.FromResult(true); },
                (_, _) => { Prompts++; return Task.FromResult(new QuestionResponse { Answer = "Unexpected" }); },
                Sessions.SendRemotePermissionResponse, (peer, id, response) => { if (response.TimedOut) Unanswered++; Sessions.SendRemoteQuestionResponse(peer, id, response); });
            // Transport intentionally runs first to test replies arriving before outbound capture.
            Sessions.OutboundMessageCreated += Transport;
            Sessions.OutboundMessageCreated += Bridge.OnOutbound;
            Client = new(Sessions, Bridge);
        }
        private void Transport(object? sender, string json)
        {
            var envelope = ConnectionMessageSerializer.DeserializeEnvelope(json)!;
            if (envelope.Type == ConnectionMessageTypes.SessionCancel) { Cancels.Add(envelope); return; }
            if (envelope.Type != ConnectionMessageTypes.SessionInput) return;
            Inputs.Add(ConnectionMessageSerializer.DeserializeBody<SessionInputBody>(envelope)!);
            if (OnInput != null) OnInput(envelope); else Reply(envelope, Snapshot);
        }
        internal void Reply(ConnectionEnvelope request, RemoteConversationTranscript snapshot)
            => Deliver(Event(request, new SessionEventBody { Kind = "status", Chunk = JsonSerializer.Serialize(snapshot) }));
        internal ConnectionEnvelope Event(ConnectionEnvelope request, SessionEventBody body)
            => ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.SessionEvent, Source, body, _local, request.Id);
        internal void Deliver(ConnectionEnvelope envelope) { Bridge.OnInbound(null, envelope); Sessions.HandleInboundEnvelope(envelope); }
        public string GetWelcomeText() => "No local execution";
        public Task<RemoteCommandResult> ExecuteAsync(string commandText, CancellationToken cancellationToken = default)
        { LocalCalls++; throw new InvalidOperationException("Must not execute local commands"); }
        public void Dispose() { Sessions.OutboundMessageCreated -= Transport; Sessions.OutboundMessageCreated -= Bridge.OnOutbound; Bridge.Dispose(); }
    }
}
