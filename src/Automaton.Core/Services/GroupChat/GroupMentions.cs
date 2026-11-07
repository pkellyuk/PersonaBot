using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Automaton.Core.Services.GroupChat;

/// <summary>Fixed limits for group chats.</summary>
public static class GroupChatLimits
{
    public const int DefaultRoundCap = 3;

    public const int MaxRoundCap = 10;

    public const int MaxNameLength = 32;

    public const int MaxMessageLength = 20000;

    /// <summary>How long an agent member has to take its turn in a round (§3.2).</summary>
    public static readonly TimeSpan AgentTurnTimeout = TimeSpan.FromSeconds(90);

    /// <summary>The longest one <c>group_wait</c> blocks, under the MCP clients' own tool timeouts (§6.2).</summary>
    public static readonly TimeSpan MaxWaitTimeout = TimeSpan.FromSeconds(50);
}

/// <summary>What the <c>@mentions</c> in a message of Operator's mean (MULTICHAT.md §3.1).</summary>
/// <param name="Leading">Members named at the very start: an assignment, unless Operator switched the chip off.</param>
/// <param name="Addressed">Every member named anywhere, leading ones included.</param>
/// <param name="Body">The message with the leading mentions taken off.</param>
public sealed record GroupMentionParse(IReadOnlyList<GroupMemberInfo> Leading, IReadOnlyList<GroupMemberInfo> Addressed, string Body);

/// <summary>Finds member names in text.</summary>
public static class GroupMentions
{
    // A name is letters, digits, '_', '-' and '.', the same set IsValidName allows.
    private static readonly Regex MentionPattern = new(@"(?<![\w@])@([A-Za-z0-9_][A-Za-z0-9_.\-]*)", RegexOptions.Compiled);

    /// <summary>True for a name that <c>@mentions</c> can reach.</summary>
    public static bool IsValidName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > GroupChatLimits.MaxNameLength)
        {
            return false;
        }

        if (string.Equals(name, GroupAuthors.OperatorName, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, "system", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, "all", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return Regex.IsMatch(name, @"^[A-Za-z0-9_][A-Za-z0-9_.\-]*$");
    }

    /// <summary>Splits a message into its leading mentions, every mention, and the rest.</summary>
    public static GroupMentionParse Parse(string? text, IReadOnlyList<GroupMemberInfo> members)
    {
        if (members == null)
        {
            throw new ArgumentNullException(nameof(members));
        }

        var message = text ?? string.Empty;
        var leading = new List<GroupMemberInfo>();
        var addressed = new List<GroupMemberInfo>();
        var position = 0;

        // Leading mentions: "@A @B, do this" - names separated by spaces, commas or "and".
        while (true)
        {
            var rest = message[position..];
            var trimmed = rest.TrimStart(' ', '\t', ',', '\r', '\n');
            if (trimmed.StartsWith("and ", StringComparison.OrdinalIgnoreCase) && leading.Count > 0)
            {
                trimmed = trimmed[4..].TrimStart();
            }

            var match = Regex.Match(trimmed, @"^@([A-Za-z0-9_][A-Za-z0-9_.\-]*)");
            if (!match.Success)
            {
                break;
            }

            var member = Find(members, TrimTrailingPunctuation(match.Groups[1].Value));
            if (member == null)
            {
                break;
            }

            if (!leading.Contains(member))
            {
                leading.Add(member);
            }

            position = message.Length - trimmed.Length + match.Length;
        }

        foreach (Match match in MentionPattern.Matches(message))
        {
            var member = Find(members, TrimTrailingPunctuation(match.Groups[1].Value));
            if (member != null && !addressed.Contains(member))
            {
                addressed.Add(member);
            }
        }

        var body = leading.Count == 0 ? message.Trim() : message[position..].TrimStart(' ', '\t', ',', ':', '-', '\r', '\n').TrimEnd();
        return new GroupMentionParse(leading, addressed, body);
    }

    /// <summary>The members named anywhere in <paramref name="text"/>, in the order first named.</summary>
    public static IReadOnlyList<GroupMemberInfo> Named(string? text, IReadOnlyList<GroupMemberInfo> members) =>
        Parse(text, members).Addressed;

    private static GroupMemberInfo? Find(IReadOnlyList<GroupMemberInfo> members, string name) =>
        members.FirstOrDefault(member => string.Equals(member.Name, name, StringComparison.OrdinalIgnoreCase));

    // "@Qwen." or "@Qwen:" at the end of a sentence names Qwen.
    private static string TrimTrailingPunctuation(string name) => name.TrimEnd('.', '-');
}
