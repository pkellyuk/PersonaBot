using System.Collections.Generic;
using System.Text.Json;
using Automaton.UI.Models;

namespace Automaton.UI.Surfaces;

/// <summary>
/// Builds the Shell's authoritative <c>TranscriptReset</c> payload from a
/// <see cref="ChatSessionState"/>.
/// </summary>
/// <remarks>
/// The live <see cref="ChatSurfaceEventBus"/> only fires for <em>local</em>
/// generation, so a surface driven purely by it goes blank on a remote chat.
/// Mirroring the session's messages instead keeps every web surface - the
/// in-window embed and the browser WebUI alike - correct for both. Both callers
/// share this builder so the two surfaces cannot drift apart in what they show.
/// </remarks>
public static class WebChatTranscript
{
    /// <summary>
    /// Serialises <paramref name="session"/>'s messages as a
    /// <c>TranscriptReset</c> event the Shell can apply directly. Returns an
    /// empty transcript rather than null when there is no session, so callers
    /// can always push something.
    /// </summary>
    public static string BuildJson(ChatSessionState? session)
    {
        var messages = new List<object>();

        if (session is not null)
        {
            foreach (ChatMessage message in session.Messages)
            {
                string role = message.Kind == ChatMessage.ChatMessageKind.User ? "User" : "Assistant";
                messages.Add(new { role, content = message.Content ?? string.Empty });
            }
        }

        return JsonSerializer.Serialize(new { @event = "TranscriptReset", messages });
    }
}
