using System.Text.Json;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.UI.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Automaton.UI.ViewModels;

public partial class RemoteConversationViewModel : ViewModelBase
{
    private readonly RemoteSessionService _remoteSessionService;
    private ConnectedDeviceInfo? _device;
    private string? _threadId;
    private IAsyncRelayCommand? _sendMessageCommand;

    [ObservableProperty]
    private string _title = "Remote Conversation";

    [ObservableProperty]
    private string _status = "Loading remote conversation...";

    [ObservableProperty]
    private string _deviceName = string.Empty;

    [ObservableProperty]
    private string _directory = string.Empty;

    [ObservableProperty]
    private string _lastSavedAt = string.Empty;

    [ObservableProperty]
    private IReadOnlyList<ChatMessage> _messages = Array.Empty<ChatMessage>();

    [ObservableProperty]
    private string _inputText = string.Empty;

    [ObservableProperty]
    private bool _isSending;

    public RemoteConversationViewModel(RemoteSessionService remoteSessionService)
    {
        _remoteSessionService = remoteSessionService;
    }

    public IAsyncRelayCommand SendMessageCommand => _sendMessageCommand ??= new AsyncRelayCommand(SendMessageAsync, CanSendMessage);

    public async Task LoadThreadAsync(ConnectedDeviceInfo device, string threadId, string threadLabel)
    {
        _device = device;
        _threadId = threadId;
        DeviceName = device.DeviceName;
        Title = threadLabel;
        Status = $"Loading conversation from {device.DeviceName}...";
        Directory = string.Empty;
        LastSavedAt = string.Empty;
        Messages = Array.Empty<ChatMessage>();

        try
        {
            using var cancellationTokenSource = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var result = await _remoteSessionService.QueryAsync(
                device.DeviceId,
                device.DeviceName,
                $"conversation {threadId} --json",
                recordInSession: false,
                cancellationToken: cancellationTokenSource.Token);

            if (!result.Success)
            {
                Status = result.Output;
                Messages = [ChatMessage.ErrorMessage(result.Output)];
                return;
            }

            var transcript = JsonSerializer.Deserialize<RemoteConversationTranscript>(result.Output);
            if (transcript == null)
            {
                Status = "Remote conversation payload was empty.";
                Messages = [ChatMessage.ErrorMessage(Status)];
                return;
            }

            Title = transcript.DisplayName;
            Directory = transcript.Directory;
            LastSavedAt = transcript.LastSavedAt;
            Status = $"Viewing saved conversation from {device.DeviceName}";
            ApplyTranscript(transcript);
        }
        catch (OperationCanceledException)
        {
            Status = "Timed out loading remote conversation.";
            Messages = [ChatMessage.ErrorMessage(Status)];
        }
        catch (Exception ex)
        {
            Status = $"Failed to load remote conversation: {ex.Message}";
            Messages = [ChatMessage.ErrorMessage(Status)];
        }
    }

    private bool CanSendMessage()
    {
        return !IsSending &&
               _device != null &&
               !string.IsNullOrWhiteSpace(_threadId) &&
               !string.IsNullOrWhiteSpace(InputText);
    }

    private async Task SendMessageAsync()
    {
        if (_device == null || string.IsNullOrWhiteSpace(_threadId) || string.IsNullOrWhiteSpace(InputText))
        {
            return;
        }

        var userMessage = InputText.Trim();
        InputText = string.Empty;
        IsSending = true;
        Status = $"Sending message to {DeviceName}...";

        try
        {
            using var cancellationTokenSource = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var payload = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(userMessage));
            var result = await _remoteSessionService.QueryAsync(
                _device.DeviceId,
                _device.DeviceName,
                $"conversation-send {_threadId} --base64 {payload} --json",
                recordInSession: false,
                cancellationToken: cancellationTokenSource.Token);

            if (!result.Success)
            {
                Status = result.Output;
                return;
            }

            var transcript = JsonSerializer.Deserialize<RemoteConversationTranscript>(result.Output);
            if (transcript == null)
            {
                Status = "Remote conversation payload was empty.";
                return;
            }

            ApplyTranscript(transcript);
            Status = $"Chatting with {DeviceName}";
        }
        catch (OperationCanceledException)
        {
            Status = "Timed out waiting for remote reply.";
        }
        catch (Exception ex)
        {
            Status = $"Failed to send message: {ex.Message}";
        }
        finally
        {
            IsSending = false;
            _sendMessageCommand?.NotifyCanExecuteChanged();
        }
    }

    partial void OnInputTextChanged(string value)
    {
        _sendMessageCommand?.NotifyCanExecuteChanged();
    }

    partial void OnIsSendingChanged(bool value)
    {
        _sendMessageCommand?.NotifyCanExecuteChanged();
    }

    private void ApplyTranscript(RemoteConversationTranscript transcript)
    {
        Title = transcript.DisplayName;
        Directory = transcript.Directory;
        LastSavedAt = transcript.LastSavedAt;
        Messages = BuildMessages(transcript.Messages);
    }

    private static IReadOnlyList<ChatMessage> BuildMessages(IEnumerable<RemoteConversationTranscriptMessage> transcriptMessages)
    {
        var messages = new List<ChatMessage>();
        ChatMessage? currentAssistantMessage = null;

        foreach (var message in transcriptMessages)
        {
            if (string.Equals(message.Role, "system", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.Equals(message.Role, "user", StringComparison.OrdinalIgnoreCase))
            {
                messages.Add(ChatMessage.UserMessage(message.Content));
                currentAssistantMessage = null;
                continue;
            }

            if (string.Equals(message.Role, "assistant", StringComparison.OrdinalIgnoreCase))
            {
                var createdAssistantMessage = false;
                if (currentAssistantMessage == null)
                {
                    currentAssistantMessage = ChatMessage.AssistantMessage(string.Empty);
                    messages.Add(currentAssistantMessage);
                    createdAssistantMessage = true;
                }

                foreach (var reasoningPart in (message.Parts ?? [])
                             .Where(part => part.Type == "reasoning" && !string.IsNullOrWhiteSpace(part.Text)))
                {
                    currentAssistantMessage.AppendThinkBlock(reasoningPart.Text!);
                }

                if (!string.IsNullOrWhiteSpace(message.Content))
                {
                    currentAssistantMessage.AppendContent(message.Content);
                }

                foreach (var part in message.Parts ?? [])
                {
                    if (part.Type == "tool" && !string.IsNullOrWhiteSpace(part.Tool))
                    {
                        currentAssistantMessage.AddToolEntry(CreateToolCallActivityEntry(part.Tool, part.State?.Input));
                    }
                }

                if (createdAssistantMessage && string.IsNullOrWhiteSpace(currentAssistantMessage.Content))
                {
                    messages.Remove(currentAssistantMessage);
                    currentAssistantMessage = null;
                }

                continue;
            }

            if (string.Equals(message.Role, "tool", StringComparison.OrdinalIgnoreCase))
            {
                var toolName = message.Parts?.FirstOrDefault()?.Tool ?? "unknown";
                currentAssistantMessage ??= GetOrCreateAssistantMessage(messages);
                currentAssistantMessage.AddToolEntry(CreateToolResultActivityEntry(toolName, message.Content));
                continue;
            }

            messages.Add(ChatMessage.SystemMessage($"{message.Role}: {message.Content}", isLocalOnly: false));
            currentAssistantMessage = null;
        }

        return messages;
    }

    private static ChatMessage GetOrCreateAssistantMessage(List<ChatMessage> messages)
    {
        if (messages.Count > 0)
        {
            var last = messages[^1];
            if (last.Kind == ChatMessage.ChatMessageKind.Assistant)
            {
                return last;
            }
        }

        var assistant = ChatMessage.AssistantMessage(string.Empty);
        messages.Add(assistant);
        return assistant;
    }

    private static ToolActivityEntry CreateToolResultActivityEntry(string toolName, string output)
    {
        var normalizedOutput = output ?? string.Empty;
        var firstLine = normalizedOutput.Replace("\r\n", "\n").Split('\n').FirstOrDefault() ?? string.Empty;
        var summary = string.IsNullOrWhiteSpace(firstLine)
            ? $"+ Result: {toolName}"
            : $"+ Result: {toolName} -> {firstLine}";

        return new ToolActivityEntry
        {
            Summary = $"<toolcall>{normalizedOutput}</toolcall>",
            Details = summary,
            ToolName = toolName,
            IsCall = false
        };
    }

    private static ChatMessage MapMessage(RemoteConversationTranscriptMessage message)
    {
        if (string.Equals(message.Role, "assistant", StringComparison.OrdinalIgnoreCase))
        {
            var assistant = ChatMessage.AssistantMessage(string.Empty);

            foreach (var reasoningPart in (message.Parts ?? [])
                         .Where(part => part.Type == "reasoning" && !string.IsNullOrWhiteSpace(part.Text)))
            {
                assistant.AppendThinkBlock(reasoningPart.Text!);
            }

            if (!string.IsNullOrWhiteSpace(message.Content))
            {
                assistant.AppendContent(message.Content);
            }

            foreach (var part in message.Parts ?? [])
            {
                if (part.Type == "tool" && !string.IsNullOrWhiteSpace(part.Tool))
                {
                    assistant.AddToolEntry(CreateToolCallActivityEntry(part.Tool, part.State?.Input));
                }
            }

            if (string.IsNullOrWhiteSpace(assistant.Content))
            {
                assistant.Content = message.Content;
            }

            return assistant;
        }

        return message.Role switch
        {
            "user" => ChatMessage.UserMessage(message.Content),
            "tool" => ChatMessage.ToolMessage(message.Content),
            _ => ChatMessage.SystemMessage($"{message.Role}: {message.Content}", isLocalOnly: false)
        };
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

    private static string BuildToolDisplayMessage(string toolName, Dictionary<string, object> args)
    {
        var content = BuildToolCallDetails(toolName, args);
        return $"<toolcall>{content}</toolcall>";
    }

    private static string BuildToolCallDetails(string toolName, Dictionary<string, object> args)
    {
        if (args.Count == 0)
        {
            return $"* Tool Call: {toolName}";
        }

        var formattedArgs = string.Join(", ", args.Select(kvp => $"{kvp.Key}={FormatToolArgumentValue(kvp.Value)}"));
        return $"* Tool Call: {toolName}({formattedArgs})";
    }

    private static string FormatToolArgumentValue(object? value)
    {
        return value switch
        {
            null => "null",
            string text => $"\"{text}\"",
            JsonElement element => element.ValueKind switch
            {
                JsonValueKind.String => $"\"{element.GetString()}\"",
                JsonValueKind.Number => element.GetRawText(),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                JsonValueKind.Null => "null",
                _ => element.GetRawText()
            },
            _ => value.ToString() ?? string.Empty
        };
    }
}
