using System.Text.Json;

namespace Automaton.Core.Models;

/// <summary>Controls that end existing work or answer an existing prompt, without starting a turn.</summary>
public static class ConnectionShutdownControl
{
    public static bool IsControl(ConnectionEnvelope envelope) => envelope.Type == ConnectionMessageTypes.SessionCancel ||
        envelope.Type == ConnectionMessageTypes.SessionEvent && envelope.Body.ValueKind == JsonValueKind.Object &&
        envelope.Body.TryGetProperty("stream", out var stream) && stream.ValueKind == JsonValueKind.String &&
        stream.GetString() is "prompt_closed" or "permission_response" or "question_response";
}
