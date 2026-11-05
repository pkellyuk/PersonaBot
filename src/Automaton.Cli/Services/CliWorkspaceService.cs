using System.Text.Json;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Microsoft.Data.Sqlite;

namespace Automaton.Cli.Services;

internal sealed record CliProject(string Id, string Name, string Path);
internal sealed record CliChat(string StateId, string Name, string? ThreadId, string? ProjectId, string? ProjectName, bool Archived);
internal sealed record CliChatExport(int SchemaVersion, CliChat Chat, IReadOnlyDictionary<string, object?>? Metadata,
    JsonElement? State, IReadOnlyList<Dictionary<string, object?>> Projection,
    IReadOnlyList<Dictionary<string, object?>> FullTranscript, IReadOnlyDictionary<string, object?>? Recovery)
{
    public IReadOnlyList<Dictionary<string, object?>> Summaries { get; init; } = [];
    public IReadOnlyList<Dictionary<string, object?>> MemoryTags { get; init; } = [];
    public IReadOnlyList<Dictionary<string, object?>>? RawHistory { get; init; }
}

/// <summary>Local workspace operations shared by command and terminal entry points.</summary>
internal sealed partial class CliWorkspaceService
{
    private readonly ConfigDatabase _database = ConfigDatabase.Instance;
    private readonly ChatThreadCommands _threads = ChatThreadCommands.Default;

    internal IReadOnlyList<CliProject> Projects() => _database.GetAllProjects()
        .Select(row => new CliProject((string)row["Id"]!, (string)row["Name"]!, (string)row["Path"]!)).ToList();

    internal CliProject ResolveProject(string value)
    {
        var projects = Projects();
        var exact = projects.FirstOrDefault(project => project.Id == value);
        if (exact != null) return exact;
        var named = projects.Where(project => string.Equals(project.Name, value, StringComparison.OrdinalIgnoreCase)).ToList();
        return named.Count switch
        {
            1 => named[0], 0 => throw new ArgumentException($"Project '{value}' was not found. Use 'project list'."),
            _ => throw new ArgumentException($"Project name '{value}' is ambiguous. Use its exact id.")
        };
    }

    internal CliProject AddProject(string folder, string? name = null)
    {
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (!Directory.Exists(path)) throw new ArgumentException("The project folder must already exist.");
        var duplicate = Projects().FirstOrDefault(project => string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(project.Path)), path,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
        if (duplicate != null) return duplicate;
        name = ValidName(name ?? (new DirectoryInfo(path).Name is { Length: > 0 } leaf ? leaf : path));
        var project = new CliProject(Guid.NewGuid().ToString(), name, path);
        _database.SaveProject(project.Id, project.Name, project.Path);
        SystemEvents.RaiseProjectTreeChanged();
        return project;
    }

    internal CliProject RenameProject(string value, string name) => RenameProject(ResolveProject(value), name);

    internal CliProject RenameProject(CliProject expected, string name)
    {
        var project = ResolveCapturedProject(expected);
        name = ValidName(name);
        if (_database.Execute("UPDATE Projects SET Name=@name, UpdatedAt=@time WHERE Id=@id", new("@name", name),
            new("@time", DateTime.UtcNow.ToString("O")), new("@id", project.Id)) != 1)
            throw new IOException("The project changed before it could be renamed.");
        SystemEvents.RaiseProjectTreeChanged();
        return project with { Name = name };
    }

    internal void RemoveEmptyProject(string value) => RemoveEmptyProject(ResolveProject(value));

    internal void RemoveEmptyProject(CliProject expected)
    {
        var project = ResolveCapturedProject(expected);
        _database.ExecuteInTransaction((_, _) =>
        {
            var count = _database.ExecuteScalar<long>("""
                SELECT (SELECT COUNT(*) FROM ProjectFiles WHERE ProjectId=@id) +
                    (SELECT COUNT(*) FROM ProjectTools WHERE ProjectId=@id) +
                    (SELECT COUNT(*) FROM Threads WHERE ProjectId=@id) +
                    (SELECT COUNT(*) FROM Goals WHERE ProjectId=@id) +
                    (SELECT COUNT(*) FROM ConversationState WHERE ProjectId=@id)
                """, new SqliteParameter("@id", project.Id));
            if (count != 0) throw new InvalidOperationException("This project contains chats or goals. Export/delete its data explicitly before unregistering it.");
            _database.DeleteProject(project.Id);
        });
        SystemEvents.RaiseProjectTreeChanged();
    }

    internal IReadOnlyList<CliChat> Chats(bool includeArchived = false, string? project = null)
    {
        var projectId = project == null ? null : ResolveProject(project).Id;
        var threads = _threads.List(includeArchived, project: projectId).Select(thread =>
            new CliChat(thread.StateId, thread.Name, thread.ThreadId, thread.ProjectId, thread.ProjectName, thread.IsArchived)).ToList();
        var allThreadStates = _database.GetAllThreads(includeArchived: true).Select(row => row["StateFilePath"] as string).ToHashSet();
        var projects = Projects().ToDictionary(item => item.Id);
        foreach (var row in _database.Query("""
            SELECT Id, ProjectId, IsArchived,
                CASE WHEN json_valid(State) THEN json_extract(State, '$.displayName') ELSE NULL END AS DisplayName
            FROM ConversationState ORDER BY UpdatedAt DESC
            """))
        {
            var id = (string)row["Id"]!;
            if (allThreadStates.Contains(id)) continue;
            var owner = row["ProjectId"] as string;
            if (projectId != null && owner != projectId) continue;
            var archived = Convert.ToInt64(row["IsArchived"] ?? 0) != 0;
            if (!includeArchived && archived) continue;
            var display = row["DisplayName"] as string;
            threads.Add(new(id, string.IsNullOrWhiteSpace(display) ? id : display, null, owner,
                owner != null && projects.TryGetValue(owner, out var owned) ? owned.Name : null, archived));
        }
        if (HasRecoveryTable())
        {
            var known = threads.Select(chat => chat.StateId).Concat(allThreadStates).ToHashSet();
            foreach (var row in _database.Query($"""
                SELECT r.StateId,
                    CASE WHEN length(CAST(r.Snapshot AS BLOB)) <= {RecoveryBytes} AND json_valid(r.Snapshot)
                        THEN COALESCE(json_extract(r.Snapshot,'$.projectId'),json_extract(r.Snapshot,'$.ProjectId')) END AS ProjectId,
                    CASE WHEN length(CAST(r.Snapshot AS BLOB)) <= {RecoveryBytes} AND json_valid(r.Snapshot)
                        THEN substr(COALESCE(json_extract(r.Snapshot,'$.displayName'),json_extract(r.Snapshot,'$.DisplayName')),1,200) END AS DisplayName
                FROM CliConversationRecovery r
                WHERE NOT EXISTS (SELECT 1 FROM Threads t WHERE t.StateFilePath=r.StateId)
                  AND NOT EXISTS (SELECT 1 FROM ConversationState s WHERE s.Id=r.StateId)
                """))
            {
                var id = (string)row["StateId"]!;
                if (known.Contains(id)) continue;
                var ownerId = row["ProjectId"] as string;
                if (projectId != null && ownerId != projectId) continue;
                threads.Add(new(id, row["DisplayName"] as string ?? id, null, ownerId,
                    ownerId != null && projects.TryGetValue(ownerId, out var owner) ? owner.Name : null, false));
            }
        }
        return threads;
    }

    internal CliChat ResolveChat(string value, string? project = null)
    {
        var chats = Chats(includeArchived: true, project);
        var exact = chats.Where(chat => chat.StateId == value || chat.ThreadId == value).ToList();
        if (exact.Count == 1) return exact[0];
        if (exact.Count > 1) throw new ArgumentException("Multiple chat rows refer to that identity. Resolve the duplicate before modifying it.");
        var names = chats.Where(chat => string.Equals(chat.Name, value, StringComparison.OrdinalIgnoreCase)).ToList();
        return names.Count switch
        {
            1 => names[0], 0 => throw new ArgumentException($"Chat '{value}' was not found. Use 'chat list --all'."),
            _ => throw new ArgumentException($"Chat name '{value}' is ambiguous. Use its exact thread or state id.")
        };
    }

    internal Task<CliChat> CreateChatAsync(string project, string? name = null, CancellationToken token = default)
        => CreateChatAsync(ResolveProject(project), name, token);

    internal async Task<CliChat> CreateChatAsync(CliProject expected, string? name = null, CancellationToken token = default)
    {
        var owner = ResolveCapturedProject(expected);
        if (!Directory.Exists(owner.Path)) throw new DirectoryNotFoundException("The project's registered folder is missing.");
        name = ValidName(name ?? "New Chat");
        var threadId = Guid.NewGuid().ToString();
        var stateId = $"projects/{owner.Id}/{threadId}.json"; // database identity; no file is created
        using var lease = await ConversationExecutionGate.EnterAsync(stateId, token);
        var state = new ConversationState { SessionId = threadId, ProjectId = owner.Id, Directory = owner.Path,
            Worktree = owner.Path, DisplayName = name, Agent = "chat" };
        _database.ExecuteInTransaction((_, _) =>
        {
            ResolveCapturedProject(expected);
            var now = DateTime.UtcNow;
            _database.SaveThread(threadId, owner.Id, name, stateId, false, now, now);
            if (!new ConversationPersistenceService(stateId, owner.Id).SaveStateAsync(state).GetAwaiter().GetResult())
                throw new IOException("The new chat could not be saved. Its creation was rolled back.");
        });
        SystemEvents.RaiseProjectTreeChanged();
        return new(stateId, name, threadId, owner.Id, owner.Name, false);
    }

    internal Task<CliChat> RenameChatAsync(string value, string name, CancellationToken token = default)
        => RenameChatAsync(ResolveChat(value), name, token);

    internal async Task<CliChat> RenameChatAsync(CliChat expected, string name, CancellationToken token = default)
    {
        var chat = ResolveCapturedChat(expected);
        name = ValidName(name);
        using var gate = await ConversationExecutionGate.EnterAsync(chat.StateId, token);
        chat = ResolveCapturedChat(expected);
        if (chat.ThreadId != null) _threads.Rename(ResolveCapturedThread(chat), name);
        else
        {
            _database.ExecuteInTransaction((_, _) =>
            {
                var row = _database.Query("SELECT State, Revision FROM ConversationState WHERE Id=@id", new SqliteParameter("@id", chat.StateId)).FirstOrDefault()
                    ?? throw new InvalidOperationException("Recover the unfinished chat before renaming it.");
                var state = System.Text.Json.Nodes.JsonNode.Parse((string)row["State"]!) ?? throw new IOException("The saved chat is unreadable.");
                state["displayName"] = name;
                state["revision"] = Convert.ToInt64(row["Revision"]) + 1;
                _database.Execute("UPDATE ConversationState SET State=@state, Revision=Revision+1, UpdatedAt=@time WHERE Id=@id",
                    new("@state", state.ToJsonString()), new("@time", DateTime.UtcNow.ToString("O")), new("@id", chat.StateId));
            });
            SystemEvents.RaiseProjectTreeChanged();
        }
        return ResolveCapturedChat(chat);
    }

    internal Task<CliChat> SetArchivedAsync(string value, bool archived, CancellationToken token = default)
        => SetArchivedAsync(ResolveChat(value), archived, token);

    internal async Task<CliChat> SetArchivedAsync(CliChat expected, bool archived, CancellationToken token = default)
    {
        var chat = ResolveCapturedChat(expected);
        using var gate = await ConversationExecutionGate.EnterAsync(chat.StateId, token);
        chat = ResolveCapturedChat(expected);
        if (chat.ThreadId != null) _threads.SetArchived(ResolveCapturedThread(chat), archived);
        else
        {
            if (_database.Execute("UPDATE ConversationState SET IsArchived=@archived, ArchivedAt=@time, Revision=Revision+1 WHERE Id=@id",
                new("@archived", archived ? 1 : 0), new("@time", archived ? DateTime.UtcNow.ToString("O") : DBNull.Value), new("@id", chat.StateId)) != 1)
                throw new InvalidOperationException("Recover the unfinished chat before archiving it.");
            SystemEvents.RaiseProjectTreeChanged();
        }
        return ResolveCapturedChat(chat);
    }

    internal Task DeleteChatAsync(string value, CancellationToken token = default) => DeleteChatAsync(ResolveChat(value), token);

    internal async Task DeleteChatAsync(CliChat expected, CancellationToken token = default)
    {
        var chat = ResolveCapturedChat(expected);
        using var gate = await ConversationExecutionGate.EnterAsync(chat.StateId, token);
        _database.ExecuteInTransaction((_, _) =>
        {
            chat = ResolveCapturedChat(expected);
            // The CLI journal is deliberately outside Core's shared schema.
            if (_database.ExecuteScalar<long>("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='CliConversationRecovery'") != 0)
                _database.Execute("DELETE FROM CliConversationRecovery WHERE StateId=@id OR StateId IN (SELECT Id FROM ConversationState WHERE ArchivedFromId=@id)", new SqliteParameter("@id", chat.StateId));
            if (_database.ExecuteScalar<long>("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='CliRecoveryArchives'") != 0)
                _database.Execute("DELETE FROM CliRecoveryArchives WHERE StateId=@id OR StateId IN (SELECT Id FROM ConversationState WHERE ArchivedFromId=@id)", new SqliteParameter("@id", chat.StateId));
            new ConversationPersistenceService(chat.StateId, chat.ProjectId).DeleteStateAndArchives();
            if (chat.ThreadId != null) _database.DeleteThread(chat.ThreadId);
        });
        if (chat.ThreadId != null && chat.ProjectId != null)
            SystemEvents.RaiseRemoteThreadRemoved(new(chat.ProjectId, chat.ThreadId));
        SystemEvents.RaiseProjectTreeChanged();
    }

    internal CliChatExport Export(string value) => Export(ResolveChat(value));

    internal CliChatExport Export(CliChat expected)
    {
        CliChatExport? export = null;
        _database.ExecuteInTransaction((_, _) =>
        {
            var chat = ResolveCapturedChat(expected);
            var metadata = _database.Query("SELECT * FROM ConversationState WHERE Id=@id", new SqliteParameter("@id", chat.StateId)).FirstOrDefault();
            JsonElement? state = null;
            if (metadata?["State"] is string json)
            {
                try { state = JsonSerializer.Deserialize<JsonElement>(json); }
                catch (JsonException) { } // raw State remains available in metadata
            }
            Dictionary<string, object?>? recovery = null;
            if (_database.ExecuteScalar<long>("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='CliConversationRecovery'") != 0)
                recovery = _database.Query("SELECT * FROM CliConversationRecovery WHERE StateId=@id", new SqliteParameter("@id", chat.StateId)).FirstOrDefault();
            export = new(1, chat, metadata, state,
                _database.Query("SELECT * FROM ConversationMessages WHERE StateId=@id ORDER BY MessageIndex", new SqliteParameter("@id", chat.StateId)),
                _database.LoadFullTranscript(chat.StateId), recovery)
            {
                Summaries = _database.Query("SELECT * FROM ConversationSummaries WHERE StateId=@id ORDER BY SummaryIndex", new SqliteParameter("@id", chat.StateId)),
                RawHistory = _database.Query("SELECT * FROM ConversationMessagesFull WHERE StateId=@id ORDER BY MessageIndex", new SqliteParameter("@id", chat.StateId)),
                MemoryTags = _database.Query("SELECT * FROM MemoryTags WHERE StateId=@id ORDER BY TaggedAt,Id", new SqliteParameter("@id", chat.StateId))
            };
        });
        return export!;
    }

    internal Task ExportToFileAsync(string value, string path, CancellationToken token) => ExportToFileAsync(ResolveChat(value), path, token);

    internal async Task ExportToFileAsync(CliChat expected, string path, CancellationToken token)
    {
        path = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(path)!;
        if (!Directory.Exists(directory)) throw new DirectoryNotFoundException("The export folder must already exist.");
        if (File.Exists(path)) throw new IOException("The export file already exists. Choose a new file.");
        var snapshot = Export(expected);
        var temporary = Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                await JsonSerializer.SerializeAsync(file, snapshot, new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase }, token);
                await file.FlushAsync(token);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: false);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private CliProject ResolveCapturedProject(CliProject expected) => Projects().SingleOrDefault(project => project.Id == expected.Id && project.Path == expected.Path)
        ?? throw new InvalidOperationException("The selected project changed or was removed. Refresh before trying again.");

    private CliChat ResolveCapturedChat(CliChat expected) => Chats(true).SingleOrDefault(chat =>
        chat.StateId == expected.StateId && chat.ThreadId == expected.ThreadId && chat.ProjectId == expected.ProjectId)
        ?? throw new InvalidOperationException("The selected chat changed or was removed. Refresh before trying again.");

    private ChatThreadSummary ResolveCapturedThread(CliChat chat)
    {
        var thread = _threads.Resolve(chat.ThreadId!);
        if (thread.ThreadId != chat.ThreadId || thread.StateId != chat.StateId || thread.ProjectId != chat.ProjectId)
            throw new InvalidOperationException("The selected chat changed or was removed. Refresh before trying again.");
        return thread;
    }

    private static string ValidName(string name)
    {
        name = name.Trim();
        if (name.Length == 0 || name.Length > 200 || name.Any(char.IsControl)) throw new ArgumentException("Use a name of 1–200 characters without control characters.");
        return name;
    }
    private bool HasRecoveryTable() => _database.ExecuteScalar<long>("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='CliConversationRecovery'") != 0;
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true };
}
