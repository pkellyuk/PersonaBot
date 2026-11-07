using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Automaton.Core.Services.GroupChat;

/// <summary>What an agent's <c>group_wait</c> returns (MULTICHAT.md §6.2).</summary>
/// <param name="YourTurn"><c>none</c>, <c>reply</c> (a turn in a round) or <c>assignment</c> (new work).</param>
/// <param name="Round">The round, when it is the agent's turn.</param>
/// <param name="MayPass">False when Operator asked it directly and it must answer.</param>
/// <param name="TurnNote">What the turn asks of it, as a model member would be told.</param>
/// <param name="Assignment">Its running assignment, if it has one, on every wait.</param>
public sealed record GroupAgentWaitResult(
    IReadOnlyList<GroupMessageInfo> Messages,
    long LatestSeq,
    string YourTurn,
    int? Round,
    bool MayPass,
    string? TurnNote,
    GroupAssignmentInfo? Assignment);

/// <summary>Accepted, or refused with a reason the agent is told.</summary>
public readonly record struct GroupAgentResult(bool Ok, string? Reason, GroupMessageInfo? Message)
{
    public static GroupAgentResult Done(GroupMessageInfo? message = null) => new(true, null, message);

    public static GroupAgentResult Refused(string reason) => new(false, reason, null);
}

public sealed partial class GroupChatService
{
    public const string TurnNone = "none";
    public const string TurnReply = "reply";
    public const string TurnAssignment = "assignment";

    /// <summary>
    /// The agent member a bearer token belongs to, marked as seen; null for an unknown token.
    /// The token alone decides who is speaking, so an agent can never post as anyone else.
    /// </summary>
    public GroupMemberInfo? AuthenticateAgent(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            AutomatonDebug.LogWarning("[GROUPMCP] GroupChatService.AuthenticateAgent: no token");
            return null;
        }

        var member = _store.FindMemberByTokenHash(HashToken(token.Trim()));
        if (member == null || member.Kind != GroupMemberKind.Agent)
        {
            AutomatonDebug.LogWarning("[GROUPMCP] GroupChatService.AuthenticateAgent: unknown token");
            return null;
        }

        var now = _clock();
        var wasAway = member.LastSeenUtc == null || now - member.LastSeenUtc.Value > AgentPresenceWindow;
        _store.TouchMember(member.Id, now);
        member = member with { LastSeenUtc = now };
        if (wasAway)
        {
            AutomatonDebug.Log($"[GROUPMCP] GroupChatService.AuthenticateAgent: {member.Name} connected");
            RaiseMembersChanged(member.GroupId);
        }

        return member;
    }

    /// <summary>True when an agent was seen recently enough to be given turns.</summary>
    public bool IsAgentPresent(GroupMemberInfo member)
    {
        if (member == null)
        {
            throw new ArgumentNullException(nameof(member));
        }

        return member.Kind == GroupMemberKind.Agent && member.LastSeenUtc != null && _clock() - member.LastSeenUtc.Value <= AgentPresenceWindow;
    }

    /// <summary>
    /// Blocks until there is a message after <paramref name="sinceSeq"/>, a turn is asked of the
    /// agent, or new work is assigned to it; empty when <paramref name="timeout"/> runs out.
    /// </summary>
    public async Task<GroupAgentWaitResult> AgentWaitAsync(GroupMemberInfo member, long sinceSeq, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (member == null)
        {
            throw new ArgumentNullException(nameof(member));
        }

        if (timeout <= TimeSpan.Zero || timeout > GroupChatLimits.MaxWaitTimeout)
        {
            timeout = GroupChatLimits.MaxWaitTimeout;
        }

        AutomatonDebug.Log($"[GROUPMCP] GroupChatService.AgentWaitAsync: Entry - {member.Name} since seq {sinceSeq}, timeout {timeout.TotalSeconds:0}s");
        var deadline = _clock() + timeout;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        while (true)
        {
            // Taken before looking, so a change made between the look and the wait still wakes it.
            var signal = SignalOf(member.GroupId);
            _store.TouchMember(member.Id, _clock());

            var messages = _store.ListMessagesAfter(member.GroupId, sinceSeq, 100);
            var assignment = RunningAssignmentOf(member.Id);
            AgentTurn? turn;
            bool newWork;
            lock (_sync)
            {
                var runtime = RuntimeLocked(member.GroupId);
                runtime.AgentTurns.TryGetValue(member.Id, out turn);
                newWork = assignment != null && runtime.DeliveredAssignments.Add(assignment.Id);
            }

            if (messages.Count > 0 || turn != null || newWork)
            {
                var yourTurn = newWork ? TurnAssignment : turn != null ? TurnReply : TurnNone;
                var latest = messages.Count > 0 ? messages[^1].Seq : Math.Max(sinceSeq, _store.LatestSeq(member.GroupId));
                AutomatonDebug.Log($"[GROUPMCP] GroupChatService.AgentWaitAsync: Exit - {member.Name}: {messages.Count} message(s), your_turn={yourTurn}, latest seq {latest}");
                return new GroupAgentWaitResult(messages, latest, yourTurn, turn?.Round, turn?.MayPass ?? true, turn?.Note, assignment);
            }

            var remaining = deadline - _clock();
            if (remaining <= TimeSpan.Zero)
            {
                AutomatonDebug.Log($"[GROUPMCP] GroupChatService.AgentWaitAsync: Exit - {member.Name}: nothing new in {timeout.TotalSeconds:0}s");
                return new GroupAgentWaitResult(Array.Empty<GroupMessageInfo>(), Math.Max(sinceSeq, _store.LatestSeq(member.GroupId)), TurnNone, null, true, null, assignment);
            }

            try
            {
                await Task.WhenAny(signal, Task.Delay(remaining, lifetime.Token)).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Task.WhenAny does not throw; kept for clarity should that change.
            }

            if (lifetime.IsCancellationRequested)
            {
                AutomatonDebug.Log($"[GROUPMCP] GroupChatService.AgentWaitAsync: Exit - {member.Name}'s wait was cancelled");
                cancellationToken.ThrowIfCancellationRequested();
                return new GroupAgentWaitResult(Array.Empty<GroupMessageInfo>(), sinceSeq, TurnNone, null, true, null, assignment);
            }
        }
    }

    /// <summary>Posts an agent's chat message. Only accepted while it is the agent's turn in a round.</summary>
    public GroupAgentResult AgentPost(GroupMemberInfo member, string? text)
    {
        if (member == null)
        {
            throw new ArgumentNullException(nameof(member));
        }

        AutomatonDebug.Log($"[GROUPMCP] GroupChatService.AgentPost: Entry - {member.Name}, length={text?.Length ?? 0}");
        var message = StripOwnTag(text ?? string.Empty, member.Name);
        if (message.Length == 0)
        {
            return RefuseAgent(member, "Nothing to post. To decline your turn, call group_pass.");
        }

        if (message.Length > GroupChatLimits.MaxMessageLength)
        {
            return RefuseAgent(member, $"That message is too long. Keep it under {GroupChatLimits.MaxMessageLength:N0} characters.");
        }

        AgentTurn? turn;
        lock (_sync)
        {
            var runtime = RuntimeLocked(member.GroupId);
            if (!runtime.AgentTurns.TryGetValue(member.Id, out turn))
            {
                turn = null;
            }
            else
            {
                runtime.AgentTurns.Remove(member.Id);
            }
        }

        if (turn == null)
        {
            return RefuseAgent(member, "It is not your turn. Call group_wait: it tells you when a turn is yours (your_turn = reply). " +
                                       "While working on an assignment, report with group_work instead.");
        }

        var posted = Append(member.GroupId, member.Id, GroupMessageKind.Chat, null, message, null);
        turn.Answer.TrySetResult(message);
        SetActivity(member.GroupId, member.Id, null);
        AutomatonDebug.Log($"[GROUPMCP] GroupChatService.AgentPost: Exit - {member.Name} posted seq {posted.Seq} in round {turn.Round}");
        return GroupAgentResult.Done(posted);
    }

    /// <summary>Declines the agent's turn in a round.</summary>
    public GroupAgentResult AgentPass(GroupMemberInfo member)
    {
        if (member == null)
        {
            throw new ArgumentNullException(nameof(member));
        }

        AutomatonDebug.Log($"[GROUPMCP] GroupChatService.AgentPass: Entry - {member.Name}");
        AgentTurn? turn;
        lock (_sync)
        {
            var runtime = RuntimeLocked(member.GroupId);
            runtime.AgentTurns.TryGetValue(member.Id, out turn);
            if (turn != null && turn.MayPass)
            {
                runtime.AgentTurns.Remove(member.Id);
            }
        }

        if (turn == null)
        {
            return RefuseAgent(member, "It is not your turn, so there is nothing to pass.");
        }

        if (!turn.MayPass)
        {
            return RefuseAgent(member, "Operator asked you directly, so you cannot pass this turn. Reply with group_post.");
        }

        turn.Answer.TrySetResult(null);
        SetActivity(member.GroupId, member.Id, "passed");
        AutomatonDebug.Log($"[GROUPMCP] GroupChatService.AgentPass: Exit - {member.Name} passed round {turn.Round}");
        return GroupAgentResult.Done();
    }

    /// <summary>Posts progress on the agent's assignment, shown as <c>@Name ›</c> work.</summary>
    public GroupAgentResult AgentWork(GroupMemberInfo member, string? assignmentId, string? text)
    {
        if (member == null)
        {
            throw new ArgumentNullException(nameof(member));
        }

        AutomatonDebug.Log($"[GROUPMCP] GroupChatService.AgentWork: Entry - {member.Name}, assignment={assignmentId}, length={text?.Length ?? 0}");
        var assignment = RequireOwnRunningAssignment(member, assignmentId, out var refusal);
        if (assignment == null)
        {
            return RefuseAgent(member, refusal!);
        }

        var message = (text ?? string.Empty).Trim();
        if (message.Length == 0)
        {
            return RefuseAgent(member, "Nothing to report.");
        }

        if (message.Length > GroupChatLimits.MaxMessageLength)
        {
            message = message[..GroupChatLimits.MaxMessageLength];
        }

        var posted = Append(member.GroupId, member.Id, GroupMessageKind.Work, assignment.Id, message, null);
        SetActivity(member.GroupId, member.Id, "working: " + GroupTranscriptView.Condense(message.Length > 60 ? message[..60] : message));
        AutomatonDebug.Log($"[GROUPMCP] GroupChatService.AgentWork: Exit - {member.Name} reported seq {posted.Seq}");
        return GroupAgentResult.Done(posted);
    }

    /// <summary>Ends the agent's assignment with its outcome.</summary>
    public GroupAgentResult AgentDone(GroupMemberInfo member, string? assignmentId, string? outcome, bool failed)
    {
        if (member == null)
        {
            throw new ArgumentNullException(nameof(member));
        }

        AutomatonDebug.Log($"[GROUPMCP] GroupChatService.AgentDone: Entry - {member.Name}, assignment={assignmentId}, failed={failed}, length={outcome?.Length ?? 0}");
        var assignment = RequireOwnRunningAssignment(member, assignmentId, out var refusal);
        if (assignment == null)
        {
            return RefuseAgent(member, refusal!);
        }

        var text = string.IsNullOrWhiteSpace(outcome) ? (failed ? "Failed, with no explanation." : "Done.") : outcome.Trim();
        var posted = FinishAssignment(assignment, member, failed ? GroupAssignmentStatus.Failed : GroupAssignmentStatus.Done, text, null);
        AutomatonDebug.Log($"[GROUPMCP] GroupChatService.AgentDone: Exit - {member.Name}'s assignment {assignment.Id} {(failed ? "failed" : "done")}");
        return posted == null
            ? RefuseAgent(member, "That assignment had already ended.")
            : GroupAgentResult.Done(posted);
    }

    private GroupAssignmentInfo? RequireOwnRunningAssignment(GroupMemberInfo member, string? assignmentId, out string? refusal)
    {
        refusal = null;
        var running = RunningAssignmentOf(member.Id);
        if (running == null)
        {
            refusal = "You have no assignment running. Only Operator assigns work; group_wait tells you when he does (your_turn = assignment).";
            return null;
        }

        if (!string.IsNullOrWhiteSpace(assignmentId) && !string.Equals(running.Id, assignmentId.Trim(), StringComparison.Ordinal))
        {
            var other = _store.FindAssignment(assignmentId.Trim());
            refusal = other != null && other.MemberId == member.Id
                ? $"That assignment has ended ({ConfigDatabaseGroupChatStore.StatusName(other.Status)}). Your running assignment is {running.Id}."
                : $"That is not your assignment. Your running assignment is {running.Id}.";
            return null;
        }

        return running;
    }

    /// <summary>An agent's turn in a round, delivered through its wait, with a time limit.</summary>
    private async Task<string?> TakeAgentTurnAsync(GroupChatInfo group, GroupMemberInfo member, int round, bool mayPass, string note, CancellationToken token)
    {
        if (!IsAgentPresent(member))
        {
            AutomatonDebug.Log($"[GROUPMCP] GroupChatService.TakeAgentTurnAsync: Exit - skipping {member.Name}, not connected (last seen {member.LastSeenUtc?.ToString("O") ?? "never"})");
            return null;
        }

        var turn = new AgentTurn(round, mayPass, note);
        lock (_sync)
        {
            var runtime = RuntimeLocked(group.Id);
            if (runtime.AgentTurns.TryGetValue(member.Id, out var stale))
            {
                stale.Answer.TrySetResult(null);
            }

            runtime.AgentTurns[member.Id] = turn;
        }

        SetActivity(group.Id, member.Id, "its turn…");
        Pulse(group.Id);
        try
        {
            var reply = await turn.Answer.Task.WaitAsync(GroupChatLimits.AgentTurnTimeout, token).ConfigureAwait(false);
            AutomatonDebug.Log($"[GROUPMCP] GroupChatService.TakeAgentTurnAsync: Exit - {member.Name} {(reply == null ? "passed" : "replied")} in round {round}");
            return reply;
        }
        catch (TimeoutException)
        {
            AutomatonDebug.Log($"[GROUPMCP] GroupChatService.TakeAgentTurnAsync: Exit - {member.Name} did not answer within {GroupChatLimits.AgentTurnTimeout.TotalSeconds:0}s; counted as a pass");
            SetActivity(group.Id, member.Id, "timed out");
            return null;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            AutomatonDebug.Log($"[GROUPMCP] GroupChatService.TakeAgentTurnAsync: {member.Name}'s turn was cancelled");
            SetActivity(group.Id, member.Id, null);
            throw;
        }
        finally
        {
            lock (_sync)
            {
                var runtime = RuntimeLocked(group.Id);
                if (runtime.AgentTurns.TryGetValue(member.Id, out var current) && ReferenceEquals(current, turn))
                {
                    runtime.AgentTurns.Remove(member.Id);
                }
            }
        }
    }

    private void CancelAgentTurn(string groupId, string memberId, string why)
    {
        AgentTurn? turn;
        lock (_sync)
        {
            var runtime = RuntimeLocked(groupId);
            if (!runtime.AgentTurns.Remove(memberId, out turn))
            {
                return;
            }
        }

        AutomatonDebug.Log($"[GROUPMCP] GroupChatService.CancelAgentTurn: member {memberId}'s pending turn ended - {why}");
        turn.Answer.TrySetResult(null);
    }

    private static GroupAgentResult RefuseAgent(GroupMemberInfo member, string reason)
    {
        AutomatonDebug.Log($"[GROUPMCP] GroupChatService: refused {member.Name} - {reason}");
        return GroupAgentResult.Refused(reason);
    }

    /// <summary>A turn asked of an agent: answered with its reply, or null for a pass.</summary>
    private sealed class AgentTurn
    {
        public AgentTurn(int round, bool mayPass, string note)
        {
            Round = round;
            MayPass = mayPass;
            Note = note;
        }

        public int Round { get; }

        public bool MayPass { get; }

        public string Note { get; }

        public TaskCompletionSource<string?> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
