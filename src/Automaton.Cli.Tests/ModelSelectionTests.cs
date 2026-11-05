using System.Reflection;
using Automaton.AI.Interfaces;
using Automaton.Cli.Services;
using Automaton.Cli.Shell;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Streaming;
using Microsoft.Data.Sqlite;
using Terminal.Gui;
using Xunit;
using CliApplication = Automaton.Cli.Services.Application;
using Tui = Terminal.Gui.Application;

namespace Automaton.Cli.Tests;

[Collection("Tui")]
public sealed class ModelSelectionTests : IDisposable
{
    private readonly SynchronizationContext? _previous = SynchronizationContext.Current;
    private readonly AppShell _shell = new();
    public ModelSelectionTests()
    {
        Tui.Init(new FakeDriver());
        _shell.InitializeUi();
        SynchronizationContext.SetSynchronizationContext(_previous);
    }
    public void Dispose() { _shell.Dispose(); Tui.Shutdown(); SynchronizationContext.SetSynchronizationContext(_previous); }

    [Fact]
    public async Task Fresh_chat_uses_the_shared_default_and_does_not_inherit_the_prior_chats_model()
    {
        var config = Config();
        await using var app = new CliApplication(config);
        app.ApplyConversationModelAndEffort(new ConversationState { SelectedProviderKey = "other", SelectedModelId = "custom" }, null);
        Assert.Equal("custom", config.Llm.Model);
        app.ApplyConversationModelAndEffort(null, null);
        Assert.Equal("preferred", config.Llm.Provider);
        Assert.Equal("preferred-model", config.Llm.Model);
        Assert.Equal("preferred", config.DefaultProvider);
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("removed")]
    public async Task Unavailable_saved_provider_discards_its_model_and_unsupported_effort(string unavailable)
    {
        var config = Config();
        await using var app = new CliApplication(config);
        var state = new ConversationState { SelectedProviderKey = unavailable, SelectedModelId = "wrong-endpoint-model", ReasoningEffort = "xhigh" };
        var selection = CliModelSelection.Resolve(config, state.SelectedProviderKey, state.SelectedModelId, state.ReasoningEffort);
        Assert.NotNull(selection.Notice);
        Assert.Null(selection.Effort);
        app.ApplyConversationModelAndEffort(state, null);
        Assert.Equal("preferred", config.Llm.Provider);
        Assert.Equal("preferred-model", config.Llm.Model);
        Assert.Throws<ArgumentException>(() => CliModelSelection.Resolve(config, unavailable, "model", null, strict: true));
    }

    [Fact]
    public async Task Provider_creation_failure_preserves_the_current_live_selection()
    {
        var config = Config();
        config.Providers["broken"] = new ProviderConfig { Type = "invalid-provider-type", DefaultModel = "broken" };
        await using var app = new CliApplication(config);
        app.ApplyConversationModelAndEffort(null, null);
        Assert.Throws<NotSupportedException>(() => app.ApplyConversationModelAndEffort(new ConversationState { SelectedProviderKey = "broken" }, null));
        Assert.Equal("preferred", config.Llm.Provider);
        Assert.Equal("preferred-model", config.Llm.Model);
    }

    [Fact]
    public async Task Saved_model_change_is_per_conversation_and_failed_save_keeps_the_prior_model()
    {
        var config = Config();
        await using var app = new CliApplication(config);
        app.ApplyConversationModelAndEffort(null, null);
        var id = "model-test-" + Guid.NewGuid().ToString("N");
        var persistence = new CliConversationPersistence(id);
        await persistence.LoadStateAsync();
        typeof(CliApplication).GetField("_persistenceService", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(app, persistence);
        var context = new ToolContext { Messages = [new Message { Id = Guid.NewGuid().ToString(), Role = "user", Content = "Hello" }] };
        var selection = CliModelSelection.Resolve(config, "other", null, "high", strict: true);
        await app.SelectConversationModelAsync(context, selection);
        var saved = Assert.IsType<ConversationState>(await persistence.LoadStateAsync());
        Assert.Equal("other", saved.SelectedProviderKey);
        Assert.Equal("other-model", saved.SelectedModelId);
        Assert.Equal("high", saved.ReasoningEffort);
        Assert.Equal("preferred", config.DefaultProvider);
        var trigger = "fail_model_" + Guid.NewGuid().ToString("N");
        ConfigDatabase.Instance.Execute($"CREATE TRIGGER {trigger} BEFORE INSERT ON ConversationState WHEN NEW.Id = '{id}' BEGIN SELECT RAISE(FAIL, 'Injected save failure'); END");
        try
        {
            await Assert.ThrowsAsync<IOException>(() => app.SelectConversationModelAsync(context,
                CliModelSelection.Resolve(config, "preferred", null, null, strict: true)));
        }
        finally { ConfigDatabase.Instance.Execute($"DROP TRIGGER {trigger}"); }
        Assert.Equal("other", config.Llm.Provider);
        Assert.Equal("other-model", config.Llm.Model);
    }

    [Fact]
    public async Task Real_TUI_adapter_sends_provider_output_limit_for_chat_and_compaction()
    {
        var config = Config();
        config.Providers["preferred"].ReasoningEffortLevels = null;
        config.Providers["preferred"].MaxContextTokens = 1000;
        await using var app = new CliApplication(config);
        app.ApplyConversationModelAndEffort(null, null);
        var provider = new RecordingProvider();
        var context = new ToolContext { Messages = [new Message { Role = "system", Content = "System" }] };
        for (var i = 0; i < 24; i++) context.Messages.Add(new Message { Role = i % 2 == 0 ? "user" : "assistant", Content = new string('x', 1000) });
        context.Messages.Add(new Message { Role = "user", Content = "Please answer." });
        await app.ProcessConversationTurnAsync(_shell.Chat, provider, new ToolRegistry(), context);
        Assert.Contains(provider.Requests, request => request.Summary);
        Assert.Contains(provider.Requests, request => !request.Summary);
        Assert.All(provider.Requests, request =>
        {
            Assert.Equal("preferred-model", request.Model);
            Assert.Equal(123, request.Tokens);
        });
        Assert.Equal(8192, config.Llm.MaxTokens); // provider cap does not overwrite global config
    }

    [Fact]
    public void Effort_cycle_uses_provider_vocabulary_and_no_enabled_model_is_an_actionable_error()
    {
        var config = Config();
        var ladder = ReasoningEffortSettings.LevelsFor(config.Providers["preferred"]);
        Assert.Equal("max", ReasoningEffortSettings.Next("high", ladder));
        Assert.Equal("none", ReasoningEffortSettings.Next("max", ladder));
        foreach (var provider in config.Providers.Values) provider.Enabled = false;
        var error = Assert.Throws<InvalidOperationException>(() => CliModelSelection.Resolve(config, null, null, null));
        Assert.Contains("Providers page", error.Message);
    }

    [Fact]
    public async Task SameChatRefreshPreservesAutomationAndCompactionChoices()
    {
        var config = Config();
        config.Providers["preferred"].Type = "openai-compatible";
        config.Providers["preferred"].BaseUrl = "http://127.0.0.1:1/v1";
        var folder = Directory.CreateDirectory(Path.Combine(CliTestEnvironment.HomeDirectory, "calendar-policy-" + Guid.NewGuid().ToString("N"))).FullName;
        var workspace = new CliWorkspaceService();
        var chat = await workspace.CreateChatAsync(workspace.AddProject(folder).Id, "Scheduled refresh choices");
        var activation = await CliLocalConversationActivation.PrepareAsync(ConfigDatabase.Instance, chat);
        await using var app = new CliApplication(config);
        _shell.Chat.SetAutomationEnabled(true);
        _shell.Chat.SetCompressionMode(ConversationCompressionMode.Shorthand);
        var mode = typeof(CliApplication).GetField("_compressionMode", BindingFlags.Instance | BindingFlags.NonPublic)!;
        mode.SetValue(app, ConversationCompressionMode.Shorthand);
        var refresh = typeof(CliApplication).GetMethod("ActivateLocalChatAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await (Task<IAIProvider>)refresh.Invoke(app, [_shell.Chat, new ToolContext(), activation, chat, true])!;
        Assert.True(_shell.Chat.AutomationEnabled);
        Assert.Equal(ConversationCompressionMode.Shorthand, mode.GetValue(app));
    }

    [Theory]
    [InlineData("model", false)]
    [InlineData("model", true)]
    [InlineData("permission", false)]
    [InlineData("permission", true)]
    [InlineData("save", false)]
    [InlineData("save", true)]
    public async Task MutationAfterOwnedScheduledWritePreservesHistoryAndRejectsLaterExternalWrites(string mutation, bool externalWrite)
    {
        var config = Config();
        foreach (var key in new[] { "preferred", "other" })
        { config.Providers[key].Type = "openai-compatible"; config.Providers[key].BaseUrl = "http://127.0.0.1:1/v1"; }
        var folder = Directory.CreateDirectory(Path.Combine(CliTestEnvironment.HomeDirectory, "scheduled-model-" + Guid.NewGuid().ToString("N"))).FullName;
        var workspace = new CliWorkspaceService();
        var chat = await workspace.CreateChatAsync(workspace.AddProject(folder).Id, "Scheduled model change");
        await using var app = new CliApplication(config);
        var context = new ToolContext();
        var provider = await app.SwitchToSavedChatAsync(_shell.Chat, context, chat.StateId);
        app.ConfigurePermissionPersistence(_shell.Chat, context);
        app.ConfigureWorkspacePages(_shell, context, () => provider, selected => provider = selected);
        var canonical = new ConversationPersistenceService(chat.StateId, chat.ProjectId);
        var scheduled = (await canonical.LoadStateAsync())!;
        scheduled.Messages.Add(new Message { Id = "owned-scheduled-result", Role = "assistant", Content = "Background result" });
        Assert.True(await canonical.SaveStateAsync(scheduled));
        var tracker = (CliCalendarConversationRefresh)typeof(CliApplication).GetField("_calendarRefresh", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(app)!;
        tracker.Started("task", chat.StateId, "owned-run");
        tracker.Finished("task", chat.StateId, "owned-run", scheduled.Revision, true);
        if (externalWrite)
        {
            scheduled.Messages.Add(new Message { Id = "external-result", Role = "user", Content = "Written by another host" });
            Assert.True(await canonical.SaveStateAsync(scheduled));
        }
        var revision = scheduled.Revision;
        var originalProvider = provider;
        async Task Mutate()
        {
            if (mutation == "model")
                provider = await app.SelectConversationModelAsync(context, CliModelSelection.Resolve(config, "other", null, null, strict: true));
            else if (mutation == "permission")
            {
                _shell.Chat.HandleShellCommand(ShellCommand.TogglePermissionMode);
                await _shell.Chat.PermissionModeSaveCompletion.WaitAsync(TimeSpan.FromSeconds(5));
            }
            else
                await (Task)typeof(CliApplication).GetMethod("SaveConversationStateAsync", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(app, [context])!;
        }
        if (externalWrite && mutation != "permission") await Assert.ThrowsAsync<IOException>(Mutate);
        else await Mutate(); // Permission failures are presented in the chat instead of escaping the UI handler.

        var saved = (await canonical.LoadStateAsync())!;
        Assert.Equal(!externalWrite && mutation == "model" ? "other" : "preferred", config.Llm.Provider);
        if (!externalWrite && mutation == "model")
        {
            Assert.Equal("other", saved.SelectedProviderKey);
            Assert.Equal("other-model", saved.SelectedModelId);
        }
        Assert.Equal(!externalWrite && mutation == "permission", saved.FullPermissionMode);
        Assert.Equal(saved.FullPermissionMode, _shell.Chat.FullPermissionMode);
        if (externalWrite)
        {
            Assert.Equal(revision, saved.Revision);
            Assert.Contains(saved.Messages, message => message.Id == "external-result");
            Assert.Same(originalProvider, provider);
            Assert.DoesNotContain(context.Messages, message => message.Id == "owned-scheduled-result");
        }
        else
        {
            Assert.True(saved.Revision > revision);
            Assert.Contains(context.Messages, message => message.Id == "owned-scheduled-result");
            Assert.NotSame(originalProvider, provider);
        }
        Assert.Contains(saved.Messages, message => message.Id == "owned-scheduled-result");
        Assert.Equal(folder, saved.Directory);
        Assert.Equal("preferred", config.DefaultProvider);
    }

    private static AppConfig Config() => new()
    {
        DefaultProvider = "preferred", Llm = new LlmConfig { Provider = "other", Model = "stale-model", MaxTokens = 8192 },
        Providers = new()
        {
            ["preferred"] = new ProviderConfig { Type = "mock", DefaultModel = "preferred-model", MaxOutputTokens = 123, ReasoningEffortLevels = ["none", "high", "max"] },
            ["other"] = new ProviderConfig { Type = "mock", DefaultModel = "other-model", MaxOutputTokens = 321 },
            ["disabled"] = new ProviderConfig { Type = "mock", DefaultModel = "disabled-model", Enabled = false }
        }
    };

    private sealed class RecordingProvider : IAIProvider
    {
        public List<(string Model, int? Tokens, bool Summary)> Requests { get; } = [];
        public string Id => "recording";
        public Task<AIResponse> GenerateResponseAsync(List<Message> messages, Dictionary<string, JsonSchema> tools, string model,
            double? temperature = null, int? maxTokens = null, CancellationToken cancellationToken = default,
            Action<string>? textDeltaCallback = null, RawStreamRecorder? rawStreamRecorder = null)
        {
            Requests.Add((model, maxTokens, messages[0].Content.Contains("compress older")));
            return Task.FromResult(new AIResponse { Text = "A concise factual answer." });
        }
    }
}
