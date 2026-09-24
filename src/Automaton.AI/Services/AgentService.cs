using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using Automaton.AI.Interfaces;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Microsoft.Extensions.Logging;

namespace Automaton.AI.Services;

using Debug = AutomatonDebug;

/// <summary>
/// Service that orchestrates the agentic loop.
/// </summary>
public class AgentService
{
    private readonly IAIProvider _aiProvider;
    private readonly IToolRegistry _toolRegistry;
    private readonly ILogger<AgentService>? _logger;
    private readonly string _model;
    private readonly double? _temperature;
    private readonly int? _maxTokens;
    private readonly ConversationCompressionSettings? _compressionSettings;

    public AgentService(
        IAIProvider aiProvider,
        IToolRegistry toolRegistry,
        string model,
        double? temperature = null,
        int? maxTokens = null,
        ConversationCompressionSettings? compressionSettings = null,
        ILogger<AgentService>? logger = null)
    {
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[AgentService.Constructor] Creating agent service for model: {model}");
        
        _aiProvider = aiProvider;
        Assertions.AssertNotNull(_aiProvider, "aiProvider");
        _toolRegistry = toolRegistry;
        _model = model;
        _temperature = temperature;
        _maxTokens = maxTokens;
        _compressionSettings = compressionSettings;
        _logger = logger;
        
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[AgentService.Constructor] Agent service created successfully");
    }

    /// <summary>
    /// Sends a UI message update if callback is registered.
    /// </summary>
    private void SendUIMessage(ToolContext context, UIMessage message)
    {
        context.UIMessageCallback?.Invoke(message);
    }

    /// <summary>
    /// Runs the agentic loop for a given goal.
    /// </summary>
    /// <param name="goal">The goal to achieve.</param>
    /// <param name="context">Initial execution context.</param>
    /// <param name="maxIterations">Maximum number of iterations before stopping.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Final context with conversation history.</returns>
    public async Task<ToolContext> RunAsync(
        string goal,
        ToolContext context,
        int maxIterations = 50,
        CancellationToken cancellationToken = default)
    {
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[AgentService.RunAsync] Starting agentic loop for goal: {goal}");
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[AgentService.RunAsync] Max iterations: {maxIterations}, Model: {_model}");

        // Send UI status update
        SendUIMessage(context, new UIMessage
        {
            Type = UIMessageType.StatusUpdate,
            Content = $"Starting agentic loop for goal: {goal}",
            Role = "system"
        });

        // Detect OS and get OS-specific guidance using shared utility
        string osGuidance = OSUtility.GetOSGuidance();
        string osPathExamples = OSUtility.GetOSPathExamples();
        string osDetails = OSUtility.GetOSDetails();

        // Add initial system message with goal
        var systemMessage = new Message
        {
            Id = Guid.NewGuid().ToString(),
            Role = "system",
            Content = $"You are an autonomous coding assistant. Your goal is: {goal}\n\n" +
                      "You can use tools to read, write, and modify files, execute shell commands, " +
                      "and ask questions. Work step by step to achieve the goal.\n\n" +
                      "When using the read tool on any non-trivial or unknown-size file, " + 
                      "prefer small chunked reads and continue with offset and limit instead of trying to load the whole file at once.\n\n" +
                      $"OS-SPECIFIC GUIDANCE:\n" +
                      $"{osGuidance}\n\n" +
                      $"PATH EXAMPLES:\n" +
                      $"{osPathExamples}\n\n" +
                      $"CURRENT OS DETAILS:\n" +
                      $"{osDetails}"
        };

        context.Messages.Add(systemMessage);
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[AgentService.RunAsync] Added system message");

        // Add user message with goal
        var userMessage = new Message
        {
            Id = Guid.NewGuid().ToString(),
            Role = "user",
            Content = $"Please help me achieve this goal: {goal}"
        };

        context.Messages.Add(userMessage);
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[AgentService.RunAsync] Added user message, starting loop");

        for (int iteration = 0; iteration < maxIterations; iteration++)
        {
            AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[AgentService.RunAsync] Agent iteration {iteration + 1}/{maxIterations}");

            // Get available tools with their schemas
            var tools = await GetToolSchemasAsync();
            AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[AgentService.RunAsync] Got {tools.Count} tool schemas");

            if (_compressionSettings != null &&
                ConversationContextCompressor.CompressIfNeeded(context, _compressionSettings, out var estimatedTokens, out var triggerTokens))
            {
                AutomatonDebug.Log(
                    AutomatonDebug.DEBUG_INFO,
                    $"[AgentService.RunAsync] Compressed context at ~{estimatedTokens} estimated tokens (threshold {triggerTokens})");
            }

            // Get AI response
            AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[AgentService.RunAsync] Calling AI provider for response");
            var response = await _aiProvider.GenerateResponseAsync(
                context.Messages,
                tools,
                _model,
                _temperature,
                _maxTokens,
                cancellationToken);
            
            AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[AgentService.RunAsync] AI response received: {response.Text?.Length ?? 0} chars, {response.ToolCalls.Count} tool calls");

            // Add assistant message with response
            var assistantMessage = new Message
            {
                Id = Guid.NewGuid().ToString(),
                Role = "assistant",
                Content = response.Text ?? string.Empty
            };

            // Add tool call parts if any
            foreach (var toolCall in response.ToolCalls)
            {
                assistantMessage.Parts.Add(new MessagePart
                {
                    Id = Guid.NewGuid().ToString(),
                    Type = "tool",
                    Tool = toolCall.Tool,
                    CallId = toolCall.Id,
                    State = new ToolCallState
                    {
                        Status = "pending",
                        Input = JsonSerializer.Deserialize<Dictionary<string, object>>(toolCall.Arguments) ?? new()
                    }
                });
            }

            context.Messages.Add(assistantMessage);

            // Send UI message for assistant response
            SendUIMessage(context, new UIMessage
            {
                Type = UIMessageType.AssistantMessage,
                Content = response.Text ?? string.Empty,
                Role = "assistant"
            });

            // If no tool calls, we're done (or AI is responding with text)
            if (response.ToolCalls.Count == 0)
            {
                AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[AgentService.RunAsync] Agent completed with final response");

                // Send UI completion message
                SendUIMessage(context, new UIMessage
                {
                    Type = UIMessageType.StatusUpdate,
                    Content = "Agent completed with final response",
                    Role = "system"
                });

                break;
            }
            else
            {
                AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[AgentService.RunAsync] Executing {response.ToolCalls.Count} tool calls");
            }

            // Execute tool calls
            foreach (var toolCall in response.ToolCalls)
            {
                AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[AgentService.RunAsync] Executing tool: {toolCall.Tool}");
                var result = await ExecuteToolCallAsync(toolCall, context, cancellationToken);
                var contextResult = ToolResultContextSanitizer.SanitizeForConversation(toolCall.Tool, result);

                // Add tool result message
                var toolMessage = new Message
                {
                    Id = Guid.NewGuid().ToString(),
                    Role = "tool",
                    Content = contextResult.Output ?? string.Empty
                };

                toolMessage.Parts.Add(new MessagePart
                {
                    Id = Guid.NewGuid().ToString(),
                    Type = "tool",
                    Tool = toolCall.Tool,
                    CallId = toolCall.Id,
                    State = new ToolCallState
                    {
                        Status = "completed",
                        Output = contextResult.Output,
                        Title = contextResult.Title
                    }
                });

                context.Messages.Add(toolMessage);

                // Images cannot ride on a tool result, so they follow as a synthetic
                // user message. See ToolImageMessages. Read from the raw result:
                // the sanitizer clones without attachments.
                var imageMessage = ToolImageMessages.Create(toolCall.Tool, toolCall.Id, result);
                if (imageMessage != null)
                {
                    context.Messages.Add(imageMessage);
                    var pruned = ToolImageMessages.Prune(context.Messages);
                    AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[AgentService.RunAsync] Tool {toolCall.Tool} returned {imageMessage.Attachments.Count} image(s); appended as a user message, pruned {pruned} older one(s)");
                }
            }

            // Images were added after each call's own result; with several calls in one
            // message that splits the results, which providers reject.
            var movedImages = ToolImageMessages.KeepToolResultsTogether(context.Messages);
            if (movedImages > 0)
            {
                AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[AgentService.RunAsync] moved {movedImages} tool image message(s) after the tool results");
            }

            // Check if goal is achieved or we should stop
            if (ShouldStop(context, goal))
            {
                AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[AgentService.RunAsync] Stopping agent loop after {iteration + 1} iterations - goal achieved");

                // Send UI completion message
                SendUIMessage(context, new UIMessage
                {
                    Type = UIMessageType.StatusUpdate,
                    Content = $"Goal achieved, stopping after {iteration + 1} iterations",
                    Role = "system"
                });

                break;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                AutomatonDebug.Log(AutomatonDebug.DEBUG_WARNING, $"[AgentService.RunAsync] Agent loop cancelled");

                // Send UI cancellation message
                SendUIMessage(context, new UIMessage
                {
                    Type = UIMessageType.StatusUpdate,
                    Content = "Agent loop cancelled",
                    Role = "system"
                });

                break;
            }
        }

        // Send final completion message
        SendUIMessage(context, new UIMessage
        {
            Type = UIMessageType.StatusUpdate,
            Content = "Agent loop finished",
            Role = "system"
        });

        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[AgentService.RunAsync] Returning context with {context.Messages.Count} messages");
        return context;
    }



    private async Task<Dictionary<string, JsonSchema>> GetToolSchemasAsync()
    {
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[AgentService.GetToolSchemasAsync] Getting tool schemas");
        
        var toolIds = await _toolRegistry.GetToolIdsAsync();
        var schemas = new Dictionary<string, JsonSchema>();

        foreach (var toolId in toolIds)
        {
            var tool = await _toolRegistry.GetToolAsync(toolId);
            if (tool != null)
            {
                var schema = tool.Parameters;
                if (string.IsNullOrEmpty(schema.Description))
                {
                    schema.Description = tool.Description;
                }
                schemas[toolId] = schema;
                AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[AgentService.GetToolSchemasAsync] Added schema for tool: {toolId}");
            }
        }

        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[AgentService.GetToolSchemasAsync] Returning {schemas.Count} schemas");
        return schemas;
    }

    private async Task<ToolResult> ExecuteToolCallAsync(
        ToolCallRequest toolCall,
        ToolContext context,
        CancellationToken cancellationToken)
    {
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[AgentService.ExecuteToolCallAsync] Executing tool: {toolCall.Tool} with call ID: {toolCall.Id}");

        // Send UI message for tool execution start
        SendUIMessage(context, new UIMessage
        {
            Type = UIMessageType.ToolMessage,
            Content = $"Executing tool: {toolCall.Tool}",
            ToolName = toolCall.Tool,
            Role = "tool"
        });

        try
        {
            var tool = await _toolRegistry.GetToolAsync(toolCall.Tool);
            if (tool == null)
            {
                AutomatonDebug.Log(AutomatonDebug.DEBUG_ERROR, $"[AgentService.ExecuteToolCallAsync] Tool not found: {toolCall.Tool}");
                throw new InvalidOperationException($"Tool not found: {toolCall.Tool}");
            }

            // Update context with current call ID
            context.CallId = toolCall.Id;
            AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[AgentService.ExecuteToolCallAsync] Found tool, executing");

            // Execute tool
            var result = await tool.ExecuteAsync(toolCall.Arguments, context);
            AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[AgentService.ExecuteToolCallAsync] Tool executed successfully: {toolCall.Tool}");

            // Send UI message for tool result
            SendUIMessage(context, new UIMessage
            {
                Type = UIMessageType.ToolResult,
                Content = result.Output ?? string.Empty,
                ToolName = toolCall.Tool,
                Role = "tool",
                IsError = false
            });

            return result;
        }
        catch (Exception ex)
        {
            AutomatonDebug.Log(AutomatonDebug.DEBUG_ERROR, $"[AgentService.ExecuteToolCallAsync] Error executing tool {toolCall.Tool}: {ex.Message}");
            AutomatonDebug.LogException("AgentService", "ExecuteToolCallAsync", ex);

            // Send UI error message
            SendUIMessage(context, new UIMessage
            {
                Type = UIMessageType.ToolResult,
                Content = $"Error: {ex.Message}",
                ToolName = toolCall.Tool,
                Role = "tool",
                IsError = true
            });

            return new ToolResult
            {
                Title = $"Error executing {toolCall.Tool}",
                Output = $"Error: {ex.Message}",
                Metadata = new Dictionary<string, object>
                {
                    ["error"] = ex.Message,
                    ["stackTrace"] = ex.StackTrace ?? string.Empty
                }
            };
        }
    }

    private bool ShouldStop(ToolContext context, string goal)
    {
        // Simple stopping condition: check last few messages for completion indicators
        var recentMessages = context.Messages.TakeLast(5).ToList();

        foreach (var msg in recentMessages)
        {
            if (msg.Role == "assistant" &&
                (msg.Content?.Contains("goal achieved", StringComparison.OrdinalIgnoreCase) == true ||
                 msg.Content?.Contains("completed", StringComparison.OrdinalIgnoreCase) == true ||
                 msg.Content?.Contains("done", StringComparison.OrdinalIgnoreCase) == true))
            {
                return true;
            }
        }

        return false;
    }
}
