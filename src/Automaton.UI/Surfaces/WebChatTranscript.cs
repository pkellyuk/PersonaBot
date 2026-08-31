using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Automaton.Core.Models;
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
    /// <param name="session">The conversation to serialise.</param>
    /// <param name="imageSource">
    /// Where the Shell should fetch a message's images. Omit it and images are
    /// left out entirely, which is what a surface with nothing to serve them
    /// from wants: a transcript is pushed on every streamed delta, so inlining
    /// a few hundred kilobytes of screenshot would be sent again per token.
    /// </param>
    public static string BuildJson(
        ChatSessionState? session,
        Func<ChatAttachment, string>? imageSource = null)
    {
        var messages = new List<object>();

        if (session is not null)
        {
            foreach (ChatMessage message in session.Messages)
            {
                string role = message.Kind == ChatMessage.ChatMessageKind.User ? "User" : "Assistant";

                if (imageSource is null)
                {
                    messages.Add(new { role, content = message.Content ?? string.Empty });
                    continue;
                }

                // Errored attachments are still listed. One whose bytes are not
                // held here is normal - it belongs to another device and is
                // fetched on first view - and dropping it would mean nothing
                // ever asks for it.
                var images = message.Attachments
                    .Where(a => a.IsImage)
                    .Select(a => new
                    {
                        id = a.Attachment.Id,
                        name = a.FileName,
                        src = imageSource(a.Attachment),
                    })
                    .ToList();

                messages.Add(images.Count == 0
                    ? new { role, content = message.Content ?? string.Empty }
                    : (object)new { role, content = message.Content ?? string.Empty, images });
            }
        }

        return JsonSerializer.Serialize(new { @event = "TranscriptReset", messages });
    }
}
