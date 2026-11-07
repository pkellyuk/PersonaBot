using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Automaton.Core.Services.GroupChat;

public sealed partial class GroupChatService
{
    /// <summary>How long an agent may go unseen and still be given turns.</summary>
    public static readonly TimeSpan AgentPresenceWindow = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Cancels the discussion running in the group (the toolbar's Stop all). Assignments keep
    /// going: they have their own Stop.
    /// </summary>
    public bool StopDiscussion(string groupId)
    {
        AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.StopDiscussion: Entry - group={groupId}");
        CancellationTokenSource? discussion;
        lock (_sync)
        {
            if (string.IsNullOrWhiteSpace(groupId) || !_groups.TryGetValue(groupId, out var runtime) || runtime.Discussion == null)
            {
                AutomatonDebug.Log("[GROUPCHAT] GroupChatService.StopDiscussion: Exit - nothing running");
                return false;
            }

            discussion = runtime.Discussion;
        }

        try
        {
            discussion.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Finished between the lookup and the cancel.
        }

        AutomatonDebug.Log("[GROUPCHAT] GroupChatService.StopDiscussion: Exit - cancelled");
        return true;
    }

    /// <summary>
    /// Starts the rounds that follow a message of Operator's. One still running is cancelled first and
    /// awaited, so two discussions never overlap in one group.
    /// </summary>
    private void StartDiscussion(string groupId, long triggerSeq, IReadOnlyList<string> addressedIds)
    {
        CancellationTokenSource? previous;
        Task previousTask;
        CancellationTokenSource current;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            var runtime = RuntimeLocked(groupId);
            previous = runtime.Discussion;
            previousTask = runtime.DiscussionTask;
            current = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            runtime.Discussion = current;
            runtime.DiscussionTask = Task.Run(async () =>
            {
                if (previous != null)
                {
                    AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.StartDiscussion: Operator posted again in {groupId}; cancelling the discussion still running");
                    try
                    {
                        previous.Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                    }

                    try
                    {
                        await previousTask.ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.StartDiscussion: the previous discussion ended with {ex.GetType().Name}");
                    }
                }

                await RunDiscussionAsync(groupId, triggerSeq, addressedIds, current).ConfigureAwait(false);
            });
        }

        Raise(() => ActivityChanged?.Invoke(groupId), "ActivityChanged");
    }

    private async Task RunDiscussionAsync(string groupId, long triggerSeq, IReadOnlyList<string> addressedIds, CancellationTokenSource discussion)
    {
        var token = discussion.Token;
        AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.RunDiscussionAsync: Entry - group={groupId}, trigger seq={triggerSeq}, addressed={addressedIds.Count}");
        try
        {
            var group = _store.FindGroup(groupId);
            if (group == null)
            {
                AutomatonDebug.Log("[GROUPCHAT] GroupChatService.RunDiscussionAsync: Exit - the group is gone");
                return;
            }

            var addressed = new HashSet<string>(addressedIds, StringComparer.Ordinal);
            var priority = addressedIds.ToList();
            for (var round = 1; round <= group.RoundCap; round++)
            {
                token.ThrowIfCancellationRequested();
                var members = _store.ListMembers(groupId);
                var busy = BusyMemberIds(groupId);
                var order = RoundOrder(members, priority, busy, addressed, round);
                AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.RunDiscussionAsync: round {round}/{group.RoundCap} - order [{string.Join(", ", order.Select(member => member.Name))}]");
                if (order.Count == 0)
                {
                    AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.RunDiscussionAsync: round {round} has nobody to ask (members={members.Count}, busy={busy.Count})");
                    break;
                }

                var replied = 0;
                var named = new List<string>();
                foreach (var listed in order)
                {
                    token.ThrowIfCancellationRequested();

                    // Re-read: Operator may have quietened, removed or assigned it since the round began.
                    var member = _store.FindMember(listed.Id);
                    if (member == null || BusyMemberIds(groupId).Contains(member.Id))
                    {
                        AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.RunDiscussionAsync: skipping {listed.Name} - {(member == null ? "removed" : "now busy")}");
                        continue;
                    }

                    var mustAnswer = round == 1 && addressed.Contains(member.Id);
                    if (member.Mode == GroupMemberMode.Quiet && !mustAnswer)
                    {
                        AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.RunDiscussionAsync: skipping {member.Name} - quiet");
                        continue;
                    }

                    var reply = await TakeTurnAsync(group, member, round, mayPass: !mustAnswer, token).ConfigureAwait(false);
                    if (reply == null)
                    {
                        continue;
                    }

                    replied++;
                    foreach (var mentioned in GroupMentions.Named(reply, _store.ListMembers(groupId)))
                    {
                        if (mentioned.Id != member.Id && !named.Contains(mentioned.Id))
                        {
                            named.Add(mentioned.Id);
                        }
                    }
                }

                if (replied == 0)
                {
                    AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.RunDiscussionAsync: everyone passed in round {round}; the discussion is over");
                    break;
                }

                if (round == group.RoundCap)
                {
                    AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.RunDiscussionAsync: round cap {group.RoundCap} reached");
                }

                priority = named;
            }

            AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.RunDiscussionAsync: Exit - group={groupId} finished");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.RunDiscussionAsync: Exit - group={groupId} cancelled (Operator posted again, Stop all, or shutdown)");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[GROUPCHAT] GroupChatService.RunDiscussionAsync: Exit - group={groupId} failed - {ex.GetType().Name}: {ex.Message}");
            TryPostSystem(groupId, $"The discussion stopped: {ex.Message}");
        }
        finally
        {
            lock (_sync)
            {
                if (_groups.TryGetValue(groupId, out var runtime) && ReferenceEquals(runtime.Discussion, discussion))
                {
                    runtime.Discussion = null;
                }
            }

            discussion.Dispose();
            ClearChatActivity(groupId);
        }
    }

    /// <summary>
    /// Who is asked in a round, in order: the addressed or named members first, then the
    /// roster. Busy members never; quiet ones only when Operator addressed them in round 1.
    /// </summary>
    internal static List<GroupMemberInfo> RoundOrder(
        IReadOnlyList<GroupMemberInfo> members,
        IReadOnlyList<string> priority,
        IReadOnlySet<string> busy,
        IReadOnlySet<string> addressed,
        int round)
    {
        var eligible = members
            .Where(member => !busy.Contains(member.Id))
            .Where(member => member.Mode == GroupMemberMode.Chat || (round == 1 && addressed.Contains(member.Id)))
            .ToList();

        var ordered = new List<GroupMemberInfo>();
        foreach (var id in priority)
        {
            var member = eligible.FirstOrDefault(candidate => candidate.Id == id);
            if (member != null && !ordered.Contains(member))
            {
                ordered.Add(member);
            }
        }

        ordered.AddRange(eligible.Where(member => !ordered.Contains(member)));
        return ordered;
    }

    /// <summary>One member's turn in a round. Returns its reply, or null when it passed, failed or timed out.</summary>
    private async Task<string?> TakeTurnAsync(GroupChatInfo group, GroupMemberInfo member, int round, bool mayPass, CancellationToken token)
    {
        AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.TakeTurnAsync: Entry - {member.Name} ({member.Kind}) in #{group.Name}, round {round}, mayPass={mayPass}");
        var note = TurnNote(group, round, mayPass);
        return member.Kind == GroupMemberKind.Agent
            ? await TakeAgentTurnAsync(group, member, round, mayPass, note, token).ConfigureAwait(false)
            : await TakeModelTurnAsync(group, member, round, mayPass, note, token).ConfigureAwait(false);
    }

    internal static string TurnNote(GroupChatInfo group, int round, bool mayPass)
    {
        if (!mayPass)
        {
            return "Operator asked you directly. Reply to him now.";
        }

        return round == 1
            ? "Your turn to reply in the group chat. If you have nothing useful to add, call pass."
            : $"Round {round} of {group.RoundCap}. Reply only if you have something new to add, such as answering another member; otherwise call pass.";
    }

    private async Task<string?> TakeModelTurnAsync(GroupChatInfo group, GroupMemberInfo member, int round, bool mayPass, string note, CancellationToken token)
    {
        var runner = _runner();
        if (runner == null)
        {
            AutomatonDebug.LogWarning($"[GROUPCHAT] GroupChatService.TakeModelTurnAsync: Exit - no conversation runner for {member.Name}");
            TryPostSystem(group.Id, $"{member.Name} could not answer: chat is not available on this machine right now.");
            return null;
        }

        if (string.IsNullOrWhiteSpace(member.ProviderKey) || string.IsNullOrWhiteSpace(member.ModelId))
        {
            AutomatonDebug.LogWarning($"[GROUPCHAT] GroupChatService.TakeModelTurnAsync: Exit - {member.Name} has no model");
            TryPostSystem(group.Id, $"{member.Name} has no model set. Choose one from its menu.");
            return null;
        }

        var (contextTokens, outputTokens) = ContextOf(member);
        var request = GroupTranscriptView.Build(new GroupViewInput(
            group,
            _store.ListMembers(group.Id),
            BusyMemberIds(group.Id),
            member,
            _store.ListLatestMessages(group.Id, ViewMessageLimit),
            contextTokens,
            outputTokens,
            note));

        var turn = new GroupTurn(group.Id, member.Name, GroupChatToolPolicy.AllowedFor(mayPass), mayPass);
        var live = new StringBuilder();
        SetActivity(group.Id, member.Id, "typing…");
        try
        {
            var result = await runner.RunGroupTurnAsync(
                new GroupTurnRequest(group.Id, member.Id, member.Name, member.ProviderKey, member.ModelId, member.ReasoningEffort, group.Directory, request, turn),
                onTextDelta: delta =>
                {
                    if (string.IsNullOrEmpty(delta))
                    {
                        return;
                    }

                    string text;
                    lock (live)
                    {
                        live.Append(delta);
                        text = live.ToString();
                    }

                    var shown = ConversationSearchService.StripReasoning(text);
                    Raise(() => LiveText?.Invoke(group.Id, member.Id, shown), "LiveText");
                },
                onStreamEvent: streamEvent =>
                {
                    if (streamEvent?.Kind == "tool_call_started" && !string.IsNullOrWhiteSpace(streamEvent.ToolName) &&
                        !string.Equals(streamEvent.ToolName, GroupChatToolPolicy.PassToolId, StringComparison.OrdinalIgnoreCase))
                    {
                        SetActivity(group.Id, member.Id, $"looking: {streamEvent.ToolName}");
                    }
                },
                cancellationToken: token).ConfigureAwait(false);

            if (result.Passed || string.IsNullOrWhiteSpace(result.Text))
            {
                AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.TakeModelTurnAsync: Exit - {member.Name} passed in round {round}");
                SetActivity(group.Id, member.Id, "passed");
                return null;
            }

            var text = StripOwnTag(result.Text, member.Name);
            Append(group.Id, member.Id, GroupMessageKind.Chat, null, text, null);
            SetActivity(group.Id, member.Id, null);
            AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.TakeModelTurnAsync: Exit - {member.Name} replied in round {round}, {text.Length} char(s)");
            return text;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.TakeModelTurnAsync: {member.Name}'s turn was cancelled");
            SetActivity(group.Id, member.Id, null);
            throw;
        }
        catch (Exception ex)
        {
            // One member failing is not the discussion failing: it counts as a pass, and says why.
            AutomatonDebug.LogError($"[GROUPCHAT] GroupChatService.TakeModelTurnAsync: Exit - {member.Name} failed in round {round} - {ex.GetType().Name}: {ex.Message}");
            SetActivity(group.Id, member.Id, "failed");
            TryPostSystem(group.Id, $"{member.Name} could not answer: {ex.Message}");
            return null;
        }
        finally
        {
            Raise(() => LiveText?.Invoke(group.Id, member.Id, string.Empty), "LiveText");
        }
    }

    /// <summary>
    /// The member's context window and output allowance, from its provider in the live config.
    /// A provider that names neither gets a cautious window.
    /// </summary>
    private (int Context, int Output) ContextOf(GroupMemberInfo member)
    {
        const int defaultContext = 32768;
        const int defaultOutput = 4096;
        var config = _config();
        if (config?.Providers == null || string.IsNullOrWhiteSpace(member.ProviderKey) ||
            !config.Providers.TryGetValue(member.ProviderKey, out var provider) || provider == null)
        {
            return (defaultContext, defaultOutput);
        }

        var context = provider.MaxContextTokens is > 0 ? provider.MaxContextTokens.Value : defaultContext;
        var output = provider.MaxOutputTokens is > 0 ? Math.Min(provider.MaxOutputTokens.Value, context / 2) : Math.Min(defaultOutput, context / 4);
        return (context, output);
    }

    /// <summary>Takes off a "[Qwen]" a model put in front of its own reply, copying the tags it reads.</summary>
    internal static string StripOwnTag(string text, string name)
    {
        var trimmed = (text ?? string.Empty).Trim();
        foreach (var tag in new[] { $"[{name}]", $"{name}:", $"**{name}:**", $"**{name}**:" })
        {
            if (trimmed.StartsWith(tag, StringComparison.OrdinalIgnoreCase))
            {
                return trimmed[tag.Length..].TrimStart();
            }
        }

        return trimmed;
    }

    private void TryPostSystem(string groupId, string text)
    {
        try
        {
            if (_store.FindGroup(groupId) != null)
            {
                PostSystem(groupId, text);
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"[GROUPCHAT] GroupChatService.TryPostSystem: could not post to {groupId} - {ex.Message}");
        }
    }

    /// <summary>Clears typing and passed markers once a discussion is over. Busy work keeps its own.</summary>
    private void ClearChatActivity(string groupId)
    {
        var busy = BusyMemberIds(groupId);
        var cleared = 0;
        lock (_sync)
        {
            if (_groups.TryGetValue(groupId, out var runtime))
            {
                foreach (var memberId in runtime.Activity.Keys.Where(id => !busy.Contains(id)).ToList())
                {
                    runtime.Activity.Remove(memberId);
                    cleared++;
                }
            }
        }

        // Raised even when nothing was cleared: the discussion flag itself changed.
        AutomatonDebug.Log($"[GROUPCHAT] GroupChatService.ClearChatActivity: group={groupId}, {cleared} marker(s) cleared");
        Raise(() => ActivityChanged?.Invoke(groupId), "ActivityChanged");
    }
}
