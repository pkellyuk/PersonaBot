using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Automaton.Core.Models;

namespace Automaton.Core.Services.GroupChat;

/// <summary>Why a post of Operator's was or was not accepted.</summary>
/// <param name="Message">The channel line it became, when accepted.</param>
/// <param name="AssignmentIds">The assignments it started.</param>
public sealed record GroupPostResult(bool Accepted, string? Reason, GroupMessageInfo? Message, IReadOnlyList<string> AssignmentIds)
{
    public static GroupPostResult Ok(GroupMessageInfo message, IReadOnlyList<string> assignments) => new(true, null, message, assignments);

    public static GroupPostResult Refused(string reason) => new(false, reason, null, Array.Empty<string>());
}

/// <summary>An agent member as just created: the token is shown once and never stored.</summary>
public sealed record GroupAgentCreated(GroupMemberInfo Member, string Token);

/// <summary>What a work chat is seeded with the first time a member is given work (§4.1).</summary>
public sealed record GroupWorkChatSeed(string StateId, string DisplayName, string Directory, string? ProviderKey, string? ModelId, string? ReasoningEffort, string SystemPrompt);

/// <summary>
/// Runs group chats (MULTICHAT.md): posting, discussion rounds, assignments, and the turns of
/// agent members that join over MCP. Everything a page or the MCP server shows comes from here,
/// and every change is announced on an event, raised outside the service's lock.
/// </summary>
public sealed partial class GroupChatService : IDisposable
{
    /// <summary>How many channel messages a member's request is built from, before trimming to fit.</summary>
    public const int ViewMessageLimit = 300;

    private readonly IGroupChatStore _store;
    private readonly Func<IRemoteConversationService?> _runner;
    private readonly Func<AppConfig?> _config;
    private readonly Func<string> _baseSystemPrompt;
    private readonly Func<GroupWorkChatSeed, Task> _seedWorkChat;
    private readonly Func<DateTimeOffset> _clock;
    private readonly object _sync = new();
    private readonly Dictionary<string, GroupRuntime> _groups = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _lifetime = new();
    private bool _disposed;

    /// <summary>A group was created, renamed, changed or deleted.</summary>
    public event Action? GroupsChanged;

    /// <summary>A group's roster, a member's mode or a member's busy state changed.</summary>
    public event Action<string>? MembersChanged;

    public event Action<GroupMessageInfo>? MessageAdded;

    /// <summary>A stored message was rewritten: streamed work text grew, or a tool's result arrived.</summary>
    public event Action<GroupMessageInfo>? MessageUpdated;

    /// <summary>What members are doing changed (typing, passed, waiting for an agent).</summary>
    public event Action<string>? ActivityChanged;

    /// <summary>A member's chat reply so far, while it is being written: (groupId, memberId, text). Empty when done.</summary>
    public event Action<string, string, string>? LiveText;

    /// <summary>A worker's permission or question card appeared or was answered.</summary>
    public event Action<string>? InteractionsChanged;

    /// <param name="store">Where groups live; <see cref="ConfigDatabaseGroupChatStore"/> on the desktop.</param>
    /// <param name="runner">The conversation runner, resolved per turn because the container may build it late.</param>
    /// <param name="config">The live configuration, for each member's context size.</param>
    /// <param name="baseSystemPrompt">The ordinary chat system prompt, put at the top of a new work chat.</param>
    /// <param name="seedWorkChat">Creates a work chat; the default saves it to <c>config.db</c>. A seam for tests.</param>
    /// <param name="clock">Now; a seam for tests.</param>
    public GroupChatService(
        IGroupChatStore store,
        Func<IRemoteConversationService?> runner,
        Func<AppConfig?>? config = null,
        Func<string>? baseSystemPrompt = null,
        Func<GroupWorkChatSeed, Task>? seedWorkChat = null,
        Func<DateTimeOffset>? clock = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
        _config = config ?? (() => null);
        _baseSystemPrompt = baseSystemPrompt ?? (() => string.Empty);
        _seedWorkChat = seedWorkChat ?? SeedWorkChatAsync;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);

        // Nothing can be running before this process started it.
        var interrupted = _store.InterruptRunningAssignments(_clock());
        AutomatonDebug.Log($"[GROUPCHAT] GroupChatService: started, {interrupted} assignment(s) left running by an earlier run marked interrupted");
    }

    // ------------------------------------------------------------------ groups

    public IReadOnlyList<GroupChatInfo> ListGroups() => _store.ListGroups();

    public GroupChatInfo? FindGroup(string groupId) => _store.FindGroup(groupId);

    public GroupChatInfo CreateGroup(string? name, string? directory)
    {
        AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.CreateGroup: Entry - name='{name}', directory='{directory}'");
        var cleanName = CleanGroupName(name);
        if (cleanName == null)
        {
            throw new ArgumentException("A group needs a name of letters, digits, '-' or '_'.", nameof(name));
        }

        var now = _clock();
        var group = new GroupChatInfo(
            Guid.NewGuid().ToString("N"),
            cleanName,
            string.IsNullOrWhiteSpace(directory) ? Environment.CurrentDirectory : directory.Trim(),
            GroupChatLimits.DefaultRoundCap,
            now,
            now);
        _store.InsertGroup(group);
        RaiseGroupsChanged();
        AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.CreateGroup: Exit - #{group.Name} ({group.Id}) in {group.Directory}");
        return group;
    }

    public GroupChatInfo UpdateGroup(string groupId, string? name, string? directory, int? roundCap)
    {
        AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.UpdateGroup: Entry - group={groupId}, name='{name}', directory='{directory}', roundCap={roundCap}");
        var group = RequireGroup(groupId);
        var cleanName = name == null ? group.Name : CleanGroupName(name) ?? throw new ArgumentException("A group needs a name of letters, digits, '-' or '_'.", nameof(name));
        var updated = group with
        {
            Name = cleanName,
            Directory = string.IsNullOrWhiteSpace(directory) ? group.Directory : directory.Trim(),
            RoundCap = roundCap == null ? group.RoundCap : Math.Clamp(roundCap.Value, 1, GroupChatLimits.MaxRoundCap),
            UpdatedUtc = _clock()
        };
        _store.UpdateGroup(updated);
        RaiseGroupsChanged();
        AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.UpdateGroup: Exit - #{updated.Name}, roundCap={updated.RoundCap}, directory={updated.Directory}");
        return updated;
    }

    public bool DeleteGroup(string groupId)
    {
        AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.DeleteGroup: Entry - group={groupId}");
        if (string.IsNullOrWhiteSpace(groupId))
        {
            return false;
        }

        StopDiscussion(groupId);
        foreach (var assignment in _store.ListRunningAssignments(groupId))
        {
            StopAssignment(assignment.MemberId);
        }

        var deleted = _store.DeleteGroup(groupId);
        lock (_sync)
        {
            _groups.Remove(groupId);
        }

        RaiseGroupsChanged();
        AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.DeleteGroup: Exit - deleted={deleted}");
        return deleted;
    }

    // ----------------------------------------------------------------- members

    public IReadOnlyList<GroupMemberInfo> ListMembers(string groupId) => _store.ListMembers(groupId);

    public GroupMemberInfo? FindMember(string memberId) => _store.FindMember(memberId);

    public GroupMemberInfo AddModelMember(string groupId, string? name, string? providerKey, string? modelId, string? reasoningEffort)
    {
        AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.AddModelMember: Entry - group={groupId}, name='{name}', model={providerKey}:{modelId}, effort={reasoningEffort}");
        if (string.IsNullOrWhiteSpace(providerKey) || string.IsNullOrWhiteSpace(modelId))
        {
            throw new ArgumentException("A model member needs a provider and a model.");
        }

        var group = RequireGroup(groupId);
        var cleanName = RequireFreeName(group.Id, name, exceptMemberId: null);
        var members = _store.ListMembers(group.Id);
        var member = new GroupMemberInfo(
            Guid.NewGuid().ToString("N"),
            group.Id,
            cleanName,
            GroupMemberKind.Model,
            providerKey.Trim(),
            modelId.Trim(),
            string.IsNullOrWhiteSpace(reasoningEffort) ? null : reasoningEffort.Trim(),
            GroupMemberMode.Chat,
            members.Count == 0 ? 0 : members.Max(existing => existing.Position) + 1,
            null,
            null,
            null);
        _store.InsertMember(member);
        PostSystem(group.Id, $"{member.Name} joined ({member.ModelId}).");
        RaiseMembersChanged(group.Id);
        AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.AddModelMember: Exit - {member.Name} ({member.Id})");
        return member;
    }

    /// <summary>Adds an agent member. Its token is returned here once and only its hash is kept.</summary>
    public GroupAgentCreated AddAgentMember(string groupId, string? name)
    {
        AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.AddAgentMember: Entry - group={groupId}, name='{name}'");
        var group = RequireGroup(groupId);
        var cleanName = RequireFreeName(group.Id, name, exceptMemberId: null);
        var token = NewToken();
        var members = _store.ListMembers(group.Id);
        var member = new GroupMemberInfo(
            Guid.NewGuid().ToString("N"),
            group.Id,
            cleanName,
            GroupMemberKind.Agent,
            null,
            null,
            null,
            GroupMemberMode.Chat,
            members.Count == 0 ? 0 : members.Max(existing => existing.Position) + 1,
            null,
            HashToken(token),
            null);
        _store.InsertMember(member);
        PostSystem(group.Id, $"{member.Name} was invited as an external agent.");
        RaiseMembersChanged(group.Id);
        AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.AddAgentMember: Exit - {member.Name} ({member.Id}), token issued");
        return new GroupAgentCreated(member, token);
    }

    /// <summary>Gives an agent member a new token; the old one stops working at once.</summary>
    public string ReissueAgentToken(string memberId)
    {
        AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.ReissueAgentToken: Entry - member={memberId}");
        var member = RequireMember(memberId);
        if (member.Kind != GroupMemberKind.Agent)
        {
            throw new InvalidOperationException($"{member.Name} is a model member and has no token.");
        }

        var token = NewToken();
        _store.UpdateMember(member with { AgentTokenHash = HashToken(token) });
        AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.ReissueAgentToken: Exit - new token for {member.Name}");
        return token;
    }

    public GroupMemberInfo RenameMember(string memberId, string? name)
    {
        AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.RenameMember: Entry - member={memberId}, name='{name}'");
        var member = RequireMember(memberId);
        var cleanName = RequireFreeName(member.GroupId, name, exceptMemberId: member.Id);
        var renamed = member with { Name = cleanName };
        _store.UpdateMember(renamed);
        PostSystem(member.GroupId, $"{member.Name} is now called {renamed.Name}.");
        RaiseMembersChanged(member.GroupId);
        AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.RenameMember: Exit - {member.Name} -> {renamed.Name}");
        return renamed;
    }

    public GroupMemberInfo ChangeMemberModel(string memberId, string? providerKey, string? modelId, string? reasoningEffort)
    {
        AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.ChangeMemberModel: Entry - member={memberId}, model={providerKey}:{modelId}, effort={reasoningEffort}");
        var member = RequireMember(memberId);
        if (member.Kind != GroupMemberKind.Model)
        {
            throw new InvalidOperationException($"{member.Name} is an external agent; it chooses its own model.");
        }

        if (string.IsNullOrWhiteSpace(providerKey) || string.IsNullOrWhiteSpace(modelId))
        {
            throw new ArgumentException("A model member needs a provider and a model.");
        }

        var changed = member with
        {
            ProviderKey = providerKey.Trim(),
            ModelId = modelId.Trim(),
            ReasoningEffort = string.IsNullOrWhiteSpace(reasoningEffort) ? null : reasoningEffort.Trim()
        };
        _store.UpdateMember(changed);
        PostSystem(member.GroupId, $"{member.Name} now runs on {changed.ModelId}.");
        RaiseMembersChanged(member.GroupId);
        AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.ChangeMemberModel: Exit - {member.Name} on {changed.ProviderKey}:{changed.ModelId}");
        return changed;
    }

    public GroupMemberInfo SetMode(string memberId, GroupMemberMode mode)
    {
        AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.SetMode: Entry - member={memberId}, mode={mode}");
        var member = RequireMember(memberId);
        if (member.Mode == mode)
        {
            AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.SetMode: Exit - {member.Name} is already {mode}");
            return member;
        }

        var changed = member with { Mode = mode };
        _store.UpdateMember(changed);
        RaiseMembersChanged(member.GroupId);
        AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.SetMode: Exit - {member.Name} is now {mode}");
        return changed;
    }

    public bool RemoveMember(string memberId)
    {
        AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.RemoveMember: Entry - member={memberId}");
        var member = _store.FindMember(memberId);
        if (member == null)
        {
            AutomatonDebug.Log("[GROUPCHAT] GroupChatService.RemoveMember: Exit - no such member");
            return false;
        }

        StopAssignment(member.Id);
        CancelAgentTurn(member.GroupId, member.Id, "removed from the group");
        var removed = _store.DeleteMember(member.Id);
        PostSystem(member.GroupId, $"{member.Name} left the group.");
        RaiseMembersChanged(member.GroupId);
        AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.RemoveMember: Exit - {member.Name} removed={removed}");
        return removed;
    }

    // ---------------------------------------------------------------- messages

    public IReadOnlyList<GroupMessageInfo> LatestMessages(string groupId, int limit) => _store.ListLatestMessages(groupId, limit);

    public IReadOnlyList<GroupMessageInfo> MessagesAfter(string groupId, long afterSeq, int limit) => _store.ListMessagesAfter(groupId, afterSeq, limit);

    /// <summary>
    /// Posts a message of Operator's (§3.1). A leading <c>@Name</c> assigns work to that member
    /// unless <paramref name="assignLeadingMentions"/> is false; any other mention addresses.
    /// Starts the discussion that follows, cancelling one still running.
    /// </summary>
    public GroupPostResult PostFromOperator(string groupId, string? text, bool assignLeadingMentions = true)
    {
        AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.PostFromOperator: Entry - group={groupId}, length={text?.Length ?? 0}, assignLeading={assignLeadingMentions}");
        var message = (text ?? string.Empty).Trim();
        if (message.Length == 0)
        {
            return RefusePost("Nothing to send.");
        }

        if (message.Length > GroupChatLimits.MaxMessageLength)
        {
            return RefusePost($"That message is too long. Keep it under {GroupChatLimits.MaxMessageLength:N0} characters.");
        }

        var group = _store.FindGroup(groupId);
        if (group == null)
        {
            return RefusePost("That group no longer exists.");
        }

        if (IsDisposed)
        {
            return RefusePost("Automaton is shutting down.");
        }

        var members = _store.ListMembers(group.Id);
        var mentions = GroupMentions.Parse(message, members);
        var busy = BusyMemberIds(group.Id);

        // A busy worker named first is spoken to in its work, not handed a second assignment.
        var assignees = assignLeadingMentions
            ? mentions.Leading.Where(member => !busy.Contains(member.Id)).ToList()
            : new List<GroupMemberInfo>();
        var toWorkers = mentions.Addressed.Where(member => busy.Contains(member.Id)).ToList();

        if (assignees.Count > 0 && string.IsNullOrWhiteSpace(mentions.Body))
        {
            return RefusePost("Say what the work is after the name.");
        }

        GroupMessageInfo posted;
        var assignmentIds = new List<string>();
        if (assignees.Count > 0)
        {
            var ids = assignees.Select(_ => Guid.NewGuid().ToString("N")).ToList();
            posted = Append(group.Id, GroupAuthors.Operator, GroupMessageKind.Assignment, string.Join(",", ids), message, null);
            for (var index = 0; index < assignees.Count; index++)
            {
                StartAssignment(group, assignees[index], ids[index], posted, mentions.Body);
                assignmentIds.Add(ids[index]);
            }
        }
        else
        {
            posted = Append(group.Id, GroupAuthors.Operator, GroupMessageKind.Chat, null, message, null);
        }

        foreach (var worker in toWorkers)
        {
            ForwardToWorker(worker, message);
        }

        // Assignees and spoken-to workers are busy and sit the discussion out.
        var addressed = mentions.Addressed.Where(member => !busy.Contains(member.Id) && !assignees.Contains(member)).Select(member => member.Id).ToList();
        StartDiscussion(group.Id, posted.Seq, addressed);
        AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.PostFromOperator: Exit - seq={posted.Seq}, kind={posted.Kind}, assigned=[{string.Join(",", assignees.Select(member => member.Name))}], toWorkers=[{string.Join(",", toWorkers.Select(member => member.Name))}], addressed={addressed.Count}");
        return GroupPostResult.Ok(posted, assignmentIds);
    }

    // ------------------------------------------------------------------- state

    /// <summary>Members working on an assignment right now.</summary>
    public IReadOnlySet<string> BusyMemberIds(string groupId)
    {
        if (string.IsNullOrWhiteSpace(groupId))
        {
            return new HashSet<string>();
        }

        return _store.ListRunningAssignments(groupId).Select(assignment => assignment.MemberId).ToHashSet(StringComparer.Ordinal);
    }

    public bool IsBusy(string memberId)
    {
        var member = _store.FindMember(memberId);
        return member != null && BusyMemberIds(member.GroupId).Contains(member.Id);
    }

    /// <summary>The running assignment of a member, or null.</summary>
    public GroupAssignmentInfo? RunningAssignmentOf(string memberId)
    {
        var member = _store.FindMember(memberId);
        return member == null
            ? null
            : _store.ListRunningAssignments(member.GroupId).FirstOrDefault(assignment => assignment.MemberId == member.Id);
    }

    /// <summary>What each member is doing now, for the members panel: memberId to a short phrase.</summary>
    public IReadOnlyDictionary<string, string> Activity(string groupId)
    {
        lock (_sync)
        {
            return _groups.TryGetValue(groupId ?? string.Empty, out var runtime)
                ? new Dictionary<string, string>(runtime.Activity, StringComparer.Ordinal)
                : new Dictionary<string, string>(StringComparer.Ordinal);
        }
    }

    /// <summary>True while a discussion is running in the group.</summary>
    public bool IsDiscussing(string groupId)
    {
        lock (_sync)
        {
            return _groups.TryGetValue(groupId ?? string.Empty, out var runtime) && runtime.Discussion != null;
        }
    }

    // ----------------------------------------------------------------- helpers

    private bool IsDisposed
    {
        get
        {
            lock (_sync)
            {
                return _disposed;
            }
        }
    }

    private GroupMessageInfo Append(string groupId, string authorId, GroupMessageKind kind, string? assignmentId, string text, string? detail)
    {
        var message = _store.AppendMessage(groupId, authorId, kind, assignmentId, text, detail, _clock());
        AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.Append: group={groupId} seq={message.Seq} author={authorId} kind={kind} length={text?.Length ?? 0}");
        Raise(() => MessageAdded?.Invoke(message), "MessageAdded");
        Pulse(groupId);
        return message;
    }

    private void Update(GroupMessageInfo message)
    {
        _store.UpdateMessage(message.Id, message.Kind, message.Text, message.Detail);
        Raise(() => MessageUpdated?.Invoke(message), "MessageUpdated");
    }

    private void PostSystem(string groupId, string text) => Append(groupId, GroupAuthors.System, GroupMessageKind.System, null, text, null);

    private void SetActivity(string groupId, string memberId, string? activity)
    {
        lock (_sync)
        {
            var runtime = RuntimeLocked(groupId);
            if (string.IsNullOrWhiteSpace(activity))
            {
                if (!runtime.Activity.Remove(memberId))
                {
                    return;
                }
            }
            else
            {
                if (runtime.Activity.TryGetValue(memberId, out var current) && current == activity)
                {
                    return;
                }

                runtime.Activity[memberId] = activity;
            }
        }

        Raise(() => ActivityChanged?.Invoke(groupId), "ActivityChanged");
    }

    private GroupRuntime RuntimeLocked(string groupId)
    {
        if (!_groups.TryGetValue(groupId, out var runtime))
        {
            runtime = new GroupRuntime();
            _groups[groupId] = runtime;
        }

        return runtime;
    }

    /// <summary>Wakes everything waiting on the group: MCP <c>group_wait</c> calls.</summary>
    private void Pulse(string groupId)
    {
        TaskCompletionSource signal;
        lock (_sync)
        {
            var runtime = RuntimeLocked(groupId);
            signal = runtime.Signal;
            runtime.Signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        signal.TrySetResult();
    }

    private Task SignalOf(string groupId)
    {
        lock (_sync)
        {
            return RuntimeLocked(groupId).Signal.Task;
        }
    }

    private GroupChatInfo RequireGroup(string groupId) =>
        _store.FindGroup(groupId) ?? throw new InvalidOperationException("That group no longer exists.");

    private GroupMemberInfo RequireMember(string memberId) =>
        _store.FindMember(memberId) ?? throw new InvalidOperationException("That member is no longer in the group.");

    private string RequireFreeName(string groupId, string? name, string? exceptMemberId)
    {
        var clean = (name ?? string.Empty).Trim().TrimStart('@');
        if (!GroupMentions.IsValidName(clean))
        {
            throw new ArgumentException($"A member's name is up to {GroupChatLimits.MaxNameLength} letters, digits, '_', '-' or '.', and cannot be Operator, system or all.");
        }

        var taken = _store.ListMembers(groupId).Any(member =>
            !string.Equals(member.Id, exceptMemberId, StringComparison.Ordinal) &&
            string.Equals(member.Name, clean, StringComparison.OrdinalIgnoreCase));
        if (taken)
        {
            throw new ArgumentException($"There is already a member called {clean} in this group.");
        }

        return clean;
    }

    private static string? CleanGroupName(string? name)
    {
        var clean = (name ?? string.Empty).Trim().TrimStart('#').Trim();
        if (clean.Length == 0 || clean.Length > 48)
        {
            return null;
        }

        var builder = new StringBuilder();
        foreach (var character in clean)
        {
            builder.Append(char.IsLetterOrDigit(character) || character == '-' || character == '_' ? char.ToLowerInvariant(character) : '-');
        }

        var result = builder.ToString().Trim('-');
        return result.Length == 0 ? null : result;
    }

    private static GroupPostResult RefusePost(string reason)
    {
        AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.PostFromOperator: Exit - refused: {reason}");
        return GroupPostResult.Refused(reason);
    }

    private static string NewToken() => "agt_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();

    public static string HashToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token ?? string.Empty))).ToLowerInvariant();

    private void RaiseGroupsChanged() => Raise(() => GroupsChanged?.Invoke(), "GroupsChanged");

    private void RaiseMembersChanged(string groupId)
    {
        Raise(() => MembersChanged?.Invoke(groupId), "MembersChanged");
        Pulse(groupId);
    }

    private static void Raise(Action raise, string what)
    {
        try
        {
            raise();
        }
        catch (Exception ex)
        {
            // A page's or a socket's fault must never reach a turn.
            AutomatonDebug.LogWarning($"[GROUPCHAT] GroupChatService: a {what} listener failed - {ex.GetType().Name}: {ex.Message}");
        }
    }

    public void Dispose()
    {
        List<RunningAssignment> running;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            running = _assignments.Values.ToList();
            foreach (var runtime in _groups.Values)
            {
                runtime.Discussion?.Cancel();
            }
        }

        foreach (var assignment in running)
        {
            assignment.Cancel();
        }

        _lifetime.Cancel();
        _lifetime.Dispose();
        AutomatonDebug.Log($"[GROUPCHAT] GroupChatService: disposed, {running.Count} running assignment(s) cancelled");
    }

    /// <summary>The in-memory side of one group: its discussion, member activity and waiters.</summary>
    private sealed class GroupRuntime
    {
        public CancellationTokenSource? Discussion { get; set; }

        public Task DiscussionTask { get; set; } = Task.CompletedTask;

        public Dictionary<string, string> Activity { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, AgentTurn> AgentTurns { get; } = new(StringComparer.Ordinal);

        /// <summary>Agent assignments already reported as new through a wait.</summary>
        public HashSet<string> DeliveredAssignments { get; } = new(StringComparer.Ordinal);

        public TaskCompletionSource Signal { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
