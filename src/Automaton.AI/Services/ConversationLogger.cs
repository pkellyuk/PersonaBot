using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Automaton.Core.Interfaces;
using Automaton.Core.Services;

namespace Automaton.AI.Services;

/// <summary>
/// Logs conversation messages to a JSONL file.
/// </summary>
public class ConversationLogger
{
    private readonly string _logFilePath;
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly object _lock = new();

    public ConversationLogger(string projectDirectory)
    {
        AutomatonDebug.Log($"ConversationLogger: Constructor entry - projectDirectory={projectDirectory}");
        if (string.IsNullOrEmpty(projectDirectory))
            throw new ArgumentNullException(nameof(projectDirectory));

        // Get project folder name for log file name
        var folderName = Path.GetFileName(projectDirectory.TrimEnd(Path.DirectorySeparatorChar));
        if (string.IsNullOrEmpty(folderName))
            folderName = "unknown";

        var timestamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var logFileName = $"{folderName}-conversation-{timestamp}.jsonl";

        // Create logs directory if it doesn't exist
        var logsDir = Path.Combine(projectDirectory, ".automaton", "logs");
        Directory.CreateDirectory(logsDir);

        _logFilePath = Path.Combine(logsDir, logFileName);
        _jsonOptions = new JsonSerializerOptions
        {
            WriteIndented = false, // Single line for JSONL
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };
        AutomatonDebug.Log($"ConversationLogger: Constructor exit - logFilePath={_logFilePath}");
    }

    /// <summary>
    /// Logs a message to the JSONL file.
    /// </summary>
    public void LogMessage(Message message)
    {
        AutomatonDebug.Log($"ConversationLogger.LogMessage: Entry - role={message?.Role}, id={message?.Id}");
        if (message == null)
        {
            AutomatonDebug.Log("ConversationLogger.LogMessage: Exiting - message is null");
            return;
        }

        try
        {
            var logEntry = new MessageLogEntry
            {
                Timestamp = DateTime.UtcNow,
                MessageId = message.Id,
                Role = message.Role,
                Content = message.Content,
                Parts = message.Parts,
                Agent = "supervisor" // Will be overridden by caller if needed
            };

            var json = JsonSerializer.Serialize(logEntry, _jsonOptions);

            lock (_lock)
            {
                File.AppendAllText(_logFilePath, json + Environment.NewLine);
            }
            AutomatonDebug.Log("ConversationLogger.LogMessage: Exiting - logged successfully");
        }
        catch (Exception ex)
        {
            // Don't crash if logging fails - try fallback
            try
            {
                AutomatonDebug.LogError($"[ConversationLogger] Failed to log message: {ex.Message}");
            }
            catch (Exception exx)
            {
                AutomatonDebug.LogError("Exception in LogMessage(): " + exx.Message + exx.InnerException + exx.StackTrace);
            }
        }
    }

    /// <summary>
    /// Logs a message with additional context (agent, session, etc.).
    /// </summary>
    public void LogMessageWithContext(Message message, string agent, string sessionId, string? parentMessageId = null)
    {
        AutomatonDebug.Log($"ConversationLogger.LogMessageWithContext: Entry - role={message?.Role}, agent={agent}, sessionId={sessionId}");
        if (message == null)
        {
            AutomatonDebug.Log("ConversationLogger.LogMessageWithContext: Exiting - message is null");
            return;
        }

        try
        {
            var logEntry = new MessageLogEntry
            {
                Timestamp = DateTime.UtcNow,
                MessageId = message.Id,
                Role = message.Role,
                Content = message.Content,
                Parts = message.Parts,
                Agent = agent,
                SessionId = sessionId,
                ParentMessageId = parentMessageId
            };

            var json = JsonSerializer.Serialize(logEntry, _jsonOptions);

            lock (_lock)
            {
                File.AppendAllText(_logFilePath, json + Environment.NewLine);
            }
        }
        catch (Exception ex)
        {
            // Don't crash if logging fails - try fallback
            try
            {
                AutomatonDebug.LogError($"[ConversationLogger] Failed to log message: {ex.Message}");
            }
            catch (Exception exx)
            {
                AutomatonDebug.LogError("Exception in LogMessageWithContext(): " + exx.Message + exx.InnerException + exx.StackTrace);
            }
        }
    }

    /// <summary>
    /// Logs a tool call execution.
    /// </summary>
    public void LogToolCall(string callId, string tool, string? agent, string sessionId,
        Dictionary<string, object>? input = null, string? output = null, string? error = null)
    {
        try
        {
            var logEntry = new ToolCallLogEntry
            {
                Timestamp = DateTime.UtcNow,
                CallId = callId,
                Tool = tool,
                Agent = agent,
                SessionId = sessionId,
                Input = input,
                Output = output,
                Error = error
            };

            var json = JsonSerializer.Serialize(logEntry, _jsonOptions);

            lock (_lock)
            {
                File.AppendAllText(_logFilePath, json + Environment.NewLine);
            }
        }
        catch (Exception ex)
        {
            // Don't crash if logging fails - try fallback
            try
            {
                AutomatonDebug.LogError($"[ConversationLogger] Failed to log tool call: {ex.Message}");
            }
            catch (Exception exx)
            {
                AutomatonDebug.LogError("Exception in LogToolCall(): " + exx.Message + exx.StackTrace + exx.InnerException);
            }
        }
    }

    /// <summary>
    /// Gets the path to the log file.
    /// </summary>
    public string GetLogFilePath() => _logFilePath;

    /// <summary>
    /// Log entry for a message.
    /// </summary>
    private class MessageLogEntry
    {
        public DateTime Timestamp { get; set; }
        public string MessageId { get; set; } = string.Empty;
        public string Role { get; set; } = string.Empty;
        public string Content { get; set; } = string.Empty;
        public List<MessagePart> Parts { get; set; } = new();
        public string Agent { get; set; } = string.Empty;
        public string? SessionId { get; set; }
        public string? ParentMessageId { get; set; }
    }

    /// <summary>
    /// Log entry for a tool call.
    /// </summary>
    private class ToolCallLogEntry
    {
        public DateTime Timestamp { get; set; }
        public string CallId { get; set; } = string.Empty;
        public string Tool { get; set; } = string.Empty;
        public string? Agent { get; set; }
        public string? SessionId { get; set; }
        public Dictionary<string, object>? Input { get; set; }
        public string? Output { get; set; }
        public string? Error { get; set; }
    }
}