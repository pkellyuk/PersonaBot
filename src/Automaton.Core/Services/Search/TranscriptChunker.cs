using Automaton.Core.Interfaces;
using Automaton.Core.Models;

namespace Automaton.Core.Services.Search;

/// <summary>One embeddable piece of one message, with everything needed to find it again.</summary>
/// <param name="ChunkId">Stable across re-indexing: source, state id, message index, chunk index.</param>
/// <param name="Source">"chat" or "dream", matching <see cref="ConversationSearchService.ChatSource"/>.</param>
/// <param name="StateId">The source row's key - which stored row this came from.</param>
/// <param name="ConversationId">The SessionId every search surface opens conversations by.</param>
/// <param name="MessageIndex">
/// The message's position counting <em>every</em> message, including the ones not embedded.
/// This is what lets the search dialog scroll to the right message; see the remarks on
/// <see cref="Chunk(string, string, ConversationState)"/>.
/// </param>
/// <param name="CharStart">Offset of this chunk within the trimmed message, for future highlighting.</param>
public readonly record struct TranscriptChunk(
    string ChunkId,
    string Source,
    string StateId,
    string ConversationId,
    string? ProjectId,
    string Role,
    string? MessageId,
    int MessageIndex,
    int ChunkIndex,
    int CharStart,
    string Text);

/// <summary>
/// Cuts a conversation into the pieces that get embedded.
/// </summary>
/// <remarks>
/// <para>
/// This is the part the knowledge-store version of this machinery never needed. A fact is one
/// row and one vector; a conversation is many messages, each of which may be many chunks, and
/// the whole set has to be replaceable when the conversation changes.
/// </para>
/// <para>
/// Only user and assistant messages are embedded. Tool output is three quarters of the stored
/// text in this corpus and is exactly what FTS is better at - a file path, an error string, a
/// command - while system messages are near-identical boilerplate that would match every query
/// weakly and crowd out real hits. Both remain fully searchable by keyword. See SEARCH.md.
/// </para>
/// </remarks>
public static class TranscriptChunker
{
    /// <summary>The roles worth embedding.</summary>
    private static readonly string[] Roles = { "user", "assistant" };

    /// <summary>
    /// Every chunk of every eligible message in <paramref name="state"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The message counter advances for every message, including skipped ones.</b> The index
    /// recorded on a chunk has to be the message's position in the whole transcript, because
    /// that is what the reader that renders a conversation counts. Counting only embedded
    /// messages would make every chunk after the first tool call point at the wrong message, and
    /// nothing would fail - the dialog would just quietly scroll to somewhere else.
    /// </para>
    /// </remarks>
    public static IReadOnlyList<TranscriptChunk> Chunk(string source, string stateId, ConversationState state)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            throw new ArgumentException("source is required", nameof(source));
        }

        if (string.IsNullOrWhiteSpace(stateId))
        {
            throw new ArgumentException("stateId is required", nameof(stateId));
        }

        if (state == null)
        {
            throw new ArgumentNullException(nameof(state));
        }

        var messages = state.Messages;
        if (messages == null || messages.Count == 0)
        {
            AutomatonDebug.Log($"TranscriptChunker.Chunk: {source}:{stateId} has no messages");
            return Array.Empty<TranscriptChunk>();
        }

        var conversationId = string.IsNullOrWhiteSpace(state.SessionId) ? stateId : state.SessionId;
        var chunks = new List<TranscriptChunk>();
        var skipped = 0;

        for (var messageIndex = 0; messageIndex < messages.Count; messageIndex++)
        {
            var message = messages[messageIndex];
            if (!IsEligible(message))
            {
                skipped++;
                continue;
            }

            var pieces = EmbeddingContract.Chunk(message.Content);
            for (var chunkIndex = 0; chunkIndex < pieces.Count; chunkIndex++)
            {
                chunks.Add(new TranscriptChunk(
                    ChunkIdFor(source, stateId, messageIndex, chunkIndex),
                    source,
                    stateId,
                    conversationId,
                    state.ProjectId,
                    message.Role,
                    string.IsNullOrWhiteSpace(message.Id) ? null : message.Id,
                    messageIndex,
                    chunkIndex,
                    EmbeddingContract.ChunkStart(chunkIndex),
                    pieces[chunkIndex]));
            }
        }

        AutomatonDebug.Log($"TranscriptChunker.Chunk: {source}:{stateId} - {chunks.Count} chunk(s) from {messages.Count - skipped} of {messages.Count} message(s)");
        return chunks;
    }

    /// <summary>Whether this message is embedded at all.</summary>
    public static bool IsEligible(Message? message)
    {
        if (message == null)
        {
            return false;
        }

        if (!Roles.Contains(message.Role, StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(message.Content))
        {
            return false;
        }

        return message.Content.Trim().Length >= EmbeddingContract.MinChunkCharacters;
    }

    /// <summary>
    /// The id of one chunk. Stable across re-indexing, so the same message re-chunked the same
    /// way keeps its identity - which matters only for debugging, since a conversation's chunks
    /// are replaced wholesale rather than merged.
    /// </summary>
    public static string ChunkIdFor(string source, string stateId, int messageIndex, int chunkIndex)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            throw new ArgumentException("source is required", nameof(source));
        }

        if (string.IsNullOrWhiteSpace(stateId))
        {
            throw new ArgumentException("stateId is required", nameof(stateId));
        }

        return $"{source}|{stateId}|{messageIndex}|{chunkIndex}";
    }
}
