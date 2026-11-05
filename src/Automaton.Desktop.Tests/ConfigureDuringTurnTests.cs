using System.Reflection;
using System.Text.Json;
using Automaton.AI.Interfaces;
using Automaton.AI.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Streaming;
using Xunit;

namespace Automaton.Desktop.Tests;

/// <summary>
/// A chat's settings changed while its turn runs, through the real host request handler and the
/// real conversation service: the change is kept, shown at once, and survives the turn's own save.
/// </summary>
public sealed class ConfigureDuringTurnTests
{
    /// <summary>A model that holds its answer until told to give it.</summary>
    private sealed class HeldModel : IAIProvider
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string Id => "held";

        public async Task<AIResponse> GenerateResponseAsync(
            List<Message> messages,
            Dictionary<string, JsonSchema> tools,
            string model,
            double? temperature = null,
            int? maxTokens = null,
            CancellationToken cancellationToken = default,
            Action<string>? textDeltaCallback = null,
            RawStreamRecorder? rawStreamRecorder = null)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return new AIResponse { Text = "Done.", FinishReason = "stop" };
        }
    }

    private sealed class Factory(IAIProvider provider) : IProviderFactory
    {
        public IAIProvider CreateProvider(string providerId, ProviderConfig config) => provider;
    }

    private sealed class NoCommands : IRemoteCommandHandler
    {
        public string GetWelcomeText() => string.Empty;

        public Task<RemoteCommandResult> ExecuteAsync(string text, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Unexpected command");
    }

    private static (RemoteConversationService Conversations, RemoteSessionService Host, HeldModel Model) NewHost()
    {
        var model = new HeldModel();
        var appConfig = new AppConfig
        {
            DefaultProvider = "local",
            Providers = new Dictionary<string, ProviderConfig>(StringComparer.OrdinalIgnoreCase)
            {
                ["local"] = new() { Enabled = true, DefaultModel = "local-model" }
            }
        };
        var llmConfig = new LlmConfig { Provider = "local", Model = "local-model", MaxTokens = 2048 };
        var processor = new ConversationTurnProcessor(model, new ToolRegistry(), llmConfig, appConfig);
        var conversations = new RemoteConversationService(
            processor,
            new ConversationCompressionSettings { ContextLimitTokens = 100000 },
            new Factory(model),
            appConfig,
            llmConfig,
            enforceToolUseGrounding: false);
        var host = new RemoteSessionService(new DeviceIdentityService(), new NoCommands(), conversations);
        return (conversations, host, model);
    }

    private static async Task<string> SeedChat()
    {
        var stateId = $"configure-during-turn-{Guid.NewGuid():N}";
        var state = new ConversationState
        {
            SessionId = Guid.NewGuid().ToString(),
            ShowThinkingEnabled = true,
            Messages =
            [
                new Message { Id = Guid.NewGuid().ToString(), Role = "user", Content = "hello" },
                new Message { Id = Guid.NewGuid().ToString(), Role = "assistant", Content = "hi" }
            ]
        };
        Assert.True(await new ConversationPersistenceService(stateId).SaveStateAsync(state));
        return stateId;
    }

    /// <summary>The host's request handler is private; it is the code under test, so it is called as the wire calls it.</summary>
    private static Task<RemoteCommandResult> Handle(RemoteSessionService host, SessionInputBody input)
    {
        var method = typeof(RemoteSessionService).GetMethod("HandleSessionInputAsync", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("RemoteSessionService.HandleSessionInputAsync was not found");
        return (Task<RemoteCommandResult>)method.Invoke(host, [input, CancellationToken.None])!;
    }

    private static SessionInputBody Configure(string stateId, string modelId, bool showThinking) => new()
    {
        Kind = SessionInputBody.KindConversationConfigure,
        StateId = stateId,
        DisplayName = "Test chat",
        FallbackWorkingDirectory = Path.GetTempPath(),
        SelectedProviderKey = "local",
        SelectedModelId = modelId,
        ShowThinkingEnabled = showThinking
    };

    private static async Task<ConversationState> WaitForSavedState(string stateId, Func<ConversationState, bool> done)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        ConversationState? state = null;
        while (DateTime.UtcNow < deadline)
        {
            state = await new ConversationPersistenceService(stateId).LoadStateAsync();
            if (state != null && done(state))
            {
                return state;
            }

            await Task.Delay(50);
        }

        Assert.Fail($"The saved state never reached the expected settings: model={state?.SelectedModelId} showThinking={state?.ShowThinkingEnabled}");
        return state!;
    }

    [Fact]
    public async Task ASettingsChangeMidTurn_IsAccepted_ShownAtOnce_AndSurvivesTheTurnsOwnSave()
    {
        var (conversations, host, model) = NewHost();
        var stateId = await SeedChat();

        var turn = conversations.SendMessageWithStreamingAsync(stateId, "Test chat", Path.GetTempPath(), "go on");
        await model.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // The gate is the turn's now; before the fix this was refused with "The conversation is busy".
        var result = await Handle(host, Configure(stateId, "cloud-model", showThinking: false));
        Assert.True(result.Success, result.Output);
        var shown = JsonSerializer.Deserialize<RemoteConversationTranscript>(result.Output)!;
        Assert.Equal("cloud-model", shown.SelectedModelId);
        Assert.False(shown.ShowThinkingEnabled);

        // A peer refreshing mid-turn sees the same, not the saved value about to be replaced.
        var refreshed = await Handle(host, new SessionInputBody { Kind = SessionInputBody.KindConversationGet, StateId = stateId, DisplayName = "Test chat" });
        Assert.True(refreshed.Success, refreshed.Output);
        Assert.Equal("cloud-model", JsonSerializer.Deserialize<RemoteConversationTranscript>(refreshed.Output)!.SelectedModelId);

        model.Release.SetResult();
        var finalTranscript = await turn.WaitAsync(TimeSpan.FromSeconds(10));

        // The turn's own final save carries the change, and so does what it hands back.
        Assert.Equal("cloud-model", finalTranscript.SelectedModelId);
        Assert.False(finalTranscript.ShowThinkingEnabled);
        var saved = await WaitForSavedState(stateId, state => state.SelectedModelId == "cloud-model");
        Assert.False(saved.ShowThinkingEnabled);
        Assert.Contains(saved.Messages, message => message.Role == "assistant" && message.Content == "Done.");
        Assert.Contains(saved.Messages, message => message.Role == "user" && message.Content == "go on");
        Assert.Null(ConversationSettingsDuringTurn.Peek(stateId));
    }

    [Fact]
    public async Task TwoChangesMidTurn_TheLaterWinsFieldByField()
    {
        var (conversations, host, model) = NewHost();
        var stateId = await SeedChat();

        var turn = conversations.SendMessageWithStreamingAsync(stateId, "Test chat", Path.GetTempPath(), "go on");
        await model.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True((await Handle(host, Configure(stateId, "first-model", showThinking: false))).Success);
        Assert.True((await Handle(host, new SessionInputBody
        {
            Kind = SessionInputBody.KindConversationConfigure,
            StateId = stateId,
            DisplayName = "Test chat",
            SelectedModelId = "second-model"
        })).Success);

        model.Release.SetResult();
        await turn.WaitAsync(TimeSpan.FromSeconds(10));

        var saved = await WaitForSavedState(stateId, state => state.SelectedModelId == "second-model");
        Assert.False(saved.ShowThinkingEnabled);
        Assert.Equal("local", saved.SelectedProviderKey);
    }

    [Fact]
    public async Task ASettingsChangeWhileTheChatIsIdle_IsWrittenStraightAway()
    {
        var (_, host, _) = NewHost();
        var stateId = await SeedChat();

        var result = await Handle(host, Configure(stateId, "cloud-model", showThinking: false));

        Assert.True(result.Success, result.Output);
        var saved = await new ConversationPersistenceService(stateId).LoadStateAsync();
        Assert.Equal("cloud-model", saved!.SelectedModelId);
        Assert.False(saved.ShowThinkingEnabled);
        Assert.Null(ConversationSettingsDuringTurn.Peek(stateId));
    }

    [Fact]
    public async Task AChangeHeldWhileSomethingElseOwnsTheChat_IsWrittenWhenItLetsGo()
    {
        var (_, host, _) = NewHost();
        var stateId = await SeedChat();

        // Not a turn: a scheduled run or a CLI workspace action holding the gate, which saves no settings.
        var other = await ConversationExecutionGate.EnterAsync(stateId, CancellationToken.None);
        Assert.True((await Handle(host, Configure(stateId, "cloud-model", showThinking: false))).Success);
        var before = await new ConversationPersistenceService(stateId).LoadStateAsync();
        Assert.NotEqual("cloud-model", before!.SelectedModelId);

        other.Dispose();

        var saved = await WaitForSavedState(stateId, state => state.SelectedModelId == "cloud-model");
        Assert.False(saved.ShowThinkingEnabled);
        Assert.Null(ConversationSettingsDuringTurn.Peek(stateId));
    }

    [Fact]
    public void ASend_DropsTheFieldsItSetsFromWhatIsHeld_AndKeepsTheRest()
    {
        var stateId = $"supersede-{Guid.NewGuid():N}";
        ConversationSettingsDuringTurn.Hold(stateId, new ConversationSettingsChange { SelectedModelId = "old", SystemPrompt = "prompt" });

        ConversationSettingsDuringTurn.Supersede(stateId, new ConversationSettingsChange { SelectedModelId = "new" });

        var held = ConversationSettingsDuringTurn.TakeAsWriter(stateId)!;
        Assert.Null(held.SelectedModelId);
        Assert.Equal("prompt", held.SystemPrompt);
    }

    [Fact]
    public void AChangePutBack_GoesUnderAnythingHeldSince()
    {
        var stateId = $"restore-{Guid.NewGuid():N}";
        Assert.True(ConversationSettingsDuringTurn.Hold(stateId, new ConversationSettingsChange { SelectedModelId = "newer" }));

        Assert.False(ConversationSettingsDuringTurn.Restore(stateId, new ConversationSettingsChange { SelectedModelId = "older", ReasoningEffort = "high" }));

        var held = ConversationSettingsDuringTurn.TakeAsWriter(stateId)!;
        Assert.Equal("newer", held.SelectedModelId);
        Assert.Equal("high", held.ReasoningEffort);
    }
}
