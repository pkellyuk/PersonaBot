using Automaton.AI.Interfaces;
using Automaton.AI.Services;
using Automaton.Cli.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Streaming;
using Xunit;

namespace Automaton.Cli.Tests;

[Collection("Tui")]
public sealed class HostedPermissionPolicyTests
{
    [Theory]
    [InlineData("none", false, false, false)]
    [InlineData("none", true, true, false)]
    [InlineData("ask", false, false, false)]
    [InlineData("ask", true, false, false)]
    [InlineData("all", false, true, false)]
    [InlineData("all", true, true, false)]
    [InlineData("none", false, false, true)]
    [InlineData("none", true, true, true)]
    [InlineData("ask", false, false, true)]
    [InlineData("ask", true, false, true)]
    [InlineData("all", false, true, true)]
    [InlineData("all", true, true, true)]
    public async Task Cli_hosted_conversation_applies_the_same_override_before_tool_effects(string policy, bool full, bool allowed, bool cancellable)
    {
        var fixture = await Fixture.Create(full, policy);
        if (cancellable)
            await fixture.Service.SendMessageWithCancellableInteractionsAsync(fixture.Id, "Permission fixture", fixture.Folder, "Run the fixture tool",
                new((_, token) => { token.ThrowIfCancellationRequested(); fixture.Asked++; throw new UnauthorizedAccessException("Denied by fixture user"); },
                    (_, _) => Task.FromResult(QuestionResponse.Unanswered())));
        else await fixture.Service.SendMessageWithStreamingAsync(fixture.Id, "Permission fixture", fixture.Folder, "Run the fixture tool");
        Assert.Equal(allowed ? 1 : 0, fixture.Tool.Effects); Assert.Equal(allowed ? 0 : 1, fixture.Asked);
    }

    [Fact]
    public async Task Hosted_policy_is_read_again_between_requests_including_scheduled_runs()
    {
        var fixture = await Fixture.Create(true, "all");
        await fixture.Service.SendMessageWithStreamingAsync(fixture.Id, "Fixture", fixture.Folder, "First", calendarTaskId: "fixture-calendar");
        Assert.Equal(1, fixture.Tool.Effects); Assert.Equal(0, fixture.Asked);
        fixture.Config.Stored.PermissionOverride = "ask";
        await fixture.Service.SendMessageWithStreamingAsync(fixture.Id, "Fixture", fixture.Folder, "Second", calendarTaskId: "fixture-calendar");
        Assert.Equal(1, fixture.Tool.Effects); Assert.Equal(1, fixture.Asked);
    }

    private sealed class Fixture
    {
        internal readonly string Id = "hosted-permission-" + Guid.NewGuid().ToString("N");
        internal readonly string Folder = Directory.CreateDirectory(Path.Combine(CliTestEnvironment.HomeDirectory, "hosted-permission-" + Guid.NewGuid().ToString("N"))).FullName;
        internal readonly PermissionTool Tool = new();
        internal ConfigProbe Config = null!;
        internal RemoteConversationService Service = null!;
        internal int Asked;
        internal static async Task<Fixture> Create(bool full, string policy)
        {
            var fixture = new Fixture();
            var config = new AppConfig { DefaultProvider = "fixture", PermissionOverride = policy,
                Llm = new() { Provider = "fixture", Model = "fixture-model", ContextLimitTokens = 32768 },
                Providers = new() { ["fixture"] = new() { Type = "mock", DefaultModel = "fixture-model" } } };
            fixture.Config = new ConfigProbe(config);
            var persistence = new CliConversationPersistence(fixture.Id); await persistence.LoadStateAsync();
            await persistence.SaveStateAsync(new ConversationState { SessionId = fixture.Id, Directory = fixture.Folder, Worktree = fixture.Folder,
                FullPermissionMode = full, SelectedProviderKey = "fixture", SelectedModelId = "fixture-model" });
            var provider = new Provider(); var registry = new ToolRegistry(); await registry.RegisterAsync(fixture.Tool);
            fixture.Service = new RemoteConversationService(new ConversationTurnProcessor(provider, registry, config.Llm, config),
                new() { ContextLimitTokens = 32768 }, new Factory(provider), config, config.Llm,
                maxToolRoundTripsPerUserMessage: 4, maxRoundTripBudgetRefills: 0, enforceToolUseGrounding: false, configService: fixture.Config);
            fixture.Service.AskPermissionCallback = _ => { fixture.Asked++; throw new UnauthorizedAccessException("Denied by fixture user"); };
            return fixture;
        }
    }

    private sealed class PermissionTool : ITool
    {
        internal int Effects;
        public string Id => "permission_fixture";
        public string Description => "Deterministic permission check";
        public JsonSchema Parameters => new();
        public async Task<ToolResult> ExecuteAsync(string args, ToolContext context)
        {
            var request = new PermissionRequest { Permission = "fixture" };
            if (context.AskPermissionWithCancellationCallback != null) await context.AskPermissionWithCancellationCallback(request, context.CancellationToken);
            else await context.AskPermissionCallback!(request);
            Effects++; return new() { Output = "Fixture effect completed" };
        }
    }

    private sealed class Provider : IAIProvider
    {
        private int _calls;
        public string Id => "permission-fixture";
        public Task<AIResponse> GenerateResponseAsync(List<Message> messages, Dictionary<string, JsonSchema> tools, string model,
            double? temperature = null, int? maxTokens = null, CancellationToken cancellationToken = default,
            Action<string>? textDeltaCallback = null, RawStreamRecorder? rawStreamRecorder = null)
            => Task.FromResult(++_calls % 2 == 1 ? new AIResponse { ToolCalls = [new ToolCallRequest { Id = Guid.NewGuid().ToString(), Tool = "permission_fixture", Arguments = "{}" }] }
                : new AIResponse { Text = "Fixture finished." });
    }

    private sealed class Factory(IAIProvider provider) : IProviderFactory
    { public IAIProvider CreateProvider(string providerId, ProviderConfig config) => provider; }

    private sealed class ConfigProbe(AppConfig config) : IConfigService
    {
        internal readonly AppConfig Stored = CliConfigurationEdit.Clone(config);
        public AppConfig LoadConfig(string? directory = null) => CliConfigurationEdit.Clone(Stored);
        public AppConfig LoadOrCreateConfig(string? directory = null) => LoadConfig(directory);
        public void SaveConfig(AppConfig updated, string? directory = null) => throw new NotSupportedException();
        public string GetConfigPath() => "fixture";
        public string GetCachedConfigPath() => "fixture";
    }
}
