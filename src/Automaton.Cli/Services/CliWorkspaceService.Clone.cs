using System.Text.Json;
using System.Text.Json.Nodes;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Microsoft.Data.Sqlite;

namespace Automaton.Cli.Services;

internal sealed partial class CliWorkspaceService
{
    internal Task<CliChat> CloneChatAsync(string value, string? name = null, CancellationToken token = default)
        => CloneChatAsync(ResolveChat(value), name, token);

    internal async Task<CliChat> CloneChatAsync(CliChat expected, string? name = null, CancellationToken token = default)
    {
        var source = ResolveCapturedChat(expected);
        name = ValidName(name ?? source.Name[..Math.Min(source.Name.Length, 193)] + " - copy");
        using var lease = await ConversationExecutionGate.EnterAsync(source.StateId, token);
        CliChat? result = null;
        _database.ExecuteInTransaction((_, _) =>
        {
            token.ThrowIfCancellationRequested();
            source = ResolveCapturedChat(expected);
            var owner = Projects().SingleOrDefault(project => project.Id == source.ProjectId);
            if (source.ProjectId != null && owner == null)
                throw new InvalidOperationException("The source project's registration is missing. Restore it before cloning.");
            if (HasRecoveryTable() && _database.ExecuteScalar<long>("SELECT COUNT(*) FROM CliConversationRecovery WHERE StateId=@source", new SqliteParameter("@source", source.StateId)) != 0)
                throw new InvalidOperationException("Recover the interrupted chat before cloning it.");
            var threadId = Guid.NewGuid().ToString();
            var stateId = owner == null ? $"cli-clone-{threadId}.json" : $"projects/{owner.Id}/{threadId}.json";
            var now = DateTime.UtcNow;
            var row = _database.Query("SELECT State FROM ConversationState WHERE Id=@source", new SqliteParameter("@source", source.StateId)).SingleOrDefault();
            JsonObject state;
            if (row == null)
                state = JsonSerializer.SerializeToNode(new ConversationState { ProjectId = owner?.Id, Directory = owner?.Path ?? "", Worktree = owner?.Path ?? "", Agent = "chat" }, Json)!.AsObject();
            else
                state = JsonNode.Parse((string)row["State"]!) as JsonObject ?? throw new IOException("The source chat state must be a JSON object.");
            state["sessionId"] = threadId; state["messageId"] = Guid.NewGuid().ToString();
            state["displayName"] = name; state["projectId"] = owner?.Id; state["revision"] = 0;
            state["lastSavedAt"] = now; state["isProcessing"] = false; state["statusText"] = null;
            var parameters = new[] { new SqliteParameter("@source", source.StateId), new("@target", stateId), new("@thread", threadId),
                new("@project", (object?)owner?.Id ?? DBNull.Value), new("@name", name), new("@now", now.ToString("O")), new("@state", state.ToJsonString()),
                new("@prefix", threadId + "/"), new("@legacy", "legacy-summary/" + source.StateId + "/"), new("@newLegacy", "legacy-summary/" + stateId + "/") };
            if (source.ThreadId != null)
            {
                var threadParameters = parameters.Select(parameter => new SqliteParameter(parameter.ParameterName, parameter.Value)).ToList();
                threadParameters.Add(new("@sourceThread", source.ThreadId));
                if (CopyRows("Threads", "Id=@sourceThread", new() { ["Id"] = "@thread", ["Name"] = "@name", ["StateFilePath"] = "@target",
                    ["IsArchived"] = "0", ["ArchivedAt"] = "NULL", ["CreatedAt"] = "@now", ["LastModifiedAt"] = "@now" }, threadParameters.ToArray()) != 1)
                    throw new IOException("The source thread disappeared before cloning.");
            }
            else if (owner != null) _database.SaveThread(threadId, owner.Id, name, stateId, false, now, now);

            if (row == null)
            {
                var initial = JsonSerializer.Deserialize<ConversationState>(state.ToJsonString(), Json)!;
                if (!new ConversationPersistenceService(stateId, owner?.Id).SaveStateAsync(initial).GetAwaiter().GetResult())
                    throw new IOException("The cloned chat could not be saved.");
            }
            else if (CopyRows("ConversationState", "Id=@source", new() { ["Id"] = "@target", ["ThreadId"] = "@thread", ["SessionId"] = "@thread", ["ProjectId"] = "@project",
                ["State"] = "@state", ["Revision"] = "0", ["CreatedAt"] = "@now", ["UpdatedAt"] = "@now", ["IsArchived"] = "0",
                ["ArchivedAt"] = "NULL", ["ArchivedReason"] = "NULL", ["ArchivedFromId"] = "NULL" }, parameters) != 1)
                throw new IOException("The source state disappeared before cloning.");

            foreach (var table in new[] { "ConversationMessages", "ConversationMessagesFull", "ConversationSummaries" })
            {
                token.ThrowIfCancellationRequested();
                CopyRows(table, "StateId=@source", new() { ["Id"] = "@prefix || Id", ["StateId"] = "@target" }, parameters);
            }
            CopyRows("MemoryTags", "StateId=@source", new() { ["Id"] = "@prefix || Id", ["StateId"] = "@target",
                ["MessageId"] = "CASE WHEN EXISTS (SELECT 1 FROM ConversationSummaries s WHERE s.StateId=@source AND s.Id=MemoryTags.MessageId) THEN @prefix || MessageId " +
                    "WHEN substr(MessageId,1,length(@legacy))=@legacy THEN @newLegacy || substr(MessageId,length(@legacy)+1) ELSE MessageId END" }, parameters);
            token.ThrowIfCancellationRequested();
            result = new(stateId, name, owner == null ? null : threadId, owner?.Id, owner?.Name, false);
        });
        SystemEvents.RaiseProjectTreeChanged();
        return result!;
    }

    // Copy every stored column, including metadata added by compatible schema migrations.
    // Table names and overrides are private constants; identifiers still use SQLite quoting.
    private int CopyRows(string table, string sourcePredicate, Dictionary<string, string> overrides, SqliteParameter[] parameters)
    {
        static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"") + "\"";
        var columns = _database.Query($"PRAGMA table_info({Quote(table)})").Select(row => (string)row["name"]!).ToArray();
        if (columns.Length == 0) throw new IOException($"Required conversation table '{table}' is missing.");
        var names = string.Join(",", columns.Select(Quote));
        var values = string.Join(",", columns.Select(column => overrides.GetValueOrDefault(column, Quote(column))));
        return _database.Execute($"INSERT INTO {Quote(table)} ({names}) SELECT {values} FROM {Quote(table)} WHERE {sourcePredicate}",
            parameters.Select(parameter => new SqliteParameter(parameter.ParameterName, parameter.Value)).ToArray());
    }
}
