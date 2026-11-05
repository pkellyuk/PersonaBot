using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Microsoft.Data.Sqlite;

namespace Automaton.Cli.Services;

internal sealed record CliChatImport(CliChatExport Export, CliProject? Project, string Name, string Sha256, string SourceFile);

internal sealed partial class CliWorkspaceService
{
    internal async Task<CliChatImport> ReviewChatImportAsync(string file, CliProject? project, string? name = null, CancellationToken token = default)
    {
        if (project != null) project = ResolveCapturedProject(project);
        var path = Path.GetFullPath(file);
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
        const int maxBytes = 64 * 1024 * 1024;
        if (stream.Length is < 2 or > maxBytes) throw new ArgumentException("Chat import requires a JSON export of at most 64 MiB.");
        var bytes = new byte[checked((int)stream.Length)];
        await stream.ReadExactlyAsync(bytes, token);
        if (stream.ReadByte() != -1) throw new IOException("The import file changed while reading it. Export a stable copy first.");
        ReadOnlyMemory<byte> jsonBytes = bytes;
        if (bytes.Length >= 3 && bytes[0] == 0xef && bytes[1] == 0xbb && bytes[2] == 0xbf) jsonBytes = bytes.AsMemory(3);
        using var document = JsonDocument.Parse(jsonBytes);
        RejectDuplicateProperties(document.RootElement);
        var root = document.RootElement;
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("type", out var type) && type.GetString() == "result")
        {
            if (!root.TryGetProperty("exitCode", out var exit) || exit.GetInt32() != 0 ||
                !root.TryGetProperty("command", out var command) || command.GetString() is not ("chat export" or "chat show"))
                throw new ArgumentException("Supply a successful chat export result, or its raw export object.");
            root = root.GetProperty("data");
        }
        var exported = root.Deserialize<CliChatExport>(Json) ?? throw new ArgumentException("The file has no chat export.");
        if (exported.SchemaVersion != 1 || exported.Chat == null || string.IsNullOrWhiteSpace(exported.Chat.StateId) || exported.Chat.StateId.Length > 4096)
            throw new ArgumentException("Only version-1 CLI chat JSON exports with a source identity can be imported.");
        if (exported.Recovery != null) throw new InvalidOperationException("Resolve/export the interrupted checkpoint on the source profile before importing this chat. The file was preserved.");
        if (exported.Projection == null || exported.FullTranscript == null || exported.Summaries == null || exported.MemoryTags == null ||
            new[] { exported.Projection.Count, exported.FullTranscript.Count, exported.RawHistory?.Count ?? 0, exported.Summaries.Count, exported.MemoryTags.Count }.Any(count => count > 100_000))
            throw new ArgumentException("Chat import supports at most 100,000 rows per history store.");
        exported = NormalizeImportedHistory(exported);
        foreach (var rows in new[] { exported.Projection, exported.RawHistory!, exported.Summaries, exported.MemoryTags })
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in rows)
            {
                if (row == null || Text(row, "StateId") != exported.Chat.StateId || Text(row, "Id") is not { Length: > 0 and <= 4096 } id || !ids.Add(id))
                    throw new ArgumentException("Exported history has missing, duplicate or mismatched source identities.");
            }
        }
        _ = ImportState(exported); // Validate before presenting a confirmation.
        return new(exported, project, ValidName(name ?? exported.Chat.Name ?? throw new ArgumentException("Supply a valid chat name with --name.")), Convert.ToHexString(SHA256.HashData(bytes)), path);
    }

    internal Task<CliChat> ImportChatAsync(CliChatImport review, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        CliChat? result = null;
        _database.ExecuteInTransaction((_, _) =>
        {
            token.ThrowIfCancellationRequested();
            var owner = review.Project == null ? null : ResolveCapturedProject(review.Project);
            if (owner != null && !Directory.Exists(owner.Path)) throw new DirectoryNotFoundException("The destination project's registered folder is missing.");
            var exported = review.Export; var raw = ImportState(exported);
            var state = raw.Deserialize<ConversationState>(Json)!;
            var thread = Guid.NewGuid().ToString();
            var stateId = owner == null ? "cli-import-" + thread : $"projects/{owner.Id}/{thread}.json";
            state.SessionId = thread; state.MessageId = Guid.NewGuid().ToString(); state.ProjectId = owner?.Id;
            state.Directory = owner?.Path ?? ""; state.Worktree = state.Directory; state.DisplayName = review.Name;
            state.Revision = 0; state.LastSavedAt = DateTimeOffset.UtcNow; state.FullPermissionMode = false; state.Agent = "chat";
            state.IsProcessing = false; state.StatusText = "Imported chat; inspect history and unavailable attachment references before continuing";
            var originalMessageCount = state.Messages.Count;
            CliConversationPersistence.ClosePendingTools(state.Messages, null, imported: true);
            // JSON exports carry attachment metadata, not the source profile's cache
            // or staged files. Never resolve imported paths/ids against local files.
            var normalized = JsonSerializer.SerializeToNode(state, Json)!;
            var merged = MergeRecovery(raw, normalized)!;
            SanitizeImportedAttachments(merged);
            state = merged.Deserialize<ConversationState>(Json)!;
            if (owner != null) _database.SaveThread(thread, owner.Id, review.Name, stateId, false, DateTime.UtcNow, DateTime.UtcNow);
            if (!new ConversationPersistenceService(stateId, owner?.Id).SaveStateAsync(state).GetAwaiter().GetResult()) throw new IOException("Imported chat could not be saved; no import was committed.");
            _database.Execute("UPDATE ConversationState SET State=@state WHERE Id=@id", new("@state", merged.ToJsonString()), new("@id", stateId));
            var summaryIds = exported.Summaries.ToDictionary(row => Text(row, "Id")!, _ => Guid.NewGuid().ToString(), StringComparer.Ordinal);
            foreach (var (table, rows) in new[] { ("ConversationMessages", exported.Projection), ("ConversationMessagesFull", exported.RawHistory!), ("ConversationSummaries", exported.Summaries), ("MemoryTags", exported.MemoryTags) })
            {
                // Older exports may omit full history/chapters/tags. Keep the
                // persistence-generated current projection when no rows existed.
                if (rows.Count == 0) continue;
                var schema = _database.Query($"PRAGMA table_info({table})").Select(column => (string)column["name"]!).ToHashSet(StringComparer.Ordinal);
                _database.Execute($"DELETE FROM {table} WHERE StateId=@id", new SqliteParameter("@id", stateId));
                foreach (var row in rows)
                {
                    token.ThrowIfCancellationRequested();
                    var copy = row.ToDictionary(pair => pair.Key, pair => Scalar(pair.Value), StringComparer.Ordinal);
                    copy["StateId"] = stateId;
                    copy["Id"] = table == "ConversationSummaries" ? summaryIds[Text(row, "Id")!] : Guid.NewGuid().ToString();
                    if (table == "MemoryTags")
                    {
                        var message = Text(row, "MessageId") ?? throw new ArgumentException("A memory tag has no message identity.");
                        var legacy = "legacy-summary/" + exported.Chat.StateId + "/";
                        copy["MessageId"] = summaryIds.GetValueOrDefault(message) ?? (message.StartsWith(legacy, StringComparison.Ordinal) ? "legacy-summary/" + stateId + "/" + message[legacy.Length..] : message);
                        if (Convert.ToInt64(copy.GetValueOrDefault("Score")) is < 0 or > 10) throw new ArgumentException("Memory tag scores must be between 0 and 10.");
                    }
                    if (copy.GetValueOrDefault("Attachments") is string attachments)
                    {
                        var node = JsonNode.Parse(attachments) ?? throw new ArgumentException("Invalid attachment metadata.");
                        SanitizeAttachmentArray(node); copy["Attachments"] = node.ToJsonString();
                    }
                    InsertImportedRow(table, copy, schema);
                }
            }
            if (state.Messages.Count != originalMessageCount)
            {
                // Persist the appended unknown-outcome results in both stores,
                // after restoring historical rows from the export.
                if (!new ConversationPersistenceService(stateId, owner?.Id).SaveStateAsync(state).GetAwaiter().GetResult()) throw new IOException("Interrupted tool results could not be saved; import rolled back.");
                _database.Execute("UPDATE ConversationState SET State=@state WHERE Id=@id", new("@state", merged.ToJsonString()), new("@id", stateId));
            }
            token.ThrowIfCancellationRequested();
            result = new(stateId, review.Name, owner == null ? null : thread, owner?.Id, owner?.Name, false);
        });
        SystemEvents.RaiseProjectTreeChanged();
        return Task.FromResult(result!);
    }

    private static JsonObject ImportState(CliChatExport exported)
    {
        JsonNode? node = exported.State is { ValueKind: JsonValueKind.Object } state ? JsonNode.Parse(state.GetRawText()) : null;
        if (node == null && exported.Metadata == null && exported.Projection.Count == 0 && exported.FullTranscript.Count == 0)
            node = JsonSerializer.SerializeToNode(new ConversationState(), Json);
        if (node is not JsonObject obj) throw new ArgumentException("The export has no readable saved state. Preserve it for offline recovery.");
        var typed = obj.Deserialize<ConversationState>(Json);
        if (typed?.Messages == null || typed.Messages.Count > 100_000 || typed.Messages.Any(message => message == null || message.Parts == null))
            throw new ArgumentException("The saved state contains invalid messages.");
        return obj;
    }

    private static CliChatExport NormalizeImportedHistory(CliChatExport exported)
    {
        var history = new List<Dictionary<string, object?>>(); var summaries = new List<Dictionary<string, object?>>();
        var now = DateTime.UtcNow.ToString("O");
        foreach (var row in exported.FullTranscript)
        {
            if (row == null) throw new ArgumentException("Invalid historical transcript row.");
            var origin = Text(row, "Origin");
            if (origin == "raw")
                history.Add(new() { ["Id"] = Guid.NewGuid().ToString(), ["StateId"] = exported.Chat.StateId, ["MessageIndex"] = (long)history.Count,
                    ["MessageId"] = Text(row, "MessageId") is { Length: > 0 } id ? id : Guid.NewGuid().ToString(), ["Role"] = Text(row, "Role") ?? "system",
                    ["Content"] = Text(row, "Content"), ["Parts"] = Text(row, "Parts"), ["Attachments"] = Text(row, "Attachments"), ["FirstSeenAt"] = now, ["UpdatedAt"] = now });
            else if (origin == "compressed")
                summaries.Add(new() { ["Id"] = Text(row, "MessageId") is { Length: > 0 } id ? id : Guid.NewGuid().ToString(), ["StateId"] = exported.Chat.StateId,
                    ["SummaryIndex"] = (long)summaries.Count, ["Content"] = Text(row, "Content") ?? "", ["CreatedAt"] = now });
            else throw new ArgumentException("Historical transcript rows require a supported raw/compressed origin.");
        }
        return exported with { RawHistory = exported.RawHistory ?? history, Summaries = exported.Summaries.Count == 0 ? summaries : exported.Summaries };
    }

    private void InsertImportedRow(string table, Dictionary<string, object?> row, HashSet<string> schema)
    {
        if (row.Keys.Any(key => !schema.Contains(key))) throw new ArgumentException($"The export contains unsupported {table} columns. Use a compatible CLI version.");
        var integerColumn = table switch { "ConversationSummaries" => "SummaryIndex", "MemoryTags" => "Score", _ => "MessageIndex" };
        if (!row.TryGetValue(integerColumn, out var integerValue) || integerValue is not long value || value < 0 || table == "MemoryTags" && value > 10)
            throw new ArgumentException($"The export contains an invalid {table}.{integerColumn} value.");
        if (row.Any(pair => pair.Key != integerColumn && pair.Value is not (null or string)))
            throw new ArgumentException($"The export contains invalid text values in {table}.");
        if (row.GetValueOrDefault("Parts") is string parts)
        {
            var parsedParts = JsonSerializer.Deserialize<List<Automaton.Core.Interfaces.MessagePart>>(parts, Json);
            if (parsedParts == null || parsedParts.Any(part => part == null)) throw new ArgumentException("Invalid message parts in the exported history.");
        }
        static string Quote(string key) => "\"" + key.Replace("\"", "\"\"") + "\"";
        var columns = row.Keys.ToArray();
        var values = columns.Select((key, index) => new SqliteParameter("@p" + index, row[key] ?? DBNull.Value)).ToArray();
        _database.Execute($"INSERT INTO {table} ({string.Join(',', columns.Select(Quote))}) VALUES ({string.Join(',', values.Select(value => value.ParameterName))})", values);
    }

    private static object? Scalar(object? value) => value is not JsonElement element ? value : element.ValueKind switch
    {
        JsonValueKind.Null => null, JsonValueKind.String => element.GetString(),
        JsonValueKind.Number when element.TryGetInt64(out var number) => number,
        JsonValueKind.True => 1L, JsonValueKind.False => 0L,
        _ => throw new ArgumentException("History row values must be SQLite-compatible scalar values.")
    };
    private static string? Text(IReadOnlyDictionary<string, object?> row, string key) => Scalar(row.GetValueOrDefault(key)) as string;
    private static void SanitizeImportedAttachments(JsonNode node)
    {
        if (node is JsonObject obj)
        {
            foreach (var pair in obj.ToArray())
                if (pair.Value != null)
                {
                    if (pair.Key.Equals("attachments", StringComparison.OrdinalIgnoreCase)) SanitizeAttachmentArray(pair.Value);
                    else SanitizeImportedAttachments(pair.Value);
                }
        }
        else if (node is JsonArray array) foreach (var child in array) if (child != null) SanitizeImportedAttachments(child);
    }
    private static void SanitizeAttachmentArray(JsonNode node)
    {
        if (node is not JsonArray array) throw new ArgumentException("Attachment metadata must be an array.");
        foreach (var child in array)
        {
            if (child is not JsonObject attachment) throw new ArgumentException("Invalid attachment metadata.");
            foreach (var key in attachment.Select(pair => pair.Key).Where(key => new[] { "id", "stagedPath", "base64Data", "error" }.Contains(key, StringComparer.OrdinalIgnoreCase)).ToArray()) attachment.Remove(key);
            attachment["id"] = Guid.NewGuid().ToString("N"); attachment["stagedPath"] = null; attachment["base64Data"] = null;
            attachment["error"] = "Imported attachment reference; source profile files are not included in chat JSON exports.";
        }
    }
    private static void RejectDuplicateProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in element.EnumerateObject())
            {
                if (!keys.Add(property.Name)) throw new ArgumentException("Duplicate JSON property names are not supported in chat imports.");
                RejectDuplicateProperties(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array) foreach (var child in element.EnumerateArray()) RejectDuplicateProperties(child);
    }
}
