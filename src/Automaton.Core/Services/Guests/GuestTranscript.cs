using System;
using System.Collections.Generic;
using Automaton.Core.Interfaces;

namespace Automaton.Core.Services.Guests;

/// <summary>
/// What a guest is shown of their chat. See GUESTS.md, "What the guest sees".
/// </summary>
/// <remarks>
/// <para>
/// Only people's words and the assistant's replies. Left out: system messages
/// (which is where compaction summaries live, so a summary of hidden history can
/// never leak through one), tool calls and their results, thinking, and the
/// messages the turn processor writes in the user's role to steer the model.
/// </para>
/// <para>
/// History before the invite is hidden unless the owner allowed it. The invite
/// remembers the chat's last message when it was made and only what comes after
/// it is shown. Compaction removes a run of older messages and keeps the newest;
/// if it removed the anchor it removed everything before it too, so whatever is
/// left is all from after the invite.
/// </para>
/// </remarks>
public static class GuestTranscript
{
    /// <summary>
    /// The opening of <c>RoleExecutionService.ContinuationPrompt</c>, which lives in
    /// Automaton.AI and so cannot be named here. A test in the AI tests keeps the two
    /// in step.
    /// </summary>
    public const string RoleContinuationOpening = "Review the role feedback that was just added above";

    /// <summary>
    /// The guest's view of <paramref name="messages"/>.
    /// </summary>
    /// <param name="messages">The chat's saved messages, oldest first.</param>
    /// <param name="invite">The guest's invite: who they are and what history they may see.</param>
    public static IReadOnlyList<GuestTranscriptEntry> Build(IReadOnlyList<Message>? messages, GuestInviteRecord invite)
    {
        if (invite == null)
        {
            throw new ArgumentNullException(nameof(invite));
        }

        var entries = new List<GuestTranscriptEntry>();
        if (messages == null || messages.Count == 0)
        {
            return entries;
        }

        var start = FirstVisibleIndex(messages, invite);
        for (var index = start; index < messages.Count; index++)
        {
            var message = messages[index];
            if (message == null)
            {
                continue;
            }

            var entry = ToEntry(messages, index, invite);
            if (entry != null)
            {
                entries.Add(entry);
            }
        }

        AutomatonDebug.Log($"GuestTranscript.Build: invite {invite.Id} - {messages.Count} message(s) in the chat, shown from index {start}, {entries.Count} entr(ies) for the guest");
        return entries;
    }

    /// <summary>
    /// True when a user-role message was written by the system rather than typed by
    /// a person: a <c>[SYSTEM]</c> or <c>[tool output]</c> message, a role
    /// continuation, or anything sitting straight after a tool result (a person
    /// cannot speak between a tool result and the model's next step).
    /// </summary>
    public static bool IsSyntheticUserMessage(IReadOnlyList<Message> messages, int index)
    {
        if (messages == null)
        {
            throw new ArgumentNullException(nameof(messages));
        }

        if (index < 0 || index >= messages.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        var content = messages[index]?.Content ?? string.Empty;
        if (GuestMessageFormat.IsGuestMessage(content))
        {
            return false;
        }

        var trimmed = content.TrimStart();
        if (trimmed.StartsWith('[') || trimmed.StartsWith(RoleContinuationOpening, StringComparison.Ordinal))
        {
            return true;
        }

        return index > 0 && string.Equals(messages[index - 1]?.Role, "tool", StringComparison.OrdinalIgnoreCase);
    }

    private static int FirstVisibleIndex(IReadOnlyList<Message> messages, GuestInviteRecord invite)
    {
        if (invite.ShowHistory || string.IsNullOrEmpty(invite.HistoryAnchorId))
        {
            return 0;
        }

        for (var index = messages.Count - 1; index >= 0; index--)
        {
            if (string.Equals(messages[index]?.Id, invite.HistoryAnchorId, StringComparison.Ordinal))
            {
                return index + 1;
            }
        }

        // Compacted away, and everything older with it. See the remarks.
        return 0;
    }

    private static GuestTranscriptEntry? ToEntry(IReadOnlyList<Message> messages, int index, GuestInviteRecord invite)
    {
        var message = messages[index];
        var role = message.Role ?? string.Empty;

        if (string.Equals(role, "assistant", StringComparison.OrdinalIgnoreCase))
        {
            var text = ConversationSearchService.StripReasoning(message.Content);
            return string.IsNullOrWhiteSpace(text) ? null : new GuestTranscriptEntry(message.Id ?? string.Empty, "assistant", string.Empty, text);
        }

        if (!string.Equals(role, "user", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (GuestMessageFormat.TryUnwrap(message.Content, out var guestName, out var guestText))
        {
            if (string.IsNullOrWhiteSpace(guestText))
            {
                return null;
            }

            var who = string.Equals(guestName, invite.GuestName, StringComparison.Ordinal) ? "you" : "guest";
            var shown = StripMaterializedAttachments(guestText);
            return string.IsNullOrWhiteSpace(shown) ? null : new GuestTranscriptEntry(message.Id ?? string.Empty, who, guestName, shown);
        }

        if (IsSyntheticUserMessage(messages, index) || string.IsNullOrWhiteSpace(message.Content))
        {
            return null;
        }

        var hostText = StripMaterializedAttachments(message.Content);
        return string.IsNullOrWhiteSpace(hostText) ? null : new GuestTranscriptEntry(message.Id ?? string.Empty, "host", string.Empty, hostText);
    }

    /// <summary>
    /// The openings <c>AttachmentMaterializer</c> gives each attachment it writes into
    /// a message: the file's contents, or a path on the owner's machine. Neither is
    /// the guest's business, so the text is cut at the first one.
    /// </summary>
    private static readonly string[] AttachmentOpenings = ["[Attached image:", "[Attachment '", "<attachment name=\""];

    private static string StripMaterializedAttachments(string text)
    {
        var cut = text.Length;
        foreach (var opening in AttachmentOpenings)
        {
            var at = text.StartsWith(opening, StringComparison.Ordinal)
                ? 0
                : text.IndexOf("\n\n" + opening, StringComparison.Ordinal);
            if (at >= 0 && at < cut)
            {
                cut = at;
            }
        }

        return text[..cut].Trim();
    }
}
