using Automaton.AI.Interfaces;
using Automaton.AI.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Services.Guests;
using Automaton.Core.Services.RequestContext;
using Automaton.Core.Streaming;
using Xunit;

namespace Automaton.Desktop.Tests;

/// <summary>
/// A guest's turn through the real runner and turn processor, with a scripted model: no tool
/// is offered or run whatever the permission settings, the message is saved with the guest's
/// tag, and the model is told on that request - and only that request - who is talking.
/// </summary>
public sealed class GuestTurnTests
{
    [Fact]
    public async Task A_guest_turn_offers_no_tools_and_runs_none_even_with_everything_allowed()
    {
        var fixture = await Fixture.CreateAsync(fullPermission: true, permissionOverride: "all");

        await fixture.Service.SendGuestMessageAsync(fixture.StateId, "Chat", fixture.Folder, new GuestTurn("inv-1", "Alice"), "Please delete my files");

        Assert.Equal(0, fixture.Tool.Effects);
        Assert.NotEmpty(fixture.Model.ToolCounts);
        Assert.All(fixture.Model.ToolCounts, count => Assert.Equal(0, count));
        Assert.Equal(0, fixture.PermissionAsks);
    }

    [Fact]
    public async Task The_guest_message_is_saved_with_its_tag_and_the_model_is_told_who_is_talking()
    {
        var fixture = await Fixture.CreateAsync(fullPermission: false, permissionOverride: "ask");

        await fixture.Service.SendGuestMessageAsync(fixture.StateId, "Chat", fixture.Folder, new GuestTurn("inv-1", "Alice"), "Hello!");

        var sent = fixture.Model.LastUserMessages.First();
        Assert.StartsWith("[Guest Alice] Hello!", sent);
        Assert.Contains("[Guest turn]", sent);
        Assert.Contains("from Alice, a guest", sent);

        var saved = await new ConversationPersistenceService(fixture.StateId).LoadStateAsync();
        var user = saved!.Messages.Last(message => message.Role == "user");
        Assert.Equal("[Guest Alice] Hello!", user.Content);
        Assert.DoesNotContain(saved.Messages, message => message.Content?.Contains("[Guest turn]", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task The_owners_next_turn_has_its_tools_back_and_is_marked_as_the_owner()
    {
        var fixture = await Fixture.CreateAsync(fullPermission: true, permissionOverride: "all");
        await fixture.Service.SendGuestMessageAsync(fixture.StateId, "Chat", fixture.Folder, new GuestTurn("inv-1", "Alice"), "Hello!");
        fixture.Model.Reset();

        await fixture.Service.SendMessageWithStreamingAsync(fixture.StateId, "Chat", fixture.Folder, "Owner here, run the tool");

        Assert.Equal(1, fixture.Tool.Effects);
        Assert.True(fixture.Model.ToolCounts.First() > 0);
        Assert.Contains(GuestContextProvider.OwnerTurnNote, fixture.Model.LastUserMessages.First());
        Assert.DoesNotContain("[Guest turn]", fixture.Model.LastUserMessages.First());
    }

    [Fact]
    public void The_hidden_role_continuation_matches_the_one_the_roles_write()
    {
        Assert.StartsWith(GuestTranscript.RoleContinuationOpening, RoleExecutionService.ContinuationPrompt, StringComparison.Ordinal);
    }

    private sealed class Fixture
    {
        public string StateId { get; } = "guest-turn-" + Guid.NewGuid().ToString("N");

        public string Folder { get; } = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "automaton-guest-turn", Guid.NewGuid().ToString("N"))).FullName;

        public SpyTool Tool { get; } = new();

        public ScriptedModel Model { get; } = new();

        public RemoteConversationService Service { get; private set; } = null!;

        public int PermissionAsks { get; set; }

        public static async Task<Fixture> CreateAsync(bool fullPermission, string permissionOverride)
        {
            var fixture = new Fixture();
            var config = new AppConfig
            {
                DefaultProvider = "fixture",
                PermissionOverride = permissionOverride,
                Llm = new() { Provider = "fixture", Model = "fixture-model", ContextLimitTokens = 32768 },
                Providers = new() { ["fixture"] = new() { Type = "mock", DefaultModel = "fixture-model" } },
            };

            await new ConversationPersistenceService(fixture.StateId).SaveStateAsync(new ConversationState
            {
                SessionId = fixture.StateId,
                Directory = fixture.Folder,
                Worktree = fixture.Folder,
                FullPermissionMode = fullPermission,
                SelectedProviderKey = "fixture",
                SelectedModelId = "fixture-model",
                Messages = [new Message { Id = Guid.NewGuid().ToString(), Role = "system", Content = "You are a test assistant." }],
            });

            var registry = new ToolRegistry();
            await registry.RegisterAsync(fixture.Tool);
            fixture.Service = new RemoteConversationService(
                new ConversationTurnProcessor(fixture.Model, registry, config.Llm, config),
                new() { ContextLimitTokens = 32768 },
                new Factory(fixture.Model),
                config,
                config.Llm,
                maxToolRoundTripsPerUserMessage: 4,
                maxRoundTripBudgetRefills: 0,
                enforceToolUseGrounding: false,
                configService: new FixedConfig(config));
            fixture.Service.AskPermissionCallback = _ =>
            {
                fixture.PermissionAsks++;
                throw new UnauthorizedAccessException("Denied by fixture");
            };
            return fixture;
        }
    }

    /// <summary>A tool that counts the times it actually ran.</summary>
    private sealed class SpyTool : ITool
    {
        public int Effects { get; private set; }

        public string Id => "spy_tool";

        public string Description => "Counts its runs";

        public JsonSchema Parameters => new();

        public Task<ToolResult> ExecuteAsync(string args, ToolContext context)
        {
            Effects++;
            return Task.FromResult(new ToolResult { Output = "ran" });
        }
    }

    /// <summary>Calls the tool on every odd request and answers in words on every even one, recording what it was offered.</summary>
    private sealed class ScriptedModel : IAIProvider
    {
        private int _calls;

        public List<int> ToolCounts { get; } = new();

        public List<string> LastUserMessages { get; } = new();

        public string Id => "guest-turn-fixture";

        public void Reset()
        {
            _calls = 0;
            ToolCounts.Clear();
            LastUserMessages.Clear();
        }

        public Task<AIResponse> GenerateResponseAsync(List<Message> messages, Dictionary<string, JsonSchema> tools, string model,
            double? temperature = null, int? maxTokens = null, CancellationToken cancellationToken = default,
            Action<string>? textDeltaCallback = null, RawStreamRecorder? rawStreamRecorder = null)
        {
            ToolCounts.Add(tools.Count);
            LastUserMessages.Add(messages.Last(message => message.Role == "user").Content);
            return Task.FromResult(++_calls % 2 == 1
                ? new AIResponse { ToolCalls = [new ToolCallRequest { Id = Guid.NewGuid().ToString(), Tool = "spy_tool", Arguments = "{}" }] }
                : new AIResponse { Text = "Hello from the assistant." });
        }
    }

    private sealed class Factory(IAIProvider provider) : IProviderFactory
    {
        public IAIProvider CreateProvider(string providerId, ProviderConfig config) => provider;
    }

    private sealed class FixedConfig(AppConfig config) : IConfigService
    {
        public AppConfig LoadConfig(string? directory = null) => config;

        public AppConfig LoadOrCreateConfig(string? directory = null) => config;

        public void SaveConfig(AppConfig updated, string? directory = null) => throw new NotSupportedException();

        public string GetConfigPath() => "fixture";

        public string GetCachedConfigPath() => "fixture";
    }
}
