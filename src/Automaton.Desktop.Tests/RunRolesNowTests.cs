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
/// "Run roles now", through the real conversation host: the role runs on the chat as it stands
/// (even set to Manual only, even with Use Roles off), no user message is added, and the
/// assistant answers the feedback.
/// </summary>
public sealed class RunRolesNowTests
{
    private const string CriticPrompt = "You are a harsh code critic.";

    /// <summary>One scripted model for the chat and the role, told apart by the role's system prompt.</summary>
    private sealed class ScriptedModel : IAIProvider
    {
        public string Id => "scripted";

        public int RoleCalls { get; private set; }

        public int WorkerCalls { get; private set; }

        public Task<AIResponse> GenerateResponseAsync(
            List<Message> messages,
            Dictionary<string, JsonSchema> tools,
            string model,
            double? temperature = null,
            int? maxTokens = null,
            CancellationToken cancellationToken = default,
            Action<string>? textDeltaCallback = null,
            RawStreamRecorder? rawStreamRecorder = null)
        {
            if (messages.FirstOrDefault()?.Content?.Contains(CriticPrompt, StringComparison.Ordinal) == true)
            {
                RoleCalls++;
                return Task.FromResult(new AIResponse
                {
                    Text = RoleCalls == 1 ? "The variable is still called x. Rename it." : "NO_ACTION",
                    FinishReason = "stop"
                });
            }

            WorkerCalls++;
            return Task.FromResult(new AIResponse { Text = "Understood.", FinishReason = "stop" });
        }
    }

    private sealed class Factory(IAIProvider provider) : IProviderFactory
    {
        public IAIProvider CreateProvider(string providerId, ProviderConfig config) => provider;
    }

    private static (RemoteConversationService Service, ScriptedModel Model) NewHost(string invokeWhen)
    {
        var model = new ScriptedModel();
        var appConfig = new AppConfig
        {
            DefaultProvider = "local",
            Providers = new Dictionary<string, ProviderConfig>(StringComparer.OrdinalIgnoreCase)
            {
                ["local"] = new() { Enabled = true, DefaultModel = "local-model" }
            },
            Agents = new Dictionary<string, AgentConfig>
            {
                ["critic"] = new() { Name = "Code Critic", SystemPrompt = CriticPrompt, InvokeWhen = invokeWhen }
            }
        };
        var llmConfig = new LlmConfig { Provider = "local", Model = "local-model", MaxTokens = 2048 };
        var processor = new ConversationTurnProcessor(model, new ToolRegistry(), llmConfig, appConfig);
        var service = new RemoteConversationService(
            processor,
            new ConversationCompressionSettings { ContextLimitTokens = 100000 },
            new Factory(model),
            appConfig,
            llmConfig,
            enforceToolUseGrounding: false);
        return (service, model);
    }

    private static async Task<string> SeedChat(bool useRoles)
    {
        var stateId = $"run-roles-{Guid.NewGuid():N}";
        var state = new ConversationState
        {
            SessionId = Guid.NewGuid().ToString(),
            UseRolesEnabled = useRoles,
            Messages =
            [
                new Message { Id = Guid.NewGuid().ToString(), Role = "user", Content = "rename x to count" },
                new Message { Id = Guid.NewGuid().ToString(), Role = "assistant", Content = "Renamed it." }
            ]
        };
        Assert.True(await new ConversationPersistenceService(stateId).SaveStateAsync(state));
        return stateId;
    }

    [Fact]
    public async Task AManualRole_RunsOnRequest_EvenWithUseRolesOff_AndTheAssistantAnswersIt()
    {
        var (service, model) = NewHost(AgentInvocationMode.Manual);
        var stateId = await SeedChat(useRoles: false);
        var events = new List<RemoteConversationStreamEvent>();

        var transcript = await service.RunRolesNowAsync(stateId, "Test chat", Path.GetTempPath(), ["critic"], onStreamEvent: events.Add);

        Assert.Equal(2, model.RoleCalls);
        Assert.Equal(1, model.WorkerCalls);
        var contents = transcript.Messages.Select(message => message.Content).ToList();
        Assert.Contains(contents, content => content.StartsWith("[Role: Code Critic]", StringComparison.Ordinal) && content.Contains("Rename it."));
        Assert.Contains("Understood.", contents);

        // The original exchange is untouched and nothing was typed on the user's behalf except
        // the standing "act on the role feedback" prompt the roles always add.
        Assert.Equal("rename x to count", transcript.Messages[0].Content);
        Assert.Equal("Renamed it.", transcript.Messages[1].Content);
        var userMessages = transcript.Messages.Where(message => message.Role == "user").Select(message => message.Content).ToList();
        Assert.All(userMessages.Skip(1), content => Assert.Equal(RoleExecutionService.ContinuationPrompt, content));
        Assert.DoesNotContain(events, streamEvent => streamEvent.Kind == "role_failed");
    }

    [Fact]
    public async Task AskingForARoleThatDoesNotExist_SaysSo_AndRunsNothing()
    {
        var (service, model) = NewHost(AgentInvocationMode.Manual);
        var stateId = await SeedChat(useRoles: true);
        var events = new List<RemoteConversationStreamEvent>();

        await service.RunRolesNowAsync(stateId, "Test chat", Path.GetTempPath(), ["no-such-role"], onStreamEvent: events.Add);

        Assert.Equal(0, model.RoleCalls);
        Assert.Equal(0, model.WorkerCalls);
        var failure = Assert.Single(events, streamEvent => streamEvent.Kind == "role_failed");
        Assert.Contains("no enabled role", failure.ErrorMessage);
    }

    [Fact]
    public async Task AManualRole_StillDoesNotRunAfterAnOrdinaryTurn()
    {
        var (service, model) = NewHost(AgentInvocationMode.Manual);
        var stateId = await SeedChat(useRoles: true);

        await service.SendMessageWithStreamingAsync(stateId, "Test chat", Path.GetTempPath(), "thanks");

        Assert.Equal(0, model.RoleCalls);
        Assert.Equal(1, model.WorkerCalls);
    }

    [Fact]
    public void RolesAskedForByName_IgnoreTheirInvocationSetting_ButNotDisabledOrPromptless()
    {
        var config = new AppConfig
        {
            Agents = new Dictionary<string, AgentConfig>
            {
                ["manual"] = new() { SystemPrompt = "p", InvokeWhen = AgentInvocationMode.Manual },
                ["after"] = new() { SystemPrompt = "p", InvokeWhen = AgentInvocationMode.AfterEachTurn },
                ["off"] = new() { SystemPrompt = "p", Disable = true },
                ["blank"] = new() { SystemPrompt = " " }
            }
        };

        Assert.Equal(["manual", "after"], RoleExecutionService.GetRolesToRunNow(config, []).Select(role => role.Key));
        Assert.Equal(["manual"], RoleExecutionService.GetRolesToRunNow(config, ["MANUAL", "off"]).Select(role => role.Key));
    }
}
