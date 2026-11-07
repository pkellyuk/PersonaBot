using System;
using System.Collections.Generic;
using System.Linq;

namespace Automaton.Core.Services.GroupChat;

/// <summary>
/// The tools a member may use while chatting (MULTICHAT.md §3.5). Tools carry no read-only
/// flag, so this is an explicit allowlist kept in one place. Full tools are only for work on
/// an assignment, which runs in an ordinary chat and never consults this.
/// </summary>
public static class GroupChatToolPolicy
{
    /// <summary>The tool that declines a turn in a discussion round. It only exists in group chat.</summary>
    public const string PassToolId = "pass";

    /// <summary>
    /// Reads files, the web, past conversations, goals, background command status and dreams.
    /// Left out on purpose: <c>shell</c>, <c>powershell</c> and <c>ssh_exec</c> (a command can
    /// change anything), <c>syslog</c> (it can open a window and clear the log), and every tool
    /// that writes, edits, opens UI, drives the VPS or the desktop, or manages goals and chats.
    /// </summary>
    public static readonly IReadOnlyList<string> ReadOnlyToolIds =
    [
        "read",
        "glob",
        "webfetch",
        "remember",
        "get_conversation",
        "conversation_summaries",
        "get_goals",
        "goal_status",
        "process_status",
        "dream_list",
        "dream_read"
    ];

    /// <summary>The refusal a model gets for any other tool.</summary>
    public const string RefusalText = "That tool is not available while chatting: group chat is read-only. Ask Operator to assign this work to you if it needs doing.";

    /// <summary>The tools a member's chat turn is offered, <c>pass</c> included when it may pass.</summary>
    public static IReadOnlyCollection<string> AllowedFor(bool mayPass)
    {
        var allowed = new HashSet<string>(ReadOnlyToolIds, StringComparer.OrdinalIgnoreCase);
        if (mayPass)
        {
            allowed.Add(PassToolId);
        }

        return allowed;
    }

    public static bool IsAllowed(GroupTurn? turn, string? toolId)
    {
        if (turn == null || string.IsNullOrWhiteSpace(toolId))
        {
            return false;
        }

        return turn.AllowedToolIds.Contains(toolId, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// True when a reply amounts to passing: exactly <c>PASS</c>, give or take case,
    /// punctuation and markdown emphasis, or nothing at all.
    /// </summary>
    public static bool IsPassText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        var bare = text.Trim().Trim('*', '_', '`', '.', '!', '"', '\'', '[', ']', '(', ')').Trim();
        return string.Equals(bare, "pass", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(bare, "passed", StringComparison.OrdinalIgnoreCase);
    }
}
