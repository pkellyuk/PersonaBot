using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Automaton.AI.Services;
using Automaton.AI.Interfaces;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.UI.Models;
using Automaton.UI.Services;
using Automaton.Tools.Tools;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;

namespace Automaton.UI.ViewModels;

public partial class MainWindowViewModel
{
    private static string Truncate(string? text, int maxLength)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        return text.Length > maxLength ? text.Substring(0, maxLength) + "..." : text;
    }

    private static Message CreateAssistantMessage(string messageId, AIResponse response)
    {
        var assistantMessage = new Message
        {
            Id = messageId,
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
        }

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
                    Input = DeserializeToolArgumentsSafely(toolCall.Arguments)
                }
            });
        }

        ProviderReasoningItems.Attach(assistantMessage, response);
        return assistantMessage;
    }

    private static Message CreateToolMessage(ToolCallRequest toolCall, ToolResult result)
    {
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

        return toolMessage;
    }

    private static Message CreateToolErrorMessage(ToolCallRequest toolCall, Exception ex)
    {
        var toolMessage = new Message
        {
            Id = Guid.NewGuid().ToString(),
            Role = "tool",
            Content = $"Error: {ex.Message}"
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
                Error = $"{ex.Message}\n\n--- Stack Trace ---\n{ex.StackTrace}"
            }
        });

        return toolMessage;
    }

    private static Dictionary<string, object> DeserializeToolArgumentsSafely(string arguments)
    {
        if (string.IsNullOrWhiteSpace(arguments))
        {
            return new();
        }

        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, object>>(arguments) ?? new();
        }
        catch (System.Text.Json.JsonException)
        {
            return new Dictionary<string, object>
            {
                ["_raw"] = arguments
            };
        }
    }

    private static string BuildToolDisplayMessage(string toolName, Dictionary<string, object> args)
    {
        var summary = SummarizeToolArguments(args);
        var content = string.IsNullOrWhiteSpace(summary)
            ? $"+ Calling: {toolName}"
            : $"+ Calling: {toolName} -> {summary}";
        return $"<toolcall>{content}</toolcall>";
    }

    private static ToolActivityEntry CreateToolCallActivityEntry(string toolName, Dictionary<string, object>? args)
    {
        var normalizedArgs = args ?? [];
        return new ToolActivityEntry
        {
            Summary = BuildToolDisplayMessage(toolName, normalizedArgs),
            Details = BuildToolCallDetails(toolName, normalizedArgs),
            ToolName = toolName,
            IsCall = true
        };
    }

    /// <summary>
    /// Maximum characters of tool output to render in the UI.
    /// Larger outputs are truncated to prevent UI lockups from rendering massive text blocks.
    /// The full output is still available via the tool context for the LLM (subject to its own sanitization).
    /// </summary>
    private const int MaxToolUiOutputChars = 20_000;

    private static ToolActivityEntry CreateToolResultActivityEntry(string toolName, ToolResult result)
    {
        var output = result.Output ?? string.Empty;
        var truncated = output.Length > MaxToolUiOutputChars
            ? string.Concat(output.AsSpan(0, MaxToolUiOutputChars), $"\n\n... (output truncated at {MaxToolUiOutputChars:N0} chars)")
            : output;

        var firstLine = truncated.Replace("\r\n", "\n").Split('\n').FirstOrDefault() ?? string.Empty;
        var summary = string.IsNullOrWhiteSpace(firstLine)
            ? $"+ Result: {toolName}"
            : $"+ Result: {toolName} -> {firstLine}";

        // Read from the full output: the song lines come last, after anything the UI might trim.
        var songPaths = Core.Music.MusicToolOutput.IsMusicTool(toolName)
            ? Core.Music.MusicToolOutput.ReadSongPaths(output)
            : [];
        if (songPaths.Count > 0)
        {
            AutomatonDebug.Log($"MainWindowViewModel.CreateToolResultActivityEntry: {toolName} result names {songPaths.Count} song(s): {string.Join(", ", songPaths.Select(Path.GetFileName))}");
        }

        var imagePaths = Core.Images.ImageToolOutput.IsImageTool(toolName)
            ? Core.Images.ImageToolOutput.ReadImagePaths(output)
            : [];
        if (imagePaths.Count > 0)
        {
            AutomatonDebug.Log($"MainWindowViewModel.CreateToolResultActivityEntry: {toolName} result names {imagePaths.Count} image(s): {string.Join(", ", imagePaths.Select(Path.GetFileName))}");
        }

        return new ToolActivityEntry
        {
            Summary = $"<toolcall>{truncated}</toolcall>",
            Details = BuildToolResultDetails(toolName, result, truncated),
            ToolName = toolName,
            IsCall = false,
            SongPaths = songPaths,
            ImagePaths = imagePaths
        };
    }

    private static string BuildToolCallDetails(string toolName, Dictionary<string, object> args)
    {
        var builder = new StringBuilder();
        builder.AppendLine($"Tool: {toolName}");
        builder.AppendLine("Arguments:");
        builder.Append(args.Count == 0
            ? "(none)"
            : JsonSerializer.Serialize(args, ToolActivityJsonOptions));
        return builder.ToString();
    }

    private static string BuildToolResultDetails(string toolName, ToolResult result, string? displayOutput = null)
    {
        var builder = new StringBuilder();
        builder.AppendLine($"Tool: {toolName}");

        if (!string.IsNullOrWhiteSpace(result.Title))
        {
            builder.AppendLine($"Title: {result.Title}");
        }

        if (result.Metadata is { Count: > 0 })
        {
            builder.AppendLine("Metadata:");
            builder.AppendLine(JsonSerializer.Serialize(result.Metadata, ToolActivityJsonOptions));
        }

        var output = displayOutput ?? result.Output ?? string.Empty;
        builder.AppendLine("Output:");
        builder.Append(string.IsNullOrWhiteSpace(output) ? "(empty)" : output);
        return builder.ToString();
    }

    private static string SummarizeToolArguments(Dictionary<string, object> args)
    {
        if (args.Count == 0)
        {
            return string.Empty;
        }

        if (args.TryGetValue("_raw", out var raw))
        {
            return raw?.ToString() ?? string.Empty;
        }

        if (TryGetString(args, "description", out var description) &&
            TryGetString(args, "command", out var describedCommand))
        {
            return $"{description}: {describedCommand}";
        }

        if (TryGetString(args, "filePath", out var explicitFilePath))
        {
            return SummarizeFileOperation(explicitFilePath, args);
        }

        if (TryGetString(args, "path", out var explicitPath))
        {
            return SummarizeFileOperation(explicitPath, args);
        }

        if (TryGetString(args, "command", out var command))
        {
            if (TryGetString(args, "cwd", out var cwd) || TryGetString(args, "workingDirectory", out cwd))
            {
                return $"{command} in {cwd}";
            }

            if (TryGetString(args, "host", out var commandHost))
            {
                var hostSummary = BuildHostSummary(args, commandHost);
                return $"{hostSummary} -> {command}";
            }

            return command;
        }

        if (TryGetString(args, "target", out var target))
        {
            return target;
        }

        if (TryGetString(args, "url", out var url))
        {
            return url;
        }

        if (TryGetString(args, "host", out var host))
        {
            return BuildHostSummary(args, host);
        }

        if (TryGetString(args, "pattern", out var pattern))
        {
            if (TryGetString(args, "path", out var searchPath))
            {
                return $"pattern {pattern} in {searchPath}";
            }

            return $"pattern {pattern}";
        }

        if (TryGetString(args, "query", out var query))
        {
            return query;
        }

        if (TryGetString(args, "question", out var question))
        {
            return question;
        }

        if (TryGetString(args, "projectId", out var projectId))
        {
            return $"project {projectId}";
        }

        if (TryGetString(args, "conversationId", out var conversationId))
        {
            return $"conversation {conversationId}";
        }

        if (TryGetString(args, "jobId", out var jobId))
        {
            return $"job {jobId}";
        }

        if (TryGetString(args, "id", out var id))
        {
            return id;
        }

        var firstPairs = args
            .Take(3)
            .Select(kvp => $"{kvp.Key}={ValueToDisplayString(kvp.Value)}");
        return string.Join(", ", firstPairs);
    }

    private static string SummarizeFileOperation(string filePath, Dictionary<string, object> args)
    {
        var detail = TryGetByteSourceSummary(args, "content", "newText", "text", "patch", "diff", "data");
        if (!string.IsNullOrEmpty(detail))
        {
            return $"{filePath} with {detail}";
        }

        if (TryGetString(args, "oldString", out var oldString))
        {
            return $"{filePath} replacing {oldString}";
        }

        if (TryGetString(args, "startAnchor", out var startAnchor))
        {
            return $"{filePath} at {startAnchor}";
        }

        if (TryGetString(args, "pattern", out var pattern))
        {
            return $"{filePath} matching {pattern}";
        }

        return filePath;
    }

    private static string BuildHostSummary(Dictionary<string, object> args, string host)
    {
        var bits = new List<string> { host };
        if (TryGetString(args, "user", out var user) || TryGetString(args, "username", out user))
        {
            bits.Add($"user {user}");
        }

        if (TryGetString(args, "port", out var port))
        {
            bits.Add($"port {port}");
        }

        return string.Join(", ", bits);
    }

    private static bool TryGetString(Dictionary<string, object> args, string key, out string value)
    {
        value = string.Empty;
        if (!args.TryGetValue(key, out var raw) || raw == null)
        {
            return false;
        }

        value = ValueToDisplayString(raw);
        return !string.IsNullOrWhiteSpace(value);
    }

    private static string? TryGetByteSourceSummary(Dictionary<string, object> args, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (!args.TryGetValue(key, out var raw) || raw == null)
            {
                continue;
            }

            var text = ValueToDisplayString(raw);
            if (string.IsNullOrEmpty(text))
            {
                continue;
            }

            var bytes = Encoding.UTF8.GetByteCount(text);
            return $"{bytes} bytes";
        }

        return null;
    }

    private static string ValueToDisplayString(object value)
    {
        if (value is JsonElement element)
        {
            return element.ValueKind switch
            {
                JsonValueKind.String => element.GetString() ?? string.Empty,
                JsonValueKind.Number => element.ToString(),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                JsonValueKind.Array => string.Join(", ", element.EnumerateArray().Select(item => ValueToDisplayString(item))),
                JsonValueKind.Object => element.ToString(),
                _ => string.Empty
            };
        }

        return value.ToString() ?? string.Empty;
    }

}
