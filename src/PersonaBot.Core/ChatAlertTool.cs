using System.Text.Json;
using Automaton.Core.Interfaces;

namespace PersonaBot;

internal sealed class ChatAlertTool(Func<string, string, CancellationToken, Task<ChatAlertResult>> alert) : ITool
{
    internal const string ToolId = "alert_user";

    public string Id => ToolId;

    public string Description =>
        "Get the person's attention with a brief flash and chime in this chat. Use your judgment when their input " +
        "is needed now or a time-sensitive result needs their attention. Use ordinary chat messages for routine updates. " +
        "Explain what you need in chat too, and don't repeat an alert for the same thing.";

    public JsonSchema Parameters { get; } = new()
    {
        Properties = new Dictionary<string, JsonSchemaProperty>
        {
            ["reason"] = new() { Type = "string", Description = "What needs the person's attention, in 160 characters or fewer." }
        },
        Required = ["reason"]
    };

    public async Task<ToolResult> ExecuteAsync(string args, ToolContext context)
    {
        using var doc = JsonDocument.Parse(args);
        var reason = doc.RootElement.TryGetProperty("reason", out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()?.Trim() : null;
        if (string.IsNullOrWhiteSpace(reason) || reason.Length > 160)
            throw new ArgumentException("Give a reason between 1 and 160 characters.");

        context.CancellationToken.ThrowIfCancellationRequested();
        var result = string.IsNullOrWhiteSpace(context.SessionId)
            ? ChatAlertResult.Unavailable
            : await alert(context.SessionId, reason, context.CancellationToken);
        return result switch
        {
            ChatAlertResult.Shown => new ToolResult { Title = "Chat alerted", Output = "The desktop app displayed your alert." },
            ChatAlertResult.Throttled => new ToolResult { Title = "Alert limited", Output = "The app alerted recently. Continue in chat without retrying." },
            ChatAlertResult.DoNotDisturb => new ToolResult { Title = "Do not disturb", Output = "The person has enabled Do not disturb. Continue in chat without retrying." },
            _ => new ToolResult { Title = "Chat alert unavailable", Output = "The desktop app couldn't display an alert for this conversation. Continue in chat." }
        };
    }
}

public enum ChatAlertResult
{
    Shown,
    Throttled,
    Unavailable,
    DoNotDisturb
}
