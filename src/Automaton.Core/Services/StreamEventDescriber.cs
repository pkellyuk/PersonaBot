using Automaton.Core.Models;

namespace Automaton.Core.Services;

/// <summary>
/// Turns a conversation stream event into a short line a human can read at a glance:
/// "Running read…", "Finished bash", "Compacting context…".
///
/// Shared by the calendar scheduler's task cards and the Voice Director's worker
/// roster. Both are showing the same thing - what an agent is doing right now - and
/// they should not be free to word it differently.
/// </summary>
public static class StreamEventDescriber
{
    /// <summary>Fallback text when the event says nothing useful.</summary>
    public const string Working = "Working…";

    public static string Describe(RemoteConversationStreamEvent? streamEvent)
    {
        if (streamEvent == null)
        {
            return Working;
        }

        var tool = string.IsNullOrWhiteSpace(streamEvent.ToolName) ? "tool" : streamEvent.ToolName;

        return streamEvent.Kind switch
        {
            "tool_call_started" => $"Running {tool}…",
            "tool_call_completed" => $"Finished {tool}",
            "tool_call_failed" => $"{tool} failed",
            "role_response" => string.IsNullOrWhiteSpace(streamEvent.RoleName)
                ? "Role feedback received"
                : $"{streamEvent.RoleName} responded",
            "assistant_response_rejected" => "Response rejected",
            "streaming_loop_aborted" => "Stopped a looping response",
            "provider_retrying" => "Connection lost - retrying…",
            "tool_progress" => string.IsNullOrWhiteSpace(streamEvent.ErrorMessage)
                ? $"Running {tool}…"
                : streamEvent.ErrorMessage.Trim(),
            "turn_incomplete" => "Turn ended early",
            "compaction_started" => "Compacting context…",
            "compaction_completed" => "Context compacted",
            _ => Working
        };
    }
}
