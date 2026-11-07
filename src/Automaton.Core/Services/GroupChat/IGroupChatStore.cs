using System;
using System.Collections.Generic;

namespace Automaton.Core.Services.GroupChat;

/// <summary>
/// Where groups, members, channel messages and assignments are kept (MULTICHAT.md §5).
/// The default is <see cref="ConfigDatabaseGroupChatStore"/>.
/// </summary>
public interface IGroupChatStore
{
    void InsertGroup(GroupChatInfo group);

    void UpdateGroup(GroupChatInfo group);

    /// <summary>Deletes the group with its members, messages and assignments.</summary>
    bool DeleteGroup(string groupId);

    GroupChatInfo? FindGroup(string groupId);

    IReadOnlyList<GroupChatInfo> ListGroups();

    void InsertMember(GroupMemberInfo member);

    void UpdateMember(GroupMemberInfo member);

    bool DeleteMember(string memberId);

    GroupMemberInfo? FindMember(string memberId);

    GroupMemberInfo? FindMemberByTokenHash(string tokenHash);

    /// <summary>The group's members in roster order.</summary>
    IReadOnlyList<GroupMemberInfo> ListMembers(string groupId);

    void TouchMember(string memberId, DateTimeOffset seenUtc);

    /// <summary>
    /// Adds a message and gives it the group's next <c>Seq</c>, in one transaction so two
    /// writers can never take the same number. Returns the message as stored.
    /// </summary>
    GroupMessageInfo AppendMessage(string groupId, string authorId, GroupMessageKind kind, string? assignmentId, string text, string? detail, DateTimeOffset createdUtc);

    /// <summary>
    /// Rewrites a stored message, for a work line that grew while it streamed or a tool line
    /// whose result arrived. Its Seq and author never change.
    /// </summary>
    void UpdateMessage(string messageId, GroupMessageKind kind, string text, string? detail);

    /// <summary>Messages after <paramref name="afterSeq"/>, oldest first, at most <paramref name="limit"/>.</summary>
    IReadOnlyList<GroupMessageInfo> ListMessagesAfter(string groupId, long afterSeq, int limit);

    /// <summary>The newest <paramref name="limit"/> messages, oldest first.</summary>
    IReadOnlyList<GroupMessageInfo> ListLatestMessages(string groupId, int limit);

    /// <summary>The group's highest <c>Seq</c>, or 0 when it has no messages.</summary>
    long LatestSeq(string groupId);

    void InsertAssignment(GroupAssignmentInfo assignment);

    /// <summary>Ends an assignment. False when it was not running (it already ended).</summary>
    bool EndAssignment(string assignmentId, GroupAssignmentStatus status, DateTimeOffset endedUtc, string? outcome);

    GroupAssignmentInfo? FindAssignment(string assignmentId);

    IReadOnlyList<GroupAssignmentInfo> ListRunningAssignments(string groupId);

    /// <summary>
    /// Marks every assignment still running as interrupted. Called once at startup: nothing
    /// can be running before this process started any.
    /// </summary>
    int InterruptRunningAssignments(DateTimeOffset endedUtc);
}
