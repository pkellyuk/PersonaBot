using System.Reflection;
using System.Text.Json;
using Automaton.Cli.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Streaming;
using Automaton.AI.Interfaces;
using Automaton.AI.Services;
using Xunit;

namespace Automaton.Cli.Tests;

[Collection("SearchHistoryUi")]
public sealed class RemotePromptProtocolTests
{
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Real_owner_and_client_close_a_nested_prompt_and_continue_the_same_turn(bool question)
    {
        var displayed = Signal(); var closed = Signal(); var shown = 0; var nestedCancelled = false;
        var runner = new Runner(async (interactions, token) =>
        {
            using var nested = CancellationTokenSource.CreateLinkedTokenSource(token);
            Task pending = question ? interactions.Question(new() { Question = "expire" }, nested.Token)
                : interactions.Permission(new() { Permission = "expire" }, nested.Token);
            await displayed.Task.WaitAsync(token);
            nested.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pending);
            nestedCancelled = true; Assert.False(token.IsCancellationRequested);
            await interactions.Permission(new() { Permission = "continue" }, token);
        });
        var harness = await Harness.Create(runner);
        using var bridge = harness.Bridge(async (text, token) =>
        {
            shown++;
            if (text.Contains("expire", StringComparison.Ordinal))
            {
                displayed.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, token); } finally { closed.TrySetResult(); }
            }
            return true;
        }, async (_, token) => { shown++; displayed.TrySetResult(); try { await Task.Delay(Timeout.Infinite, token); return new(); } finally { closed.TrySetResult(); } });
        var status = await harness.Run(bridge, version: 1);
        // WaitAsync cancellation may win before the callback's finally resumes.
        // Observe real callback closure separately, rather than assuming scheduler order.
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal("status", status.Kind); Assert.True(nestedCancelled); Assert.Equal(2, shown);
        Assert.Equal(2, harness.Closed.Count); Assert.Single(harness.Replies); Assert.Equal(1, runner.ModernCalls); Assert.Equal(0, runner.LegacyCalls);
        Assert.All(harness.Closed, envelope => { Assert.Equal(harness.RequestId, envelope.ReplyTo); Assert.Equal("client", envelope.TargetDeviceId); });
    }

    [Fact]
    public async Task Owner_rejects_wrong_peer_target_and_reply_id_without_consuming_the_pending_permission()
    {
        var permitted = false; var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new Runner(async (interactions, token) => { await interactions.Permission(new() { Permission = "check" }, token); permitted = true; });
        var harness = await Harness.Create(runner);
        using var bridge = harness.Bridge((_, _) => { shown.TrySetResult(); return answer.Task; });
        var running = harness.Run(bridge, 1); await shown.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var id = harness.PromptIds.Single();
        harness.Reply(id, source: "other"); harness.Reply(id, target: "other"); harness.Reply(id, replyTo: "wrong");
        await Task.Delay(30); Assert.False(permitted); Assert.False(running.IsCompleted);
        answer.SetResult(true); Assert.Equal("status", (await running).Kind); Assert.True(permitted);
    }

    [Fact]
    public async Task Legacy_send_keeps_its_original_callbacks_and_does_not_emit_new_close_events()
    {
        var runner = new Runner((_, _) => throw new Exception("Unexpected modern path"));
        var harness = await Harness.Create(runner); using var bridge = harness.Bridge((_, _) => Task.FromResult(true));
        Assert.Equal("status", (await harness.Run(bridge, version: null)).Kind); Assert.Equal(1, runner.LegacyCalls); Assert.Equal(0, runner.ModernCalls); Assert.Empty(harness.Closed);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task Unsupported_version_is_refused_before_runner_or_settings_mutation(int version)
    {
        var runner = new Runner((_, _) => throw new Exception("Unexpected execution")); var harness = await Harness.Create(runner);
        var persistence = new ConversationPersistenceService(harness.StateId); var revision = (await persistence.LoadStateAsync())!.Revision;
        using var bridge = harness.Bridge((_, _) => throw new Exception("Unexpected prompt"));
        var status = await harness.Run(bridge, version, systemPrompt: "Do not save this");
        Assert.Equal("error", status.Kind); Assert.Equal(0, runner.ModernCalls + runner.LegacyCalls); Assert.Equal(revision, (await persistence.LoadStateAsync())!.Revision);
    }

    [Fact]
    public async Task Transcript_advertises_only_a_runner_with_the_optional_owner_capability()
    {
        var current = await Harness.Create(new Runner((_, _) => Task.CompletedTask));
        Assert.Equal(1, (await current.Transcript()).PromptProtocolVersion);
        var legacy = await Harness.Create(new LegacyRunner()); Assert.Null((await legacy.Transcript()).PromptProtocolVersion);
        using var bridge = legacy.Bridge((_, _) => throw new Exception("Unexpected prompt"));
        Assert.Equal("error", (await legacy.Run(bridge, 1)).Kind);
        var absent = JsonSerializer.Serialize(new RemoteConversationTranscript()); Assert.DoesNotContain("PromptProtocolVersion", absent);
    }

    [Fact]
    public void CLI_request_factory_opts_in_only_to_the_supported_advertised_version()
    {
        Assert.Null(RemoteConversationRequestFactory.CreateStreamingSend("id", "name", "folder", "text").PromptProtocolVersion);
        Assert.Equal(1, RemoteConversationRequestFactory.CreateStreamingSend("id", "name", "folder", "text", promptProtocolVersion: 1).PromptProtocolVersion);
        Assert.Null(RemoteConversationRequestFactory.CreateStreamingSend("id", "name", "folder", "text", promptProtocolVersion: 2).PromptProtocolVersion);
    }

    [Fact]
    public async Task Prompt_closure_never_completes_a_core_query_or_enters_session_history()
    {
        var identity = new DeviceIdentityService(); var localId = identity.LoadOrCreate().DeviceId;
        var client = new RemoteSessionService(identity, new Commands()); ConnectionEnvelope? outbound = null;
        client.OutboundMessageCreated += (_, json) => { var message = ConnectionMessageSerializer.DeserializeEnvelope(json); if (message?.Type == ConnectionMessageTypes.SessionInput) outbound = message; };
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var query = client.QueryStreamingAsync("peer-owner", "Owner", new() { Kind = SessionInputBody.KindConversationSendStreaming, StateId = "test", UserMessage = "fixture", PromptProtocolVersion = 1 }, onTextDelta: null, recordInSession: true, cancellationToken: stop.Token);
        Assert.NotNull(outbound); var before = Assert.Single(client.Sessions).Messages.Count;
        client.HandleInboundEnvelope(ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.SessionEvent, "peer-owner", new SessionEventBody { Kind = "prompt_closed", Stream = "prompt_closed", Chunk = JsonSerializer.Serialize(new RemotePromptClosedBody { RequestId = "prompt", PromptKind = "question" }) }, localId, outbound.Id));
        Assert.False(query.IsCompleted); Assert.Equal(before, Assert.Single(client.Sessions).Messages.Count);
        client.HandleInboundEnvelope(ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.SessionEvent, "peer-owner", new SessionEventBody { Stream = "permission_response", Chunk = JsonSerializer.Serialize(new RemotePermissionResponseBody { RequestId = "expired", Granted = true }) }, localId, "expired"));
        client.HandleInboundEnvelope(ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.SessionEvent, "peer-owner", new SessionEventBody { Stream = "question_response", Chunk = JsonSerializer.Serialize(new RemoteQuestionResponseBody { RequestId = "expired", Response = new() { Answer = "late" } }) }, localId, "expired"));
        Assert.False(query.IsCompleted); Assert.Equal(before, Assert.Single(client.Sessions).Messages.Count);
        client.HandleInboundEnvelope(ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.SessionEvent, "peer-owner", new SessionEventBody { Kind = "status", Stream = "session", Chunk = "finished" }, localId, outbound.Id));
        Assert.True((await query).Success);
    }

    [Fact]
    public async Task Actual_AI_service_carries_nested_cancellation_and_preserves_global_permission_override()
    {
        var displayed = Signal(); var closed = Signal();
        var registry = new ToolRegistry(); var probe = new Probe(displayed.Task); await registry.RegisterAsync(probe);
        var provider = new Provider("probe", "{}"); var service = Service(provider, registry, permissionOverride: "all");
        var harness = await Harness.Create(service); var cancelled = false;
        using var bridge = harness.Bridge((_, _) => throw new Exception("Global all must not ask for permission"), async (_, token) =>
        { displayed.TrySetResult(); try { await Task.Delay(Timeout.Infinite, token); return new(); } finally { cancelled = true; closed.TrySetResult(); } });
        var result = await harness.Run(bridge, 1);
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal("status", result.Kind); Assert.True(probe.Continued); Assert.True(cancelled); Assert.Equal(2, provider.Calls); Assert.Single(harness.Closed);
    }

    [Fact]
    public async Task Actual_remote_script_deadline_closes_the_question_reaps_the_worker_and_continues_the_model_turn()
    {
        await using var processes = new CliProcessHost(); var registry = new ToolRegistry(); await registry.RegisterAsync(new CliCSharpScriptTool(processes, registry));
        // The script deadline includes cold worker/Roslyn startup. Give that
        // phase time to reach the question, keeping the turn watchdog separate
        // so a root timeout cannot masquerade as script-deadline completion.
        var provider = new Provider("csharp_script", JsonSerializer.Serialize(new { script = "File.WriteAllText(\"remote-script.pid\", Environment.ProcessId.ToString()); await Context.AskQuestionCallback!(new QuestionRequest { Question = \"Expire remote script\" }); return 1;", timeoutMs = 10000 }));
        var harness = await Harness.Create(Service(provider, registry)); var cancelled = false; var shown = false; var closed = Signal();
        using var bridge = harness.Bridge((_, _) => Task.FromResult(true), async (_, token) =>
        { shown = true; try { await Task.Delay(Timeout.Infinite, token); return new(); } finally { cancelled = true; closed.TrySetResult(); } });
        var result = await harness.Run(bridge, 1, watchdog: TimeSpan.FromSeconds(30));
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal("status", result.Kind); Assert.True(shown); Assert.True(cancelled); Assert.Equal(2, provider.Calls);
        var closures = harness.Closed.Select(envelope => JsonSerializer.Deserialize<RemotePromptClosedBody>(
            ConnectionMessageSerializer.DeserializeBody<SessionEventBody>(envelope)!.Chunk!)!).ToArray();
        Assert.Single(closures, item => item.PromptKind == "question");
        Assert.Equal(closures.Length, closures.Select(item => item.RequestId).Distinct().Count());
        var marker = Path.Combine(harness.Folder, "remote-script.pid"); Assert.True(File.Exists(marker));
        var pid = int.Parse(await File.ReadAllTextAsync(marker));
        try { using var process = System.Diagnostics.Process.GetProcessById(pid); Assert.True(process.HasExited); } catch (ArgumentException) { }
    }

    [Fact]
    public async Task Cancelling_the_turn_also_cancels_a_nested_prompt_that_supplied_no_token()
    {
        var registry = new ToolRegistry(); await registry.RegisterAsync(new RootBoundProbe());
        var provider = new Provider("root-probe", "{}"); var harness = await Harness.Create(Service(provider, registry, permissionOverride: "all"));
        var shown = Signal(); var closed = Signal(); var cancelled = false;
        using var bridge = harness.Bridge((_, _) => throw new Exception("Unexpected permission"), async (_, token) =>
        { shown.TrySetResult(); try { await Task.Delay(Timeout.Infinite, token); return new(); } finally { cancelled = true; closed.TrySetResult(); } });
        var running = harness.Run(bridge, 1); await shown.Task.WaitAsync(TimeSpan.FromSeconds(3)); harness.Cancel();
        var result = await running.WaitAsync(TimeSpan.FromSeconds(3));
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal("error", result.Kind); Assert.True(cancelled); Assert.Equal(1, provider.Calls);
    }

    private static RemoteConversationService Service(Provider provider, IToolRegistry registry, string permissionOverride = "ask")
    {
        var config = new AppConfig { DefaultProvider = "fixture", PermissionOverride = permissionOverride,
            Llm = new() { Provider = "fixture", Model = "fixture" }, Providers = new() { ["fixture"] = new() { Enabled = true, Type = "openai-compatible", DefaultModel = "fixture" } } };
        return new(new ConversationTurnProcessor(provider, registry, config.Llm, config), new(), new Factory(provider), config, config.Llm,
            maxToolRoundTripsPerUserMessage: 4, maxRoundTripBudgetRefills: 0, enforceToolUseGrounding: false);
    }
    private sealed class Factory(IAIProvider provider) : IProviderFactory { public IAIProvider CreateProvider(string providerId, ProviderConfig config) => provider; }
    private sealed class Provider(string tool, string arguments) : IAIProvider
    {
        public string Id => "fixture"; internal int Calls;
        public Task<AIResponse> GenerateResponseAsync(List<Message> messages, Dictionary<string, JsonSchema> tools, string model, double? temperature = null, int? maxTokens = null, CancellationToken cancellationToken = default, Action<string>? textDeltaCallback = null, RawStreamRecorder? rawStreamRecorder = null)
        {
            cancellationToken.ThrowIfCancellationRequested(); Calls++;
            return Task.FromResult(Calls == 1 ? new AIResponse { ToolCalls = [new() { Id = "nested-call", Tool = tool, Arguments = arguments }], FinishReason = "tool_calls" }
                : new AIResponse { Text = "Turn completed after the prompt ended.", FinishReason = "stop" });
        }
    }
    private sealed class Probe(Task displayed) : ITool
    {
        public string Id => "probe"; public string Description => "Nested cancellation fixture"; public JsonSchema Parameters { get; } = new() { Type = "object" }; internal bool Continued;
        public async Task<ToolResult> ExecuteAsync(string args, ToolContext context)
        {
            Assert.NotNull(context.AskPermissionWithCancellationCallback); Assert.NotNull(context.AskQuestionWithCancellationCallback);
            await context.AskPermissionWithCancellationCallback(new() { Permission = "probe" }, context.CancellationToken);
            using var nested = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
            var pending = context.AskQuestionWithCancellationCallback(new() { Question = "expire probe" }, nested.Token);
            await displayed.WaitAsync(context.CancellationToken);
            nested.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pending);
            Assert.False(context.CancellationToken.IsCancellationRequested); Continued = true; return new() { Output = "Nested prompt ended" };
        }
    }
    private sealed class RootBoundProbe : ITool
    {
        public string Id => "root-probe"; public string Description => "Root cancellation fixture"; public JsonSchema Parameters { get; } = new() { Type = "object" };
        public async Task<ToolResult> ExecuteAsync(string args, ToolContext context)
        { await context.AskQuestionWithCancellationCallback!(new() { Question = "Wait for root cancellation" }, CancellationToken.None); return new() { Output = "Must not finish" }; }
    }

    private sealed class Harness
    {
        internal string StateId = "prompt-" + Guid.NewGuid().ToString("N");
        internal string Folder = Directory.CreateDirectory(Path.Combine(CliTestEnvironment.HomeDirectory, "prompts", Guid.NewGuid().ToString("N"))).FullName;
        internal string RequestId = Guid.NewGuid().ToString("N");
        internal readonly List<ConnectionEnvelope> Closed = []; internal readonly List<string> PromptIds = []; internal readonly List<string> Replies = [];
        internal readonly RemoteSessionService Owner; private readonly string _ownerId;
        private Harness(IRemoteConversationService runner)
        { var identity = new DeviceIdentityService(); _ownerId = identity.LoadOrCreate().DeviceId; Owner = new(identity, new Commands(), runner); }
        internal static async Task<Harness> Create(IRemoteConversationService runner)
        {
            var harness = new Harness(runner);
            Assert.True(await new ConversationPersistenceService(harness.StateId).SaveStateAsync(new() { Directory = harness.Folder, Worktree = harness.Folder }));
            return harness;
        }
        internal async Task<RemoteConversationTranscript> Transcript()
        {
            var result = await (Task<RemoteCommandResult>)typeof(RemoteSessionService).GetMethod("ExecuteConversationGetAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(Owner, [new SessionInputBody { StateId = StateId }])!;
            return JsonSerializer.Deserialize<RemoteConversationTranscript>(result.Output)!;
        }
        internal CliRemoteInteractionBridge Bridge(Func<string, CancellationToken, Task<bool>> permission, Func<QuestionRequest, CancellationToken, Task<QuestionResponse>>? question = null) =>
            new("client", permission, question ?? ((_, _) => Task.FromResult(QuestionResponse.Unanswered())),
                (_, id, granted) => { Replies.Add(id); Reply(id, granted: granted); },
                (_, id, response) => { Replies.Add(id); Owner.HandleInboundEnvelope(ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.SessionEvent, "client", new SessionEventBody { Stream = "question_response", Chunk = JsonSerializer.Serialize(new RemoteQuestionResponseBody { RequestId = id, Response = response }) }, _ownerId, id)); });
        internal void Reply(string id, string source = "client", string? target = null, string? replyTo = null, bool granted = true) =>
            Owner.HandleInboundEnvelope(ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.SessionEvent, source, new SessionEventBody { Stream = "permission_response", Chunk = JsonSerializer.Serialize(new RemotePermissionResponseBody { RequestId = id, Granted = granted }) }, target ?? _ownerId, replyTo ?? id));
        internal void Cancel() => Owner.HandleInboundEnvelope(ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.SessionCancel, "client", new SessionCancelBody { RequestId = RequestId }, _ownerId, RequestId));
        internal async Task<SessionEventBody> Run(CliRemoteInteractionBridge bridge, int? version, string? systemPrompt = null, TimeSpan? watchdog = null)
        {
            var input = new SessionInputBody { Kind = SessionInputBody.KindConversationSendStreaming, StateId = StateId, UserMessage = "Protocol fixture", FallbackWorkingDirectory = Folder, PromptProtocolVersion = version, SystemPrompt = systemPrompt };
            using var lifetime = new CancellationTokenSource(watchdog ?? TimeSpan.FromSeconds(10)); var done = new TaskCompletionSource<SessionEventBody>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Outbound(object? _, string json)
            {
                var envelope = ConnectionMessageSerializer.DeserializeEnvelope(json)!; if (envelope.ReplyTo != RequestId) return;
                var body = ConnectionMessageSerializer.DeserializeBody<SessionEventBody>(envelope); if (body == null) return;
                if (body.Stream == "prompt_closed") Closed.Add(envelope);
                if (body.Stream is "permission_request" or "question_request") PromptIds.Add(JsonDocument.Parse(body.Chunk!).RootElement.GetProperty("requestId").GetString()!);
                bridge.OnInbound(null, envelope); if (body.Kind is "status" or "error") done.TrySetResult(body);
            }
            Owner.OutboundMessageCreated += Outbound;
            try
            {
                return await bridge.RunAsync(_ownerId, input, token =>
                {
                    var envelope = ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.SessionInput, "client", input, _ownerId, envelopeId: RequestId);
                    bridge.OnOutbound(null, JsonSerializer.Serialize(envelope)); Owner.HandleInboundEnvelope(envelope); return done.Task.WaitAsync(token);
                }, lifetime.Token);
            }
            finally { Owner.OutboundMessageCreated -= Outbound; }
        }
    }
    private sealed class Commands : IRemoteCommandHandler
    {
        public string GetWelcomeText() => "";
        public Task<RemoteCommandResult> ExecuteAsync(string commandText, CancellationToken cancellationToken = default) => throw new InvalidOperationException("Unexpected command");
    }
    private class LegacyRunner : IRemoteConversationService
    {
        internal int LegacyCalls;
        public Task<RemoteConversationTranscript> SendMessageAsync(string stateId, string displayName, string fallbackWorkingDirectory, string userMessage, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public virtual async Task<RemoteConversationTranscript> SendMessageWithStreamingAsync(string stateId, string displayName, string fallbackWorkingDirectory, string userMessage, Action<string>? onTextDelta = null, Action<RemoteConversationStreamEvent>? onStreamEvent = null, Func<PermissionRequest, Task>? askPermission = null, Func<QuestionRequest, Task<QuestionResponse>>? askQuestion = null, string? calendarTaskId = null, RawStreamRecorder? rawStreamRecorder = null, IReadOnlyList<ChatAttachment>? attachments = null, CancellationToken cancellationToken = default)
        { LegacyCalls++; if (askPermission != null) await askPermission(new() { Permission = "legacy" }); return new() { StateId = stateId, Directory = fallbackWorkingDirectory }; }
        public void ClearConversation(string stateId) => throw new NotSupportedException();
    }
    private sealed class Runner(Func<RemoteConversationInteractions, CancellationToken, Task> run) : LegacyRunner, IRemoteConversationInteractions
    {
        internal int ModernCalls;
        public async Task<RemoteConversationTranscript> SendMessageWithCancellableInteractionsAsync(string stateId, string displayName, string fallbackWorkingDirectory, string userMessage, RemoteConversationInteractions interactions, Action<string>? onTextDelta = null, Action<RemoteConversationStreamEvent>? onStreamEvent = null, string? calendarTaskId = null, RawStreamRecorder? rawStreamRecorder = null, IReadOnlyList<ChatAttachment>? attachments = null, CancellationToken cancellationToken = default)
        { ModernCalls++; await run(interactions, cancellationToken); return new() { StateId = stateId, Directory = fallbackWorkingDirectory }; }
    }
}
