using System.Text.Json;
using Automaton.AI.Interfaces;
using Automaton.Core.Interfaces;
using Automaton.Core.Services;

namespace Automaton.AI.Services;

public static class ConversationMessageFactory
{
    public static Message CreateAssistantMessage(AIResponse response, string? messageId = null)
    {
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[PROVIDERHTTPCHECK] CreateAssistantMessage: Entry - textLength={response.Text?.Length ?? 0}, toolCalls={response.ToolCalls?.Count ?? 0}, reasoningLength={response.Reasoning?.Length ?? 0}");

        var assistantMessage = new Message
        {
            Id = messageId ?? Guid.NewGuid().ToString(),
            Role = "assistant",
            Content = response.Text ?? string.Empty
        };

        if (!string.IsNullOrWhiteSpace(response.Reasoning))
        {
            assistantMessage.Parts.Add(new MessagePart
            {
                Id = Guid.NewGuid().ToString(),
                Type = "reasoning",
                Text = response.Reasoning
            });
            AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[PROVIDERHTTPCHECK] CreateAssistantMessage: Added reasoning part");
        }

        for (var i = 0; i < response.ToolCalls.Count; i++)
        {
            var tc = response.ToolCalls[i];
            assistantMessage.Parts.Add(new MessagePart
            {
                Id = Guid.NewGuid().ToString(),
                Type = "tool",
                Tool = tc.Tool,
                CallId = tc.Id,
                State = new ToolCallState
                {
                    Status = "pending",
                    Input = DeserializeToolArgumentsSafely(tc.Arguments)
                }
            });
            AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[PROVIDERHTTPCHECK] CreateAssistantMessage: Added tool part - tool={tc.Tool}, callId={tc.Id}");
        }

        ProviderReasoningItems.Attach(assistantMessage, response);

        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[PROVIDERHTTPCHECK] CreateAssistantMessage: Exit - {assistantMessage.Parts.Count} parts total");
        return assistantMessage;
    }

    public static Message CreateToolMessage(ToolCallRequest toolCall, ToolResult result)
    {
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[PROVIDERHTTPCHECK] CreateToolMessage: Entry - tool={toolCall.Tool}, callId={toolCall.Id}, resultLen={result.Output?.Length ?? 0}");
        var contextResult = ToolResultContextSanitizer.SanitizeForConversation(toolCall.Tool, result);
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
                Input = DeserializeToolArgumentsSafely(toolCall.Arguments),
                Output = contextResult.Output,
                Title = contextResult.Title
            }
        });

        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[PROVIDERHTTPCHECK] CreateToolMessage: Exit - role=tool, contentLen={toolMessage.Content?.Length ?? 0}");
        return toolMessage;
    }

    public static Message CreateToolErrorMessage(ToolCallRequest toolCall, Exception ex, string? errorContent = null)
    {
        var toolMessage = new Message
        {
            Id = Guid.NewGuid().ToString(),
            Role = "tool",
            Content = errorContent ?? $"Error: {ex.Message}"
        };

        toolMessage.Parts.Add(new MessagePart
        {
            Id = Guid.NewGuid().ToString(),
            Type = "tool",
            Tool = toolCall.Tool,
            CallId = toolCall.Id,
            State = new ToolCallState
            {
                Status = "error",
                Input = DeserializeToolArgumentsSafely(toolCall.Arguments),
                Error = ex.Message
            }
        });

        return toolMessage;
    }

    public static Dictionary<string, object> DeserializeToolArgumentsSafely(string? arguments)
    {
        if (string.IsNullOrWhiteSpace(arguments))
        {
            return new();
        }

        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, object>>(arguments) ?? new();
        }
        catch (JsonException)
        {
            return new Dictionary<string, object>
            {
                ["_raw"] = arguments
            };
        }
    }
}
