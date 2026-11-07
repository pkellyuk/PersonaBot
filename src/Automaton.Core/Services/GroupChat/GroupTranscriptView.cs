using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Automaton.Core.Interfaces;

namespace Automaton.Core.Services.GroupChat;

/// <summary>Everything a member's request is built from.</summary>
/// <param name="Messages">The channel's recent messages, oldest first.</param>
/// <param name="BusyMemberIds">Members working on an assignment right now.</param>
/// <param name="ContextTokens">The member's context window.</param>
/// <param name="OutputTokens">What its reply may use of that window.</param>
/// <param name="TurnNote">What this turn asks of it ("Round 2 of 3: reply or pass").</param>
public sealed record GroupViewInput(
    GroupChatInfo Group,
    IReadOnlyList<GroupMemberInfo> Members,
    IReadOnlySet<string> BusyMemberIds,
    GroupMemberInfo Self,
    IReadOnlyList<GroupMessageInfo> Messages,
    int ContextTokens,
    int OutputTokens,
    string TurnNote);

/// <summary>
/// Builds one member's request from the channel log, from that member's point of view
/// (MULTICHAT.md §3.3). Its own messages are assistant turns; everyone else's, Operator's
/// included, are user turns tagged <c>[Name]</c>, merged so roles alternate. Other members'
/// assignment work is condensed to a line per step. The oldest lines are dropped to fit the
/// member's context, but the system prompt and Operator's latest message always stay.
/// </summary>
public static class GroupTranscriptView
{
    /// <summary>The longest a condensed work line gets.</summary>
    public const int CondensedWorkLength = 240;

    /// <summary>Kept free of the window besides the output allowance, for the estimate's error.</summary>
    private const int SafetyTokens = 512;

    public static List<Message> Build(GroupViewInput input)
    {
        if (input == null)
        {
            throw new ArgumentNullException(nameof(input));
        }

        var system = BuildSystemPrompt(input);
        var lines = Render(input);

        var budget = Math.Max(1024, input.ContextTokens - input.OutputTokens - SafetyTokens - CompressionSupport.EstimateTextTokens(system) - CompressionSupport.EstimateTextTokens(input.TurnNote));
        var kept = Fit(lines, budget, out var dropped);

        var request = new List<Message> { NewMessage("system", system) };
        if (dropped > 0)
        {
            request.Add(NewMessage("user", $"[Automaton] {dropped} earlier message(s) are not shown."));
        }

        foreach (var line in kept)
        {
            Append(request, line.Role, line.Text);
        }

        // The request ends on a user turn that says what this turn is for.
        Append(request, "user", "[Automaton] " + input.TurnNote);
        AutomatonDebug.Log($"[GROUPCHAT] GroupTranscriptView.Build: {input.Self.Name} in '{input.Group.Name}' - {input.Messages.Count} channel message(s), {kept.Count} line(s) kept, {dropped} dropped, {request.Count} request message(s), budget={budget}");
        return request;
    }

    /// <summary>The group preamble, roster and directory (§3.4).</summary>
    public static string BuildSystemPrompt(GroupViewInput input)
    {
        if (input == null)
        {
            throw new ArgumentNullException(nameof(input));
        }

        var name = input.Self.Name;
        var builder = new StringBuilder();
        builder.Append($"You are {name}, one of several AI members of a group chat with Operator and the other members listed below. " +
                           "Messages from others are tagged [Name]. Speak only as yourself, and never write messages for other members " +
                           "or start your reply with a [Name] tag. Keep replies short and conversational, as in a team chat. Say when you agree, " +
                           "and don't repeat what someone else has already said. You cannot assign work, and nor can the other members: only Operator can. " +
                           $"You may suggest who should do what. If you have nothing useful to add, call the {GroupChatToolPolicy.PassToolId} tool " +
                           "(or reply with exactly PASS). While chatting you have read-only tools only.").Append('\n');
        builder.Append('\n');
        builder.Append($"Group: #{input.Group.Name}").Append('\n');
        builder.Append("Members:").Append('\n');
        builder.Append("- Operator (the human; the only one who assigns work)").Append('\n');
        foreach (var member in input.Members)
        {
            var self = string.Equals(member.Id, input.Self.Id, StringComparison.Ordinal) ? " - this is you" : string.Empty;
            builder.Append($"- {member.Name} ({Describe(member)}, {ModeText(member, input.BusyMemberIds)}){self}").Append('\n');
        }

        builder.Append('\n');
        builder.Append($"Working directory: {input.Group.Directory}").Append('\n');
        builder.Append($"Now: {DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm zzz", CultureInfo.InvariantCulture)}").Append('\n');
        return builder.ToString().TrimEnd();
    }

    /// <summary>How a member's mode reads to the others.</summary>
    public static string ModeText(GroupMemberInfo member, IReadOnlySet<string> busy)
    {
        if (member == null)
        {
            throw new ArgumentNullException(nameof(member));
        }

        if (busy != null && busy.Contains(member.Id))
        {
            return "busy on an assignment";
        }

        return member.Mode == GroupMemberMode.Quiet ? "quiet" : "chatting";
    }

    private static string Describe(GroupMemberInfo member) =>
        member.Kind == GroupMemberKind.Agent
            ? "external agent"
            : string.IsNullOrWhiteSpace(member.ModelId) ? "model" : $"model {member.ModelId}";

    private sealed record Line(string Role, string Text, bool IsOperatorsLatest);

    private static List<Line> Render(GroupViewInput input)
    {
        var names = input.Members.ToDictionary(member => member.Id, member => member.Name, StringComparer.Ordinal);
        var latestOperator = input.Messages.LastOrDefault(message => message.AuthorId == GroupAuthors.Operator)?.Id;
        var lines = new List<Line>();

        foreach (var message in input.Messages)
        {
            var mine = string.Equals(message.AuthorId, input.Self.Id, StringComparison.Ordinal);
            var author = AuthorName(message.AuthorId, names);
            var isOperatorsLatest = string.Equals(message.Id, latestOperator, StringComparison.Ordinal);
            switch (message.Kind)
            {
                case GroupMessageKind.Chat:
                    lines.Add(mine
                        ? new Line("assistant", message.Text, false)
                        : new Line("user", $"[{author}] {message.Text}", isOperatorsLatest));
                    break;

                case GroupMessageKind.Assignment:
                    lines.Add(new Line("user", $"[{author}, assigning work] {message.Text}", isOperatorsLatest));
                    break;

                case GroupMessageKind.Work:
                case GroupMessageKind.Tool:
                    // A worker's own steps live in its work chat; the channel shows it the outcome.
                    if (!mine)
                    {
                        lines.Add(new Line("user", $"[{author} working] {Condense(message.Text)}", false));
                    }

                    break;

                case GroupMessageKind.Outcome:
                    lines.Add(mine
                        ? new Line("assistant", $"(Result of my assignment) {message.Text}", false)
                        : new Line("user", $"[{author}, assignment result] {message.Text}", false));
                    break;

                default:
                    lines.Add(new Line("user", $"[Automaton] {message.Text}", false));
                    break;
            }
        }

        return lines;
    }

    private static List<Line> Fit(List<Line> lines, int budget, out int dropped)
    {
        var kept = new List<Line>();
        var used = 0;
        dropped = 0;
        for (var index = lines.Count - 1; index >= 0; index--)
        {
            var line = lines[index];
            var cost = CompressionSupport.EstimateTextTokens(line.Text) + 4;
            if (used + cost > budget && !line.IsOperatorsLatest)
            {
                // Everything older goes too, except Operator's latest message if it is further back.
                for (var older = index; older >= 0; older--)
                {
                    if (lines[older].IsOperatorsLatest)
                    {
                        kept.Insert(0, lines[older]);
                    }
                    else
                    {
                        dropped++;
                    }
                }

                break;
            }

            used += cost;
            kept.Insert(0, line);
        }

        return kept;
    }

    private static void Append(List<Message> request, string role, string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        var last = request[^1];

        // The system prompt never takes a merge; a request's first turn after it is the user's.
        if (last.Role == role && last.Role != "system")
        {
            last.Content = last.Content + "\n\n" + text;
            return;
        }

        if (last.Role == "system" && role == "assistant")
        {
            request.Add(NewMessage("user", "[Automaton] (the conversation so far)"));
        }

        request.Add(NewMessage(role, text));
    }

    /// <summary>A work line shortened for the members who are not doing the work.</summary>
    public static string Condense(string? text)
    {
        var flat = (text ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
        while (flat.Contains("  ", StringComparison.Ordinal))
        {
            flat = flat.Replace("  ", " ", StringComparison.Ordinal);
        }

        return flat.Length <= CondensedWorkLength ? flat : flat[..(CondensedWorkLength - 1)] + "…";
    }

    public static string AuthorName(string authorId, IReadOnlyDictionary<string, string> names)
    {
        if (string.Equals(authorId, GroupAuthors.Operator, StringComparison.Ordinal))
        {
            return GroupAuthors.OperatorName;
        }

        if (string.Equals(authorId, GroupAuthors.System, StringComparison.Ordinal))
        {
            return "Automaton";
        }

        return names != null && names.TryGetValue(authorId, out var name) ? name : "Former member";
    }

    private static Message NewMessage(string role, string content) => new()
    {
        Id = Guid.NewGuid().ToString(),
        Role = role,
        Content = content
    };
}
