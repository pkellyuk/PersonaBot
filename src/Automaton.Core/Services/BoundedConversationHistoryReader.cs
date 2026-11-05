using Automaton.Core.Models;
using Microsoft.Data.Sqlite;

namespace Automaton.Core.Services;

/// <summary>Pages persisted raw messages or chapters, including legacy projection/JSON-only states.</summary>
public sealed class BoundedConversationHistoryReader(ConfigDatabase? database = null)
{
    private readonly ConfigDatabase _db = database ?? ConfigDatabase.Instance;
    private static readonly string Whitespace = new(Enumerable.Range(0, char.MaxValue + 1).Select(value => (char)value).Where(char.IsWhiteSpace).ToArray());

    public MemoryHistoryPage Read(string target, bool chapters, int offset, int limit, string? messageId,
        int contentOffset, int maxChars, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (offset is < 0 or > 1_000_000 || limit is < 1 or > 100 || contentOffset < 0 || maxChars is < 1 or > 16000)
            throw new ArgumentException("Invalid history page bounds.");
        if (string.IsNullOrWhiteSpace(target) || target.Length > 4096) throw new ArgumentException("An exact saved state id is required.");
        var id = target;
        var revision = _db.ExecuteScalar<long>("SELECT Revision FROM ConversationState WHERE Id=@id", new SqliteParameter("@id", id));
        if (_db.ExecuteScalar<long>("SELECT COUNT(*) FROM ConversationState WHERE Id=@id", new SqliteParameter("@id", id)) == 0)
            throw new ArgumentException("This chat has no saved history. Inspect recovery checkpoints on its owning host.");
        var rawStore = HasRows("ConversationMessagesFull", id) ? "full" : HasRows("ConversationMessages", id) ? "projection" : "json";
        var store = chapters ? "chapters" : rawStore;
        var recordedChapters = HasRows("ConversationSummaries", id);
        if (rawStore == "json" && (!chapters || !recordedChapters) && _db.ExecuteScalar<long>("SELECT json_valid(State) FROM ConversationState WHERE Id=@id", new SqliteParameter("@id", id)) == 0)
            throw new InvalidOperationException("The saved JSON is unreadable and there is no normalized history. Export it on its owning host for diagnosis.");
        var select = rawStore switch
        {
            "full" => "SELECT MessageId, MessageIndex AS Position, Role, Content, Parts, Attachments FROM ConversationMessagesFull WHERE StateId=@id",
            "projection" => "SELECT MessageId, MessageIndex AS Position, Role, Content, Parts, Attachments FROM ConversationMessages WHERE StateId=@id",
            _ => """
                SELECT COALESCE(json_extract(m.value,'$.id'), json_extract(m.value,'$.Id'), 'json:'||m.key) AS MessageId,
                    CAST(m.key AS INTEGER) AS Position,
                    COALESCE(json_extract(m.value,'$.role'),json_extract(m.value,'$.Role'),'') AS Role,
                    COALESCE(json_extract(m.value,'$.content'),json_extract(m.value,'$.Content'),'') AS Content,
                    COALESCE(json_extract(m.value,'$.parts'),json_extract(m.value,'$.Parts')) AS Parts,
                    COALESCE(json_extract(m.value,'$.attachments'),json_extract(m.value,'$.Attachments')) AS Attachments
                FROM ConversationState cs, json_each(CASE WHEN json_valid(cs.State) THEN
                    COALESCE(json_extract(cs.State,'$.messages'), json_extract(cs.State,'$.Messages'),'[]') ELSE '[]' END) m WHERE cs.Id=@id AND m.type='object'
                """
        };
        var parameters = new List<SqliteParameter>
        {
            new("@id", id), new("@start", (long)contentOffset + 1), new("@chars", maxChars),
            new("@message", (object?)messageId ?? DBNull.Value), new("@limit", limit + 1), new("@offset", offset)
        };
        if (chapters && recordedChapters)
            select = "SELECT Id AS MessageId, SummaryIndex AS Position, 'system' AS Role, Content, NULL AS Parts, NULL AS Attachments FROM ConversationSummaries WHERE StateId=@id";
        else if (rawStore != "full") select = LegacyView(select, chapters, rawStore == "json", parameters);
        else if (chapters)
            select = "SELECT Id AS MessageId, SummaryIndex AS Position, 'system' AS Role, Content, NULL AS Parts, NULL AS Attachments FROM ConversationSummaries WHERE StateId=@id";
        var rows = _db.Query($"""
            WITH messages AS ({select})
            SELECT MessageId, Position, Role, substr(COALESCE(Content,''),@start,@chars) AS Content,
                length(COALESCE(Content,'')) AS ContentLength, Parts IS NOT NULL AS HasParts, Attachments IS NOT NULL AS HasAttachments
            FROM messages WHERE (@message IS NULL OR MessageId=@message) ORDER BY Position, MessageId LIMIT @limit OFFSET @offset
            """, parameters.ToArray());
        if (messageId != null && rows.Count == 0) throw new ArgumentException("The message/chapter was not found at this offset. Use its exact id and --offset 0.");
        token.ThrowIfCancellationRequested();
        var final = _db.Query("SELECT Revision FROM ConversationState WHERE Id=@id", new SqliteParameter("@id", id));
        if (final.Count != 1 || revision != Convert.ToInt64(final[0]["Revision"] ?? 0))
            throw new InvalidOperationException("The chat changed while reading history. Retry the page.");
        return new(id, revision, store, offset, limit, rows.Count > limit, rows.Take(limit).Select(row =>
        {
            var length = Convert.ToInt64(row["ContentLength"]);
            return new MemoryHistoryMessage((string)row["MessageId"]!, Convert.ToInt64(row["Position"]), (string)row["Role"]!,
                (string)row["Content"]!, contentOffset, length, (long)contentOffset + maxChars < length,
                Convert.ToInt64(row["HasParts"]) != 0, Convert.ToInt64(row["HasAttachments"]) != 0);
        }).ToList());
    }

    private bool HasRows(string table, string id) => _db.ExecuteScalar<long>($"SELECT EXISTS(SELECT 1 FROM {table} WHERE StateId=@id)", new SqliteParameter("@id", id)) != 0;

    private static string LegacyView(string source, bool chapters, bool json, List<SqliteParameter> parameters)
    {
        var headers = CompressionSupport.RecognizedSummaryHeaders;
        var values = new List<string>();
        for (var i = 0; i < headers.Count; i++)
        {
            values.Add($"(@header{i})"); parameters.Add(new($"@header{i}", headers[i]));
        }
        parameters.Add(new("@whitespace", Whitespace));
        parameters.Add(new("@contents", ConversationChapters.IndexHeader));
        // All extraction stays inside SQLite. Even a huge merged system prompt
        // returns only the selected window, not its entire body to .NET.
        var summaryId = json ? "'summary/' || MessageId" : "'legacy-summary/' || @id || '/' || ((SELECT COUNT(*) FROM rawRows) + ROW_NUMBER() OVER (ORDER BY Position, MessageId) - 1)";
        return $"""
            WITH headers(value) AS (VALUES {string.Join(",", values)}), original AS ({source}),
            located AS (
                SELECT original.*, CASE WHEN lower(Role)='system' THEN (SELECT MIN(found) FROM (
                    SELECT CASE WHEN substr(original.Content,1,length(value))=value THEN 1 END AS found FROM headers
                    UNION ALL SELECT NULLIF(instr(original.Content,char(13)||char(10)||char(13)||char(10)||value),0) FROM headers
                    UNION ALL SELECT NULLIF(instr(original.Content,char(10)||char(10)||value),0) FROM headers
                )) END AS summaryStart FROM original
            ), blocks AS (
                SELECT *, rtrim(substr(Content,1,summaryStart-1),@whitespace) AS rawBody,
                    substr(Content,summaryStart) AS summaryBlock FROM located
            ), ready AS (
                SELECT *, trim(CASE WHEN instr(summaryBlock,@contents)>0 THEN substr(summaryBlock,1,instr(summaryBlock,@contents)-1)
                    ELSE summaryBlock END,@whitespace) AS summaryBody FROM blocks
            ), rawRows AS (
                SELECT MessageId,Position,Role,CASE WHEN summaryStart IS NULL THEN Content ELSE rawBody END AS Content,Parts,Attachments
                FROM ready WHERE summaryStart IS NULL OR length(rawBody)>0
            ), summaries AS (
                SELECT {summaryId} AS MessageId, ROW_NUMBER() OVER (ORDER BY Position,MessageId)-1 AS Position,
                    'system' AS Role,summaryBody AS Content,NULL AS Parts,NULL AS Attachments FROM ready WHERE summaryStart IS NOT NULL
            ) SELECT MessageId,Position,Role,Content,Parts,Attachments FROM {(chapters ? "summaries" : "rawRows")}
            """;
    }
}
