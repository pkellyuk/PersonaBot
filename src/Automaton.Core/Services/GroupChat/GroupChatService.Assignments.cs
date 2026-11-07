using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;

namespace Automaton.Core.Services.GroupChat;

/// <summary>A worker's permission prompt or question, shown as a card in the channel (§4.2).</summary>
/// <param name="Kind"><c>permission</c> or <c>question</c>.</param>
/// <param name="Options">For a question, its choices; for a permission, Allow and Deny.</param>
public sealed record GroupInteraction(
    string Id,
    string GroupId,
    string MemberId,
    string MemberName,
    string Kind,
    string Prompt,
    IReadOnlyList<string> Options,
    bool MultiSelect,
    DateTimeOffset CreatedUtc);

public sealed partial class GroupChatService
{
    public const string AllowAnswer = "Allow";
    public const string DenyAnswer = "Deny";

    /// <summary>How much of a tool's result is kept in the folded detail of its channel line.</summary>
    public const int ToolDetailLimit = 4000;

    private readonly Dictionary<string, RunningAssignment> _assignments = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PendingInteraction> _interactions = new(StringComparer.Ordinal);

    /// <summary>Stops a member's running assignment. Its work chat is kept.</summary>
    public bool StopAssignment(string memberId)
    {
        AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.StopAssignment: Entry - member={memberId}");
        var member = _store.FindMember(memberId);
        if (member == null)
        {
            AutomatonDebug.Log("[GROUPCHAT] GroupChatService.StopAssignment: Exit - no such member");
            return false;
        }

        RunningAssignment? running;
        lock (_sync)
        {
            _assignments.TryGetValue(member.Id, out running);
        }

        if (running != null)
        {
            // The run itself ends the assignment, as stopped, once the turn has unwound.
            AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.StopAssignment: Exit - cancelling {member.Name}'s work chat {running.WorkStateId}");
            running.Cancel();
            CancelInteractionsOf(member.Id);
            return true;
        }

        // An agent's work runs outside Automaton; stopping it here ends the record, and the
        // agent hears so on its next call.
        var assignment = RunningAssignmentOf(member.Id);
        if (assignment == null)
        {
            AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.StopAssignment: Exit - {member.Name} has nothing running");
            return false;
        }

        FinishAssignment(assignment, member, GroupAssignmentStatus.Stopped, "Stopped by Operator.", null);
        AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.StopAssignment: Exit - {member.Name}'s agent assignment {assignment.Id} marked stopped");
        return true;
    }

    /// <summary>
    /// Starts the member's next assignment in a fresh work chat. The old one is kept, just no
    /// longer continued. Refused while the member is busy.
    /// </summary>
    public bool ResetWorkChat(string memberId)
    {
        AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.ResetWorkChat: Entry - member={memberId}");
        var member = RequireMember(memberId);
        if (BusyMemberIds(member.GroupId).Contains(member.Id))
        {
            AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.ResetWorkChat: Exit - {member.Name} is busy");
            return false;
        }

        // A new id, created on the next assignment; the old work chat is kept as it was.
        var fresh = $"{NewWorkStateId(member.GroupId, member.Id)}-{_clock().ToUnixTimeSeconds()}";
        _store.UpdateMember(member with { WorkStateId = fresh });
        PostSystem(member.GroupId, $"{member.Name}'s next assignment starts a fresh work chat.");
        RaiseMembersChanged(member.GroupId);
        AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.ResetWorkChat: Exit - {member.Name}'s work chat {member.WorkStateId ?? "(none)"} set aside; next is {fresh}");
        return true;
    }

    /// <summary>The worker cards waiting for Operator in a group.</summary>
    public IReadOnlyList<GroupInteraction> PendingInteractions(string groupId)
    {
        lock (_sync)
        {
            return _interactions.Values
                .Where(pending => pending.Card.GroupId == groupId)
                .Select(pending => pending.Card)
                .OrderBy(card => card.CreatedUtc)
                .ToList();
        }
    }

    /// <summary>Operator's answer to a worker card: Allow/Deny for a permission, a choice or free text for a question.</summary>
    public bool AnswerInteraction(string interactionId, string? answer)
    {
        AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.AnswerInteraction: Entry - interaction={interactionId}, answer='{answer}'");
        PendingInteraction? pending;
        lock (_sync)
        {
            if (string.IsNullOrWhiteSpace(interactionId) || !_interactions.Remove(interactionId, out pending))
            {
                AutomatonDebug.Log("[GROUPCHAT] GroupChatService.AnswerInteraction: Exit - no such card (answered or ended)");
                return false;
            }
        }

        pending.Answer.TrySetResult((answer ?? string.Empty).Trim());
        Raise(() => InteractionsChanged?.Invoke(pending.Card.GroupId), "InteractionsChanged");
        AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.AnswerInteraction: Exit - {pending.Card.MemberName}'s {pending.Card.Kind} answered");
        return true;
    }

    private void StartAssignment(GroupChatInfo group, GroupMemberInfo member, string assignmentId, GroupMessageInfo posted, string body)
    {
        AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.StartAssignment: Entry - {member.Name} ({member.Kind}) assignment {assignmentId}, {body.Length} char(s)");
        var assignment = new GroupAssignmentInfo(assignmentId, group.Id, member.Id, posted.Id, body, GroupAssignmentStatus.Running, _clock(), null, null);
        _store.InsertAssignment(assignment);
        CancelAgentTurn(group.Id, member.Id, "given an assignment");

        if (member.Kind == GroupMemberKind.Agent)
        {
            SetActivity(group.Id, member.Id, "assigned");
            if (!IsAgentPresent(member))
            {
                PostSystem(group.Id, $"{member.Name} is not connected right now. It will be given this work when it next connects.");
            }

            RaiseMembersChanged(group.Id);
            AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.StartAssignment: Exit - {member.Name} will be told through group_wait");
            return;
        }

        var stateId = string.IsNullOrWhiteSpace(member.WorkStateId) ? NewWorkStateId(group.Id, member.Id) : member.WorkStateId;
        if (!string.Equals(stateId, member.WorkStateId, StringComparison.Ordinal))
        {
            _store.UpdateMember(member with { WorkStateId = stateId });
            member = member with { WorkStateId = stateId };
        }

        var running = new RunningAssignment(assignment, member.Id, stateId, CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token));
        lock (_sync)
        {
            _assignments[member.Id] = running;
        }

        SetActivity(group.Id, member.Id, "starting work…");
        RaiseMembersChanged(group.Id);
        var brief = BuildBrief(group, member, posted, body);
        _ = Task.Run(() => RunModelAssignmentAsync(group, member, running, brief));
        AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.StartAssignment: Exit - {member.Name} working in {stateId}");
    }

    /// <summary>A member's first work chat. A reset hands out a fresh suffixed id instead (see <see cref="ResetWorkChat"/>).</summary>
    private static string NewWorkStateId(string groupId, string memberId) => $"groups/{groupId}/{memberId}";

    /// <summary>What the work chat is sent: who it is, what was said, and the work (§4.1).</summary>
    internal string BuildBrief(GroupChatInfo group, GroupMemberInfo member, GroupMessageInfo posted, string body)
    {
        var members = _store.ListMembers(group.Id);
        var names = members.ToDictionary(existing => existing.Id, existing => existing.Name, StringComparer.Ordinal);
        var recent = _store.ListLatestMessages(group.Id, 60).Where(message => message.Seq < posted.Seq).ToList();

        // The discussion since Operator's previous assignment, or the last 30 messages, whichever is shorter.
        var lastAssignment = recent.LastOrDefault(message => message.Kind == GroupMessageKind.Assignment);
        var extract = (lastAssignment == null ? recent : recent.Where(message => message.Seq > lastAssignment.Seq)).TakeLast(30).ToList();

        var builder = new StringBuilder();
        builder.Append($"[Group chat assignment from Operator in #{group.Name}]").Append('\n');
        builder.Append($"You are {member.Name}. Operator has given you this assignment in the group chat. Operator and the other members " +
                           "can see your work in the channel as you go. Do the whole task with your full tools. When you finish, end with a short " +
                           "report for the channel: what you did, what changed, and anything left unresolved.").Append('\n');
        if (extract.Count > 0)
        {
            builder.Append('\n');
            builder.Append("The discussion that led to it:").Append('\n');
            foreach (var message in extract)
            {
                var author = GroupTranscriptView.AuthorName(message.AuthorId, names);
                var text = message.Kind is GroupMessageKind.Work or GroupMessageKind.Tool ? GroupTranscriptView.Condense(message.Text) : message.Text;
                builder.Append($"[{author}{(message.Kind is GroupMessageKind.Work or GroupMessageKind.Tool ? " working" : string.Empty)}] {text}").Append('\n');
            }
        }

        builder.Append('\n');
        builder.Append("Your assignment:").Append('\n');
        builder.Append(body);
        return builder.ToString();
    }

    private async Task RunModelAssignmentAsync(GroupChatInfo group, GroupMemberInfo member, RunningAssignment running, string brief)
    {
        AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.RunModelAssignmentAsync: Entry - {member.Name} assignment {running.Assignment.Id} in {running.WorkStateId}");
        var token = running.Token;
        var status = GroupAssignmentStatus.Done;
        string outcome;
        GroupMessageInfo? lastWork = null;
        try
        {
            var runner = _runner() ?? throw new InvalidOperationException("Chat is not available on this machine right now.");
            await _seedWorkChat(new GroupWorkChatSeed(
                running.WorkStateId,
                $"{member.Name} in #{group.Name}",
                group.Directory,
                member.ProviderKey,
                member.ModelId,
                member.ReasoningEffort,
                WorkSystemPrompt(group, member))).ConfigureAwait(false);

            var next = brief;
            string? closing = null;
            while (next != null)
            {
                token.ThrowIfCancellationRequested();
                var mirror = new WorkMirror(this, group.Id, member, running.Assignment.Id);
                SystemEvents.RaiseConversationGenerationStatusChanged(new ConversationGenerationStatusEventInfo(running.WorkStateId, true, $"{member.Name} working"));
                RemoteConversationTranscript transcript;
                try
                {
                    transcript = await runner.SendMessageWithStreamingAsync(
                        running.WorkStateId,
                        $"{member.Name} in #{group.Name}",
                        group.Directory,
                        next,
                        onTextDelta: mirror.OnDelta,
                        onStreamEvent: mirror.OnEvent,
                        askPermission: request => AskPermissionAsync(group, member, request, token),
                        askQuestion: request => AskQuestionAsync(group, member, request, token),
                        cancellationToken: token).ConfigureAwait(false);
                }
                finally
                {
                    mirror.Finish();
                    lastWork = mirror.LastText ?? lastWork;
                    SystemEvents.RaiseConversationGenerationStatusChanged(new ConversationGenerationStatusEventInfo(running.WorkStateId, false, "Ready"));
                }

                closing = ClosingText(transcript) ?? closing;

                // Operator spoke to the worker while it worked: that is its next message, same assignment.
                next = running.TakeQueued();
                if (next != null)
                {
                    AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.RunModelAssignmentAsync: {member.Name} has a queued message from Operator; continuing the assignment");
                }
            }

            outcome = string.IsNullOrWhiteSpace(closing) ? "Finished, with no closing report." : closing;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            status = GroupAssignmentStatus.Stopped;
            outcome = IsDisposed ? "Automaton stopped while this was running." : "Stopped by Operator.";
            AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.RunModelAssignmentAsync: {member.Name}'s assignment {running.Assignment.Id} stopped");
        }
        catch (Exception ex)
        {
            status = GroupAssignmentStatus.Failed;
            outcome = $"It failed: {ex.Message}";
            AutomatonDebug.LogError($"[GROUPCHAT] GroupChatService.RunModelAssignmentAsync: {member.Name}'s assignment {running.Assignment.Id} failed - {ex.GetType().Name}: {ex.Message}");
        }

        lock (_sync)
        {
            if (_assignments.TryGetValue(member.Id, out var current) && ReferenceEquals(current, running))
            {
                _assignments.Remove(member.Id);
            }
        }

        CancelInteractionsOf(member.Id);
        running.Dispose();
        var latest = _store.FindMember(member.Id) ?? member;
        FinishAssignment(running.Assignment, latest, status, outcome, status == GroupAssignmentStatus.Done ? lastWork : null);
        AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.RunModelAssignmentAsync: Exit - {member.Name} {status}");
    }

    /// <summary>
    /// Ends an assignment and posts its outcome. When the worker's last streamed text is the
    /// outcome itself, that line becomes the outcome rather than being shown twice. Null when
    /// the assignment had already ended.
    /// </summary>
    private GroupMessageInfo? FinishAssignment(GroupAssignmentInfo assignment, GroupMemberInfo member, GroupAssignmentStatus status, string outcome, GroupMessageInfo? lastWork)
    {
        if (!_store.EndAssignment(assignment.Id, status, _clock(), outcome))
        {
            AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.FinishAssignment: assignment {assignment.Id} had already ended");
            return null;
        }

        GroupMessageInfo posted;
        if (lastWork != null && string.Equals(lastWork.Text.Trim(), outcome.Trim(), StringComparison.Ordinal))
        {
            posted = lastWork with { Kind = GroupMessageKind.Outcome };
            Update(posted);
            Pulse(member.GroupId);
        }
        else
        {
            posted = Append(member.GroupId, member.Id, GroupMessageKind.Outcome, assignment.Id, outcome, ConfigDatabaseGroupChatStore.StatusName(status));
        }

        lock (_sync)
        {
            RuntimeLocked(member.GroupId).DeliveredAssignments.Remove(assignment.Id);
        }

        SetActivity(member.GroupId, member.Id, null);
        RaiseMembersChanged(member.GroupId);
        AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.FinishAssignment: {member.Name}'s assignment {assignment.Id} ended {status}, outcome seq {posted.Seq}");
        return posted;
    }

    /// <summary>Operator spoke to a busy member: a model worker gets it as its next message; an agent reads it in its wait.</summary>
    private void ForwardToWorker(GroupMemberInfo member, string text)
    {
        RunningAssignment? running;
        lock (_sync)
        {
            _assignments.TryGetValue(member.Id, out running);
        }

        if (running == null)
        {
            AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.ForwardToWorker: {member.Name} is an agent or has just finished; it reads the message in the channel");
            return;
        }

        running.Enqueue($"[Operator, in the group chat, while you work] {text}");
        AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.ForwardToWorker: queued Operator's message for {member.Name}'s work chat {running.WorkStateId}");
    }

    private string WorkSystemPrompt(GroupChatInfo group, GroupMemberInfo member)
    {
        var basePrompt = string.Empty;
        try
        {
            basePrompt = _baseSystemPrompt() ?? string.Empty;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"[GROUPCHAT] GroupChatService.WorkSystemPrompt: the base prompt could not be read - {ex.Message}");
        }

        return (string.IsNullOrWhiteSpace(basePrompt) ? string.Empty : basePrompt.Trim() + "\n\n") +
               $"## You are {member.Name}, working for a group chat\n" +
               $"This chat is where you do the work Operator assigns you in the group chat #{group.Name}. Each message here is an " +
               "assignment, or Operator speaking to you while you work on one. The group can see your work as you go. Do the whole task " +
               "yourself; when you finish, end with a short report: what you did, what changed, and anything left unresolved.";
    }

    private async Task AskPermissionAsync(GroupChatInfo group, GroupMemberInfo member, PermissionRequest request, CancellationToken token)
    {
        if (request == null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        var what = request.Patterns.Count == 0 ? request.Permission : $"{request.Permission}: {string.Join(", ", request.Patterns.Take(3))}";
        AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.AskPermissionAsync: {member.Name} asks for {what}");
        var answer = await AskOperatorAsync(group, member, "permission", $"{member.Name} wants permission for {what}", new[] { AllowAnswer, DenyAnswer }, false, null, token).ConfigureAwait(false);
        if (!string.Equals(answer, AllowAnswer, StringComparison.OrdinalIgnoreCase))
        {
            AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.AskPermissionAsync: Operator denied {member.Name} {what}");
            throw new UnauthorizedAccessException($"Operator denied permission for {what}.");
        }

        AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.AskPermissionAsync: Operator allowed {member.Name} {what}");
    }

    private async Task<QuestionResponse> AskQuestionAsync(GroupChatInfo group, GroupMemberInfo member, QuestionRequest request, CancellationToken token)
    {
        if (request == null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.AskQuestionAsync: {member.Name} asks '{request.Question}' ({request.Options.Count} option(s))");
        var options = request.Options.Select(option => option.Label).Where(label => !string.IsNullOrWhiteSpace(label)).ToList();
        var answer = await AskOperatorAsync(group, member, "question", request.Question, options, request.MultiSelect, QuestionRequest.AnswerTimeout, token).ConfigureAwait(false);
        if (answer == null)
        {
            AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.AskQuestionAsync: {member.Name}'s question went unanswered");
            return QuestionResponse.Unanswered();
        }

        var selected = options.Where(option => answer.Split(',').Select(part => part.Trim()).Contains(option, StringComparer.OrdinalIgnoreCase)).ToList();
        return new QuestionResponse { Answer = answer, SelectedOptions = selected };
    }

    /// <summary>Puts a card in the channel and waits for Operator. Null when it timed out.</summary>
    private async Task<string?> AskOperatorAsync(GroupChatInfo group, GroupMemberInfo member, string kind, string prompt, IReadOnlyList<string> options, bool multiSelect, TimeSpan? timeout, CancellationToken token)
    {
        var pending = new PendingInteraction(new GroupInteraction(Guid.NewGuid().ToString("N"), group.Id, member.Id, member.Name, kind, prompt, options, multiSelect, _clock()));
        lock (_sync)
        {
            _interactions[pending.Card.Id] = pending;
        }

        SetActivity(group.Id, member.Id, kind == "permission" ? "waiting for permission" : "asking Operator");
        Raise(() => InteractionsChanged?.Invoke(group.Id), "InteractionsChanged");
        try
        {
            return timeout == null
                ? await pending.Answer.Task.WaitAsync(token).ConfigureAwait(false)
                : await pending.Answer.Task.WaitAsync(timeout.Value, token).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return null;
        }
        finally
        {
            bool removed;
            lock (_sync)
            {
                removed = _interactions.Remove(pending.Card.Id);
            }

            if (removed)
            {
                Raise(() => InteractionsChanged?.Invoke(group.Id), "InteractionsChanged");
            }

            SetActivity(group.Id, member.Id, "working…");
        }
    }

    private void CancelInteractionsOf(string memberId)
    {
        List<PendingInteraction> ending;
        lock (_sync)
        {
            ending = _interactions.Values.Where(pending => pending.Card.MemberId == memberId).ToList();
            foreach (var pending in ending)
            {
                _interactions.Remove(pending.Card.Id);
            }
        }

        foreach (var pending in ending)
        {
            pending.Answer.TrySetCanceled();
            Raise(() => InteractionsChanged?.Invoke(pending.Card.GroupId), "InteractionsChanged");
        }
    }

    private static string? ClosingText(RemoteConversationTranscript? transcript)
    {
        var last = transcript?.Messages?
            .Where(message => message.Role == "assistant")
            .Select(message => ConversationSearchService.StripReasoning(message.Content).Trim())
            .LastOrDefault(text => text.Length > 0);
        return string.IsNullOrWhiteSpace(last) ? null : last;
    }

    /// <summary>The default work chat seeding: creates it, or points an existing one at the member's current model.</summary>
    private static async Task SeedWorkChatAsync(GroupWorkChatSeed seed)
    {
        var persistence = new ConversationPersistenceService(seed.StateId);
        var state = await persistence.LoadStateAsync().ConfigureAwait(false);
        if (state == null)
        {
            state = new ConversationState
            {
                SessionId = Guid.NewGuid().ToString(),
                Agent = "group-worker",
                Directory = seed.Directory,
                Worktree = seed.Directory,
                DisplayName = seed.DisplayName,
                // Operator is in the channel to answer a prompt, but the global override can still
                // ask; FULL here matches background and Director workers.
                FullPermissionMode = true,
                Messages = new List<Message>
                {
                    new() { Id = Guid.NewGuid().ToString(), Role = "system", Content = seed.SystemPrompt }
                }
            };
            AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.SeedWorkChatAsync: creating {seed.StateId}");
        }
        else
        {
            AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.SeedWorkChatAsync: continuing {seed.StateId} ({state.Messages?.Count ?? 0} message(s))");
        }

        // A member whose model was changed carries on in the same work chat on the new model.
        state.SelectedProviderKey = seed.ProviderKey;
        state.SelectedModelId = seed.ModelId;
        state.ReasoningEffort = seed.ReasoningEffort;
        state.Directory = string.IsNullOrWhiteSpace(state.Directory) ? seed.Directory : state.Directory;
        state.Worktree = string.IsNullOrWhiteSpace(state.Worktree) ? state.Directory : state.Worktree;
        if (!await persistence.SaveStateAsync(state).ConfigureAwait(false))
        {
            throw new InvalidOperationException($"The work chat {seed.StateId} could not be saved.");
        }
    }

    /// <summary>
    /// Mirrors one send of a work chat into the channel: streamed text becomes work lines,
    /// each tool call a tool line whose result is filled in when it arrives. Live text is
    /// announced as it grows and only written to the store when the line is complete, so a
    /// long reply is not rewritten in config.db on every token.
    /// </summary>
    private sealed class WorkMirror
    {
        private static readonly TimeSpan LiveInterval = TimeSpan.FromMilliseconds(250);

        private readonly GroupChatService _service;
        private readonly string _groupId;
        private readonly GroupMemberInfo _member;
        private readonly string _assignmentId;
        private readonly object _gate = new();
        private readonly StringBuilder _segment = new();
        private readonly List<GroupMessageInfo> _openTools = new();
        private GroupMessageInfo? _segmentMessage;
        private DateTimeOffset _lastLive = DateTimeOffset.MinValue;

        public WorkMirror(GroupChatService service, string groupId, GroupMemberInfo member, string assignmentId)
        {
            _service = service;
            _groupId = groupId;
            _member = member;
            _assignmentId = assignmentId;
        }

        /// <summary>The last text line written, which may turn out to be the outcome.</summary>
        public GroupMessageInfo? LastText { get; private set; }

        public void OnDelta(string delta)
        {
            if (string.IsNullOrEmpty(delta))
            {
                return;
            }

            GroupMessageInfo? toAnnounce = null;
            var create = false;
            string text;
            lock (_gate)
            {
                _segment.Append(delta);
                text = ConversationSearchService.StripReasoning(_segment.ToString()).Trim();
                if (text.Length == 0)
                {
                    return;
                }

                if (_segmentMessage == null)
                {
                    create = true;
                }
                else if (_service._clock() - _lastLive >= LiveInterval)
                {
                    _segmentMessage = _segmentMessage with { Text = text };
                    toAnnounce = _segmentMessage;
                    _lastLive = _service._clock();
                }
            }

            if (create)
            {
                var created = _service.Append(_groupId, _member.Id, GroupMessageKind.Work, _assignmentId, text, null);
                lock (_gate)
                {
                    _segmentMessage = created;
                    LastText = created;
                    _lastLive = _service._clock();
                }

                _service.SetActivity(_groupId, _member.Id, "writing…");
                return;
            }

            if (toAnnounce != null)
            {
                Raise(() => _service.MessageUpdated?.Invoke(toAnnounce), "MessageUpdated");
            }
        }

        public void OnEvent(RemoteConversationStreamEvent streamEvent)
        {
            if (streamEvent == null)
            {
                return;
            }

            switch (streamEvent.Kind)
            {
                case "tool_call_started":
                    CloseSegment();
                    var summary = Summarize(streamEvent.ToolName, streamEvent.ToolArguments);
                    var line = _service.Append(_groupId, _member.Id, GroupMessageKind.Tool, _assignmentId, $"▸ {summary}", Arguments(streamEvent.ToolArguments));
                    lock (_gate)
                    {
                        _openTools.Add(line);
                    }

                    _service.SetActivity(_groupId, _member.Id, "working: " + GroupTranscriptView.Condense(summary.Length > 60 ? summary[..60] : summary));
                    break;

                case "tool_call_completed":
                    CloseTool(streamEvent.ToolName, "✓", Truncate(streamEvent.ToolResult?.Output));
                    break;

                case "tool_call_failed":
                    CloseTool(streamEvent.ToolName, "✗", Truncate(streamEvent.ErrorMessage));
                    break;

                case "provider_retrying":
                case "turn_incomplete":
                case "context_overflow":
                    if (!string.IsNullOrWhiteSpace(streamEvent.ErrorMessage))
                    {
                        _service.SetActivity(_groupId, _member.Id, GroupTranscriptView.Condense(streamEvent.ErrorMessage.Length > 80 ? streamEvent.ErrorMessage[..80] : streamEvent.ErrorMessage));
                    }

                    break;
            }
        }

        /// <summary>Writes out what is still open when the send ends.</summary>
        public void Finish()
        {
            CloseSegment();
            List<GroupMessageInfo> unfinished;
            lock (_gate)
            {
                unfinished = _openTools.ToList();
                _openTools.Clear();
            }

            foreach (var tool in unfinished)
            {
                _service.Update(tool with { Text = tool.Text.Replace("▸", "◦") });
            }
        }

        private void CloseSegment()
        {
            GroupMessageInfo? finished;
            lock (_gate)
            {
                if (_segmentMessage == null)
                {
                    _segment.Clear();
                    return;
                }

                var text = ConversationSearchService.StripReasoning(_segment.ToString()).Trim();
                finished = _segmentMessage with { Text = text };
                LastText = finished;
                _segmentMessage = null;
                _segment.Clear();
            }

            _service.Update(finished);
        }

        private void CloseTool(string? toolName, string mark, string? result)
        {
            GroupMessageInfo? open;
            lock (_gate)
            {
                open = _openTools.FirstOrDefault(line => toolName == null || line.Text.StartsWith($"▸ {toolName}", StringComparison.Ordinal)) ?? _openTools.FirstOrDefault();
                if (open != null)
                {
                    _openTools.Remove(open);
                }
            }

            if (open == null)
            {
                return;
            }

            var detail = string.IsNullOrWhiteSpace(open.Detail) ? result : open.Detail + "\n\n" + result;
            _service.Update(open with { Text = mark + open.Text[1..], Detail = detail });
        }

        private static string Summarize(string? tool, Dictionary<string, object>? arguments)
        {
            var name = string.IsNullOrWhiteSpace(tool) ? "tool" : tool;
            if (arguments == null || arguments.Count == 0)
            {
                return name;
            }

            foreach (var key in new[] { "file_path", "filePath", "path", "pattern", "command", "url", "query", "goalId", "action" })
            {
                if (arguments.TryGetValue(key, out var value) && value != null && Flat(value) is { Length: > 0 } text)
                {
                    return $"{name} {Clip(text, 120)}";
                }
            }

            var first = arguments.Values.Select(value => value == null ? null : Flat(value)).FirstOrDefault(text => !string.IsNullOrWhiteSpace(text));
            return first == null ? name : $"{name} {Clip(first, 120)}";
        }

        private static string Flat(object value)
        {
            var text = value is JsonElement element
                ? element.ValueKind == JsonValueKind.String ? element.GetString() ?? string.Empty : element.GetRawText()
                : value.ToString() ?? string.Empty;
            return text.Replace("\r", " ").Replace("\n", " ").Trim();
        }

        private static string Clip(string text, int length) => text.Length <= length ? text : text[..(length - 1)] + "…";

        private static string? Arguments(Dictionary<string, object>? arguments)
        {
            if (arguments == null || arguments.Count == 0)
            {
                return null;
            }

            try
            {
                return Truncate(JsonSerializer.Serialize(arguments, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogWarning($"[GROUPCHAT] WorkMirror.Arguments: could not show the arguments - {ex.Message}");
                return null;
            }
        }

        private static string? Truncate(string? text) =>
            text == null ? null : text.Length <= ToolDetailLimit ? text : text[..ToolDetailLimit] + $"\n… ({text.Length - ToolDetailLimit:N0} more characters)";
    }

    /// <summary>A model member's assignment in flight.</summary>
    private sealed class RunningAssignment : IDisposable
    {
        private readonly CancellationTokenSource _cancellation;
        private readonly ConcurrentQueue<string> _queued = new();

        public RunningAssignment(GroupAssignmentInfo assignment, string memberId, string workStateId, CancellationTokenSource cancellation)
        {
            Assignment = assignment;
            MemberId = memberId;
            WorkStateId = workStateId;
            _cancellation = cancellation;
            Token = cancellation.Token;
        }

        public GroupAssignmentInfo Assignment { get; }

        public string MemberId { get; }

        public string WorkStateId { get; }

        public CancellationToken Token { get; }

        public void Enqueue(string text) => _queued.Enqueue(text);

        /// <summary>Everything Operator said while the last send ran, as one message, or null.</summary>
        public string? TakeQueued()
        {
            var parts = new List<string>();
            while (_queued.TryDequeue(out var text))
            {
                parts.Add(text);
            }

            return parts.Count == 0 ? null : string.Join("\n\n", parts);
        }

        public void Cancel()
        {
            try
            {
                _cancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already finished.
            }
        }

        public void Dispose() => _cancellation.Dispose();
    }

    private sealed class PendingInteraction
    {
        public PendingInteraction(GroupInteraction card)
        {
            Card = card;
        }

        public GroupInteraction Card { get; }

        public TaskCompletionSource<string?> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
