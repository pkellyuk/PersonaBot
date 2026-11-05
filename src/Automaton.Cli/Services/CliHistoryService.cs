using Automaton.Core.Services;
using Microsoft.Data.Sqlite;

namespace Automaton.Cli.Services;

internal sealed record CliHistoryMessage(string MessageId, long Position, string Role, string Content,
    long ContentOffset, long ContentLength, bool HasMoreContent, bool HasParts, bool HasAttachments);
internal sealed record CliHistoryPage(string Owner, string StateId, long Revision, string Store, int Offset, int Limit,
    bool HasMore, IReadOnlyList<CliHistoryMessage> Messages);

/// <summary>Pages persisted raw messages or chapters, including legacy projection/JSON-only states.</summary>
internal sealed class CliHistoryService(ConfigDatabase? database = null)
{
    private readonly ConfigDatabase _db = database ?? ConfigDatabase.Instance;

    internal CliHistoryPage Read(string target, bool chapters, int offset, int limit, string? messageId,
        int contentOffset, int maxChars, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (offset < 0 || limit is < 1 or > 100 || contentOffset < 0 || maxChars is < 1 or > 16000)
            throw new ArgumentException("Invalid history page bounds.");
        var identity = _db.Query("""
            SELECT cs.Id, cs.Revision FROM ConversationState cs WHERE cs.Id=@target
                OR EXISTS (SELECT 1 FROM Threads t WHERE t.Id=@target
                    AND replace(trim(t.StateFilePath),char(92),'/')=replace(trim(cs.Id),char(92),'/') COLLATE NOCASE)
            LIMIT 2
            """, new SqliteParameter("@target", target));
        if (identity.Count > 1) throw new ArgumentException("Ambiguous chat identity. Use its exact state id.");
        var id = identity.Count == 1 ? (string)identity[0]["Id"]! : new CliWorkspaceService().ResolveChat(target).StateId;
        var page = new BoundedConversationHistoryReader(_db).Read(id, chapters, offset, limit, messageId, contentOffset, maxChars, token);
        return new("local", page.StateId, page.Revision, page.Store, page.Offset, page.Limit, page.HasMore,
            page.Messages.Select(item => new CliHistoryMessage(item.MessageId, item.Position, item.Role, item.Content,
                item.ContentOffset, item.ContentLength, item.HasMoreContent, item.HasParts, item.HasAttachments)).ToList());
    }
}
