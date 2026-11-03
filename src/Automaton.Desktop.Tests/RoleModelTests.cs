using System.Text.Json;
using Automaton.AI.Interfaces;
using Automaton.AI.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Streaming;
using Xunit;

namespace Automaton.Desktop.Tests;

/// <summary>
/// A role can run on its own provider - a cloud critic over a chat that runs on a local model -
/// and when that provider is unavailable the role is skipped, never run on the chat's model.
/// </summary>
public sealed class RoleModelTests
{
    private sealed class RecordingProvider(string id, string reply) : IAIProvider
    {
        public string Id => id;

        public List<string> ModelsAsked { get; } = new();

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
            ModelsAsked.Add(model);
            return Task.FromResult(new AIResponse { Text = reply, FinishReason = "stop" });
        }
    }

    private sealed class RecordingFactory : IProviderFactory
    {
        public Dictionary<string, RecordingProvider> Created { get; } = new(StringComparer.OrdinalIgnoreCase);

        public IAIProvider CreateProvider(string providerId, ProviderConfig config)
        {
            var provider = new RecordingProvider(providerId, $"feedback from {providerId}");
            Created[providerId] = provider;
            return provider;
        }
    }

    private static AppConfig Config(AgentConfig critic) => new()
    {
        DefaultProvider = "local",
        Providers = new Dictionary<string, ProviderConfig>(StringComparer.OrdinalIgnoreCase)
        {
            ["local"] = new() { Enabled = true, DefaultModel = "qwen-local" },
            ["deepseek"] = new() { Enabled = true, DefaultModel = "deepseek-v4-flash" },
            ["offline"] = new() { Enabled = false, DefaultModel = "never" }
        },
        Agents = new Dictionary<string, AgentConfig> { ["critic"] = critic }
    };

    private static AgentConfig Critic(string? provider, string? model = null) => new()
    {
        Name = "Code Critic",
        SystemPrompt = "You are a harsh code critic.",
        InvokeWhen = AgentInvocationMode.AfterEachTurn,
        Provider = provider,
        Model = model
    };

    private static async Task<(List<RoleResponse> Responses, RecordingProvider Chat, RecordingFactory Factory, List<string> Failures)> Run(AgentConfig critic)
    {
        var config = Config(critic);
        var chat = new RecordingProvider("local", "feedback from the chat's model");
        var factory = new RecordingFactory();
        var failures = new List<string>();
        var responses = await RoleExecutionService.RunRolesAsync(
            config,
            chat,
            "qwen-local",
            maxTokens: 4096,
            conversationMessages: [new Message { Role = "assistant", Content = "I changed the parser." }],
            workingDirectory: null,
            projectPath: null,
            latestUserMessage: "fix the parser",
            isAutomationTurn: false,
            onRoleFailed: (_, error) => failures.Add(error),
            CancellationToken.None,
            resolveRoleModel: RoleExecutionService.CreateRoleModelResolver(config, factory, 4096));
        return (responses, chat, factory, failures);
    }

    [Fact]
    public async Task ARoleWithItsOwnProviderRunsThereAndSaysSo()
    {
        var (responses, chat, factory, failures) = await Run(Critic("deepseek"));

        Assert.Empty(chat.ModelsAsked);
        Assert.Equal(["deepseek-v4-flash"], factory.Created["deepseek"].ModelsAsked);
        var response = Assert.Single(responses);
        Assert.Equal("feedback from deepseek", response.Text);
        Assert.Equal("Code Critic (deepseek: deepseek-v4-flash)", response.RoleName);
        Assert.Empty(failures);
    }

    [Fact]
    public async Task ARoleCanNameTheModelOnItsProvider()
    {
        var (_, _, factory, _) = await Run(Critic("deepseek", "deepseek-v4-pro"));

        Assert.Equal(["deepseek-v4-pro"], factory.Created["deepseek"].ModelsAsked);
    }

    [Fact]
    public async Task ARoleWithoutAProviderStillRunsOnTheChatsModel()
    {
        var (responses, chat, factory, _) = await Run(Critic(provider: null, model: "ignored-without-a-provider"));

        Assert.Equal(["qwen-local"], chat.ModelsAsked);
        Assert.Empty(factory.Created);
        Assert.Equal("Code Critic", Assert.Single(responses).RoleName);
    }

    [Theory]
    [InlineData("offline", "disabled")]
    [InlineData("nowhere", "does not exist")]
    public async Task AnUnavailableProviderSkipsTheRoleInsteadOfFallingBack(string provider, string why)
    {
        var (responses, chat, factory, failures) = await Run(Critic(provider));

        Assert.Empty(responses);
        Assert.Empty(chat.ModelsAsked);
        Assert.Empty(factory.Created);
        var failure = Assert.Single(failures);
        Assert.Contains(why, failure);
        Assert.Contains("skipped rather than run on the chat's model", failure);
    }

    [Fact]
    public void EachRolesProviderIsBuiltOnceAcrossRounds()
    {
        var critic = Critic("deepseek");
        var factory = new RecordingFactory();
        var resolve = RoleExecutionService.CreateRoleModelResolver(Config(critic), factory, 4096);

        var first = resolve("critic", critic);
        var second = resolve("critic", critic);

        Assert.Same(first.Model!.Provider, second.Model!.Provider);
        Assert.Single(factory.Created);
    }
}
