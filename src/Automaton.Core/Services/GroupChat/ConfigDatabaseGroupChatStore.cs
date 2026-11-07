using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.Data.Sqlite;

namespace Automaton.Core.Services.GroupChat;

/// <summary>
/// Keeps group chats in <c>config.db</c>: the <c>GroupChats</c>, <c>GroupMembers</c>,
/// <c>GroupMessages</c> and <c>GroupAssignments</c> tables (MULTICHAT.md §5).
/// </summary>
/// <remarks>
/// Times are UTC round-trip strings, as in the guest invite store. Enum columns hold the
/// lower-case name, and an unknown value reads back as the safe default rather than throwing,
/// so one damaged row cannot stop a group from loading.
/// </remarks>
public sealed class ConfigDatabaseGroupChatStore : IGroupChatStore
{
    private const string GroupColumns = "Id, Name, Directory, RoundCap, CreatedUtc, UpdatedUtc";

    private const string MemberColumns =
        "Id, GroupId, Name, Kind, ProviderKey, ModelId, ReasoningEffort, Mode, Position, WorkStateId, AgentTokenHash, LastSeenUtc";

    private const string MessageColumns = "Id, GroupId, Seq, AuthorId, Kind, AssignmentId, Text, Detail, CreatedUtc";

    private const string AssignmentColumns = "Id, GroupId, MemberId, MessageId, Text, Status, StartedUtc, EndedUtc, Outcome";

    private readonly ConfigDatabase _database;

    public ConfigDatabaseGroupChatStore(ConfigDatabase database)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
    }

    public void InsertGroup(GroupChatInfo group)
    {
        if (group == null)
        {
            throw new ArgumentNullException(nameof(group));
        }

        _database.Execute(
            $"INSERT INTO GroupChats ({GroupColumns}) VALUES (@id, @name, @dir, @cap, @created, @updated);",
            new SqliteParameter("@id", group.Id),
            new SqliteParameter("@name", group.Name),
            new SqliteParameter("@dir", group.Directory),
            new SqliteParameter("@cap", group.RoundCap),
            new SqliteParameter("@created", Format(group.CreatedUtc)),
            new SqliteParameter("@updated", Format(group.UpdatedUtc)));
    }

    public void UpdateGroup(GroupChatInfo group)
    {
        if (group == null)
        {
            throw new ArgumentNullException(nameof(group));
        }

        _database.Execute(
            "UPDATE GroupChats SET Name = @name, Directory = @dir, RoundCap = @cap, UpdatedUtc = @updated WHERE Id = @id;",
            new SqliteParameter("@id", group.Id),
            new SqliteParameter("@name", group.Name),
            new SqliteParameter("@dir", group.Directory),
            new SqliteParameter("@cap", group.RoundCap),
            new SqliteParameter("@updated", Format(group.UpdatedUtc)));
    }

    public bool DeleteGroup(string groupId)
    {
        if (string.IsNullOrWhiteSpace(groupId))
        {
            return false;
        }

        var deleted = 0;
        _database.ExecuteInTransaction((_, _) =>
        {
            _database.Execute("DELETE FROM GroupMessages WHERE GroupId = @id;", new SqliteParameter("@id", groupId));
            _database.Execute("DELETE FROM GroupAssignments WHERE GroupId = @id;", new SqliteParameter("@id", groupId));
            _database.Execute("DELETE FROM GroupMembers WHERE GroupId = @id;", new SqliteParameter("@id", groupId));
            deleted = _database.Execute("DELETE FROM GroupChats WHERE Id = @id;", new SqliteParameter("@id", groupId));
        });

        return deleted == 1;
    }

    public GroupChatInfo? FindGroup(string groupId)
    {
        if (string.IsNullOrWhiteSpace(groupId))
        {
            return null;
        }

        var rows = _database.Query($"SELECT {GroupColumns} FROM GroupChats WHERE Id = @id LIMIT 1;", new SqliteParameter("@id", groupId));
        return rows.Count == 0 ? null : MapGroup(rows[0]);
    }

    public IReadOnlyList<GroupChatInfo> ListGroups()
    {
        return _database.Query($"SELECT {GroupColumns} FROM GroupChats ORDER BY CreatedUtc;").Select(MapGroup).ToList();
    }

    public void InsertMember(GroupMemberInfo member)
    {
        if (member == null)
        {
            throw new ArgumentNullException(nameof(member));
        }

        _database.Execute(
            $"INSERT INTO GroupMembers ({MemberColumns}) VALUES " +
            "(@id, @group, @name, @kind, @provider, @model, @effort, @mode, @position, @work, @token, @seen);",
            MemberParameters(member));
    }

    public void UpdateMember(GroupMemberInfo member)
    {
        if (member == null)
        {
            throw new ArgumentNullException(nameof(member));
        }

        _database.Execute(
            "UPDATE GroupMembers SET GroupId = @group, Name = @name, Kind = @kind, ProviderKey = @provider, ModelId = @model, " +
            "ReasoningEffort = @effort, Mode = @mode, Position = @position, WorkStateId = @work, AgentTokenHash = @token, " +
            "LastSeenUtc = @seen WHERE Id = @id;",
            MemberParameters(member));
    }

    public bool DeleteMember(string memberId)
    {
        if (string.IsNullOrWhiteSpace(memberId))
        {
            return false;
        }

        return _database.Execute("DELETE FROM GroupMembers WHERE Id = @id;", new SqliteParameter("@id", memberId)) == 1;
    }

    public GroupMemberInfo? FindMember(string memberId) => FindMemberBy("Id", memberId);

    public GroupMemberInfo? FindMemberByTokenHash(string tokenHash) => FindMemberBy("AgentTokenHash", tokenHash);

    public IReadOnlyList<GroupMemberInfo> ListMembers(string groupId)
    {
        if (string.IsNullOrWhiteSpace(groupId))
        {
            return Array.Empty<GroupMemberInfo>();
        }

        return _database
            .Query($"SELECT {MemberColumns} FROM GroupMembers WHERE GroupId = @group ORDER BY Position, Name;",
                new SqliteParameter("@group", groupId))
            .Select(MapMember)
            .ToList();
    }

    public void TouchMember(string memberId, DateTimeOffset seenUtc)
    {
        if (string.IsNullOrWhiteSpace(memberId))
        {
            return;
        }

        _database.Execute(
            "UPDATE GroupMembers SET LastSeenUtc = @seen WHERE Id = @id;",
            new SqliteParameter("@seen", Format(seenUtc)),
            new SqliteParameter("@id", memberId));
    }

    public GroupMessageInfo AppendMessage(string groupId, string authorId, GroupMessageKind kind, string? assignmentId, string text, string? detail, DateTimeOffset createdUtc)
    {
        if (string.IsNullOrWhiteSpace(groupId))
        {
            throw new ArgumentException("A message needs its group.", nameof(groupId));
        }

        if (string.IsNullOrWhiteSpace(authorId))
        {
            throw new ArgumentException("A message needs its author.", nameof(authorId));
        }

        var id = Guid.NewGuid().ToString("N");
        long seq = 0;

        // The next number is taken inside the INSERT itself, and the read-back joins the same
        // transaction, so two writers can never be handed one Seq.
        _database.ExecuteInTransaction((_, _) =>
        {
            _database.Execute(
                $"INSERT INTO GroupMessages ({MessageColumns}) VALUES " +
                "(@id, @group, (SELECT COALESCE(MAX(Seq), 0) + 1 FROM GroupMessages WHERE GroupId = @group), " +
                "@author, @kind, @assignment, @text, @detail, @created);",
                new SqliteParameter("@id", id),
                new SqliteParameter("@group", groupId),
                new SqliteParameter("@author", authorId),
                new SqliteParameter("@kind", KindName(kind)),
                new SqliteParameter("@assignment", (object?)assignmentId ?? DBNull.Value),
                new SqliteParameter("@text", text ?? string.Empty),
                new SqliteParameter("@detail", (object?)detail ?? DBNull.Value),
                new SqliteParameter("@created", Format(createdUtc)));

            seq = _database.ExecuteScalar<long>("SELECT Seq FROM GroupMessages WHERE Id = @id;", new SqliteParameter("@id", id));
        });

        return new GroupMessageInfo(id, groupId, seq, authorId, kind, assignmentId, text ?? string.Empty, detail, createdUtc);
    }

    public void UpdateMessage(string messageId, GroupMessageKind kind, string text, string? detail)
    {
        if (string.IsNullOrWhiteSpace(messageId))
        {
            return;
        }

        _database.Execute(
            "UPDATE GroupMessages SET Kind = @kind, Text = @text, Detail = @detail WHERE Id = @id;",
            new SqliteParameter("@kind", KindName(kind)),
            new SqliteParameter("@text", text ?? string.Empty),
            new SqliteParameter("@detail", (object?)detail ?? DBNull.Value),
            new SqliteParameter("@id", messageId));
    }

    public IReadOnlyList<GroupMessageInfo> ListMessagesAfter(string groupId, long afterSeq, int limit)
    {
        if (string.IsNullOrWhiteSpace(groupId) || limit <= 0)
        {
            return Array.Empty<GroupMessageInfo>();
        }

        return _database
            .Query($"SELECT {MessageColumns} FROM GroupMessages WHERE GroupId = @group AND Seq > @after ORDER BY Seq LIMIT @limit;",
                new SqliteParameter("@group", groupId),
                new SqliteParameter("@after", afterSeq),
                new SqliteParameter("@limit", limit))
            .Select(MapMessage)
            .ToList();
    }

    public IReadOnlyList<GroupMessageInfo> ListLatestMessages(string groupId, int limit)
    {
        if (string.IsNullOrWhiteSpace(groupId) || limit <= 0)
        {
            return Array.Empty<GroupMessageInfo>();
        }

        var newestFirst = _database
            .Query($"SELECT {MessageColumns} FROM GroupMessages WHERE GroupId = @group ORDER BY Seq DESC LIMIT @limit;",
                new SqliteParameter("@group", groupId),
                new SqliteParameter("@limit", limit))
            .Select(MapMessage)
            .ToList();

        newestFirst.Reverse();
        return newestFirst;
    }

    public long LatestSeq(string groupId)
    {
        if (string.IsNullOrWhiteSpace(groupId))
        {
            return 0;
        }

        return _database.ExecuteScalar<long>(
            "SELECT COALESCE(MAX(Seq), 0) FROM GroupMessages WHERE GroupId = @group;",
            new SqliteParameter("@group", groupId));
    }

    public void InsertAssignment(GroupAssignmentInfo assignment)
    {
        if (assignment == null)
        {
            throw new ArgumentNullException(nameof(assignment));
        }

        _database.Execute(
            $"INSERT INTO GroupAssignments ({AssignmentColumns}) VALUES " +
            "(@id, @group, @member, @message, @text, @status, @started, @ended, @outcome);",
            new SqliteParameter("@id", assignment.Id),
            new SqliteParameter("@group", assignment.GroupId),
            new SqliteParameter("@member", assignment.MemberId),
            new SqliteParameter("@message", assignment.MessageId),
            new SqliteParameter("@text", assignment.Text),
            new SqliteParameter("@status", StatusName(assignment.Status)),
            new SqliteParameter("@started", Format(assignment.StartedUtc)),
            new SqliteParameter("@ended", (object?)FormatOrNull(assignment.EndedUtc) ?? DBNull.Value),
            new SqliteParameter("@outcome", (object?)assignment.Outcome ?? DBNull.Value));
    }

    public bool EndAssignment(string assignmentId, GroupAssignmentStatus status, DateTimeOffset endedUtc, string? outcome)
    {
        if (string.IsNullOrWhiteSpace(assignmentId))
        {
            return false;
        }

        // Conditional, so a Stop and a natural finish racing each other end it exactly once.
        return _database.Execute(
            "UPDATE GroupAssignments SET Status = @status, EndedUtc = @ended, Outcome = @outcome WHERE Id = @id AND Status = 'running';",
            new SqliteParameter("@status", StatusName(status)),
            new SqliteParameter("@ended", Format(endedUtc)),
            new SqliteParameter("@outcome", (object?)outcome ?? DBNull.Value),
            new SqliteParameter("@id", assignmentId)) == 1;
    }

    public GroupAssignmentInfo? FindAssignment(string assignmentId)
    {
        if (string.IsNullOrWhiteSpace(assignmentId))
        {
            return null;
        }

        var rows = _database.Query($"SELECT {AssignmentColumns} FROM GroupAssignments WHERE Id = @id LIMIT 1;", new SqliteParameter("@id", assignmentId));
        return rows.Count == 0 ? null : MapAssignment(rows[0]);
    }

    public IReadOnlyList<GroupAssignmentInfo> ListRunningAssignments(string groupId)
    {
        if (string.IsNullOrWhiteSpace(groupId))
        {
            return Array.Empty<GroupAssignmentInfo>();
        }

        return _database
            .Query($"SELECT {AssignmentColumns} FROM GroupAssignments WHERE GroupId = @group AND Status = 'running' ORDER BY StartedUtc;",
                new SqliteParameter("@group", groupId))
            .Select(MapAssignment)
            .ToList();
    }

    public int InterruptRunningAssignments(DateTimeOffset endedUtc)
    {
        return _database.Execute(
            "UPDATE GroupAssignments SET Status = 'interrupted', EndedUtc = @ended, " +
            "Outcome = COALESCE(Outcome, 'Automaton stopped while this was running.') WHERE Status = 'running';",
            new SqliteParameter("@ended", Format(endedUtc)));
    }

    private GroupMemberInfo? FindMemberBy(string column, string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var rows = _database.Query($"SELECT {MemberColumns} FROM GroupMembers WHERE {column} = @value LIMIT 1;", new SqliteParameter("@value", value));
        return rows.Count == 0 ? null : MapMember(rows[0]);
    }

    private static SqliteParameter[] MemberParameters(GroupMemberInfo member) =>
    [
        new SqliteParameter("@id", member.Id),
        new SqliteParameter("@group", member.GroupId),
        new SqliteParameter("@name", member.Name),
        new SqliteParameter("@kind", member.Kind == GroupMemberKind.Agent ? "agent" : "model"),
        new SqliteParameter("@provider", (object?)member.ProviderKey ?? DBNull.Value),
        new SqliteParameter("@model", (object?)member.ModelId ?? DBNull.Value),
        new SqliteParameter("@effort", (object?)member.ReasoningEffort ?? DBNull.Value),
        new SqliteParameter("@mode", member.Mode == GroupMemberMode.Quiet ? "quiet" : "chat"),
        new SqliteParameter("@position", member.Position),
        new SqliteParameter("@work", (object?)member.WorkStateId ?? DBNull.Value),
        new SqliteParameter("@token", (object?)member.AgentTokenHash ?? DBNull.Value),
        new SqliteParameter("@seen", (object?)FormatOrNull(member.LastSeenUtc) ?? DBNull.Value)
    ];

    private static GroupChatInfo MapGroup(IReadOnlyDictionary<string, object?> row) => new(
        Text(row, "Id") ?? string.Empty,
        Text(row, "Name") ?? "Group",
        Text(row, "Directory") ?? string.Empty,
        (int)Math.Clamp(Number(row, "RoundCap"), 1, GroupChatLimits.MaxRoundCap),
        Parse(row, "CreatedUtc") ?? DateTimeOffset.MinValue,
        Parse(row, "UpdatedUtc") ?? DateTimeOffset.MinValue);

    private static GroupMemberInfo MapMember(IReadOnlyDictionary<string, object?> row) => new(
        Text(row, "Id") ?? string.Empty,
        Text(row, "GroupId") ?? string.Empty,
        Text(row, "Name") ?? "Member",
        string.Equals(Text(row, "Kind"), "agent", StringComparison.OrdinalIgnoreCase) ? GroupMemberKind.Agent : GroupMemberKind.Model,
        Text(row, "ProviderKey"),
        Text(row, "ModelId"),
        Text(row, "ReasoningEffort"),
        string.Equals(Text(row, "Mode"), "quiet", StringComparison.OrdinalIgnoreCase) ? GroupMemberMode.Quiet : GroupMemberMode.Chat,
        (int)Number(row, "Position"),
        Text(row, "WorkStateId"),
        Text(row, "AgentTokenHash"),
        Parse(row, "LastSeenUtc"));

    private static GroupMessageInfo MapMessage(IReadOnlyDictionary<string, object?> row) => new(
        Text(row, "Id") ?? string.Empty,
        Text(row, "GroupId") ?? string.Empty,
        Number(row, "Seq"),
        Text(row, "AuthorId") ?? GroupAuthors.System,
        ParseKind(Text(row, "Kind")),
        Text(row, "AssignmentId"),
        Text(row, "Text") ?? string.Empty,
        Text(row, "Detail"),
        Parse(row, "CreatedUtc") ?? DateTimeOffset.MinValue);

    private static GroupAssignmentInfo MapAssignment(IReadOnlyDictionary<string, object?> row) => new(
        Text(row, "Id") ?? string.Empty,
        Text(row, "GroupId") ?? string.Empty,
        Text(row, "MemberId") ?? string.Empty,
        Text(row, "MessageId") ?? string.Empty,
        Text(row, "Text") ?? string.Empty,
        ParseStatus(Text(row, "Status")),
        Parse(row, "StartedUtc") ?? DateTimeOffset.MinValue,
        Parse(row, "EndedUtc"),
        Text(row, "Outcome"));

    public static string KindName(GroupMessageKind kind) => kind.ToString().ToLowerInvariant();

    public static GroupMessageKind ParseKind(string? value) =>
        Enum.TryParse<GroupMessageKind>(value, ignoreCase: true, out var kind) ? kind : GroupMessageKind.System;

    public static string StatusName(GroupAssignmentStatus status) => status.ToString().ToLowerInvariant();

    // An unreadable status reads as interrupted: never as running, which would make a
    // member look Busy forever.
    public static GroupAssignmentStatus ParseStatus(string? value) =>
        Enum.TryParse<GroupAssignmentStatus>(value, ignoreCase: true, out var status) ? status : GroupAssignmentStatus.Interrupted;

    private static string? Text(IReadOnlyDictionary<string, object?> row, string column) =>
        row.TryGetValue(column, out var value) ? value as string : null;

    private static long Number(IReadOnlyDictionary<string, object?> row, string column) =>
        row.TryGetValue(column, out var value) && value is not null
            ? Convert.ToInt64(value, CultureInfo.InvariantCulture)
            : 0;

    private static DateTimeOffset? Parse(IReadOnlyDictionary<string, object?> row, string column) =>
        DateTimeOffset.TryParse(Text(row, column), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : null;

    private static string Format(DateTimeOffset value) => value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static string? FormatOrNull(DateTimeOffset? value) => value is null ? null : Format(value.Value);
}
