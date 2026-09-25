using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Automaton.AI.Interfaces;
using Automaton.AI.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Streaming;
using Xunit;

namespace Automaton.Core.Tests;

/// <summary>
/// A scheduled run that needs permission must stop and say so. On 25 Sep 2026 the shell and
/// webfetch tools caught the scheduler's "needs permission" signal, the model read it as a failed
/// tool call and carried on, and the run was recorded as Succeeded with its schedule advanced.
/// </summary>
public sealed class TurnHaltTests
{
    private static ToolContext Chat(Func<PermissionRequest, Task> askPermission) => new()
    {
        SessionId = "chat",
        Messages = new List<Message>
        {
            new() { Id = "s", Role = "system", Content = "You are Automaton." },
            new() { Id = "u", Role = "user", Content = "Run the scheduled sweep." }
        },
        AskPermissionCallback = askPermission
    };

    private static ConversationTurnProcessor Processor(TwoCallsThenWords provider, params ITool[] tools) =>
        new(provider, new Tools(tools), new LlmConfig { Model = "scripted", MaxTokens = 4096 }, new AppConfig());

    [Fact]
    public async Task AHaltSwallowedByTheTool_StillStopsTheTurn_AndEveryCallIsAnswered()
    {
        var provider = new TwoCallsThenWords("swallowing");
        var chat = Chat(_ => throw new CalendarNeedsInputException("This run needs permission. Open its chat to continue."));

        var halted = await Assert.ThrowsAsync<CalendarNeedsInputException>(() => Processor(provider, new SwallowingTool()).ProcessAsync(chat));

        Assert.Contains("needs permission", halted.Message);
        Assert.Equal(1, provider.Requests);

        // Both calls of the assistant's message have a result, so the next request is valid.
        var assistantIndex = chat.Messages.FindIndex(message => message.Role == "assistant");
        var results = chat.Messages.Skip(assistantIndex + 1).ToList();
        Assert.Equal(2, results.Count);
        Assert.All(results, message => Assert.Equal("tool", message.Role));
        Assert.StartsWith("Not run: the turn stopped for the human", results[1].Content);
    }

    [Fact]
    public async Task AHaltTheToolLetsThrough_StopsTheTurnTheSameWay()
    {
        var provider = new TwoCallsThenWords("passing");
        var chat = Chat(_ => throw new CalendarNeedsInputException("This run needs permission."));

        await Assert.ThrowsAsync<CalendarNeedsInputException>(() => Processor(provider, new PassingTool()).ProcessAsync(chat));

        Assert.Equal(1, provider.Requests);
        Assert.Equal(2, chat.Messages.Count(message => message.Role == "tool"));
    }

    [Fact]
    public async Task AnOrdinaryRefusal_IsStillJustAFailedToolCall()
    {
        var provider = new TwoCallsThenWords("passing");
        var chat = Chat(_ => throw new UnauthorizedAccessException("Permission denied."));

        await Processor(provider, new PassingTool()).ProcessAsync(chat);

        Assert.Equal(2, provider.Requests);
        Assert.Equal("Understood.", chat.Messages.Last().Content);
    }

    [Fact]
    public async Task TheCallersCallbacksAreGivenBack()
    {
        Func<PermissionRequest, Task> original = _ => Task.CompletedTask;
        var chat = Chat(original);

        await Processor(new TwoCallsThenWords("passing"), new PassingTool()).ProcessAsync(chat);

        Assert.Same(original, chat.AskPermissionCallback);
    }

    [Fact]
    public void BothStopSignalsAreHalts()
    {
        Assert.IsAssignableFrom<ConversationTurnHaltException>(new CalendarNeedsInputException("x"));
        Assert.IsAssignableFrom<ConversationTurnHaltException>(new DirectorWorkerBlockedException("goal", "question"));
    }

    /// <summary>Asks permission and hides whatever went wrong, as a tool that rewraps errors does.</summary>
    private sealed class SwallowingTool : ITool
    {
        public string Id => "swallowing";
        public string Description => "Needs permission; hides failures.";
        public JsonSchema Parameters { get; } = new();

        public async Task<ToolResult> ExecuteAsync(string args, ToolContext context)
        {
            try
            {
                await context.AskPermissionCallback!(new PermissionRequest { Permission = "shell" });
                return new ToolResult { Title = Id, Output = "ran" };
            }
            catch (Exception ex)
            {
                return new ToolResult { Title = Id, Output = $"Error: {ex.Message}" };
            }
        }
    }

    /// <summary>Asks permission and lets any failure through.</summary>
    private sealed class PassingTool : ITool
    {
        public string Id => "passing";
        public string Description => "Needs permission.";
        public JsonSchema Parameters { get; } = new();

        public async Task<ToolResult> ExecuteAsync(string args, ToolContext context)
        {
            await context.AskPermissionCallback!(new PermissionRequest { Permission = "shell" });
            return new ToolResult { Title = Id, Output = "ran" };
        }
    }

    /// <summary>Two calls to one tool in a single message, then a plain answer.</summary>
    private sealed class TwoCallsThenWords : IAIProvider
    {
        private readonly string _tool;

        public TwoCallsThenWords(string tool)
        {
            _tool = tool;
        }

        public string Id => "scripted";
        public int Requests { get; private set; }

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
            Requests++;
            if (Requests > 1)
            {
                return Task.FromResult(new AIResponse { Text = "Understood.", FinishReason = "stop" });
            }

            return Task.FromResult(new AIResponse
            {
                FinishReason = "tool_calls",
                ToolCalls = new List<ToolCallRequest>
                {
                    new() { Id = "call-1", Tool = _tool, Arguments = "{}" },
                    new() { Id = "call-2", Tool = _tool, Arguments = "{}" }
                }
            });
        }
    }

    private sealed class Tools : IToolRegistry
    {
        private readonly Dictionary<string, ITool> _tools;

        public Tools(IEnumerable<ITool> tools)
        {
            _tools = tools.ToDictionary(tool => tool.Id, StringComparer.OrdinalIgnoreCase);
        }

        public Task RegisterAsync(ITool tool)
        {
            _tools[tool.Id] = tool;
            return Task.CompletedTask;
        }

        public Task<bool> UnregisterAsync(string toolId) => Task.FromResult(_tools.Remove(toolId));

        public Task<ITool?> GetToolAsync(string toolId) => Task.FromResult(_tools.TryGetValue(toolId, out var tool) ? tool : null);

        public Task<List<string>> GetToolIdsAsync() => Task.FromResult(_tools.Keys.ToList());

        public Task<List<ToolDefinition>> GetToolDefinitionsAsync(AgentModel model, AgentInfo? agent = null) =>
            Task.FromResult(_tools.Values.Select(tool => new ToolDefinition { Id = tool.Id, Description = tool.Description, Parameters = tool.Parameters }).ToList());
    }
}
