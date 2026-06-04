using System;
using System.Collections.Generic;
using System.Text.Json;

namespace Automaton.UI.Surfaces;

/// <summary>
/// Serialises a <see cref="ChatSurfaceEvent"/> into the JSON object shape the
/// web Shell's <c>window.automaton.applyEvent(evt)</c> entry point expects.
/// </summary>
/// <remarks>
/// XCHATWEBVIEW spec §6 (Host -&gt; Web Bridge) and the increment 7
/// "reusable ChatSurfaceEvent -&gt; bridge-JSON serializer" addition. The
/// mapping is intentionally one-way: the bridge produces JSON the embedded
/// <c>index.html</c> already understands; any events the Shell does not
/// consume (compaction lifecycle, tool-failure, transcript-reset, tool
/// progress) are still mapped to a stable JSON envelope so the round trip is
/// observable from the host side and the decoder pipeline is testable end
/// to end.
/// </remarks>
public static class ChatSurfaceBridge
{
    /// <summary>
    /// Returns the JSON object literal string the Shell expects, e.g.
    /// <c>{"event":"TextDelta","messageId":"m1","text":"hi"}</c>. The caller
    /// embeds the result inside a <c>window.automaton.applyEvent(...)</c>
    /// invocation. A <see langword="null"/> event maps to an empty object so
    /// the host never injects invalid JavaScript.
    /// </summary>
    /// <param name="e">The semantic event to serialise.</param>
    /// <returns>The serialised JSON object string.</returns>
    public static string ToBridgeJson(ChatSurfaceEvent e)
    {
        if (e is null)
        {
            return "{}";
        }

        var payload = BuildPayload(e);
        return JsonSerializer.Serialize(payload);
    }

    // -----------------------------------------------------------------------
    // Mapping
    // -----------------------------------------------------------------------

    private static Dictionary<string, object?> BuildPayload(ChatSurfaceEvent e)
    {
        switch (e)
        {
            case MessageStarted ms:
                return new Dictionary<string, object?>
                {
                    ["event"] = "MessageStarted",
                    ["messageId"] = ms.MessageId,
                    ["role"] = MapRole(ms.Role),
                };

            case TextDelta td:
                return new Dictionary<string, object?>
                {
                    ["event"] = "TextDelta",
                    ["messageId"] = td.MessageId,
                    ["text"] = td.Text ?? string.Empty,
                };

            case ReasoningDelta rd:
                return new Dictionary<string, object?>
                {
                    ["event"] = "ReasoningDelta",
                    ["messageId"] = rd.MessageId,
                    ["text"] = rd.Text ?? string.Empty,
                };

            case ReasoningClosed rc:
                return new Dictionary<string, object?>
                {
                    ["event"] = "ReasoningClosed",
                    ["messageId"] = rc.MessageId,
                };

            case ToolCallStarted tcs:
                return new Dictionary<string, object?>
                {
                    ["event"] = "ToolCallStarted",
                    ["messageId"] = tcs.MessageId,
                    ["callId"] = tcs.CallId,
                    ["toolName"] = tcs.ToolName,
                    ["args"] = tcs.Args,
                };

            case ToolCallCompleted tcc:
                return new Dictionary<string, object?>
                {
                    ["event"] = "ToolCallCompleted",
                    ["callId"] = tcc.CallId,
                    ["result"] = tcc.Result,
                };

            case ToolCallFailed tcf:
                // No direct Shell equivalent; emit a ToolCallFailed envelope
                // with the callId and error so the round trip is visible.
                return new Dictionary<string, object?>
                {
                    ["event"] = "ToolCallFailed",
                    ["callId"] = tcf.CallId,
                    ["error"] = tcf.Error,
                };

            case ToolCallProgress tcp:
                // No direct Shell equivalent; emit a ToolCallProgress envelope.
                return new Dictionary<string, object?>
                {
                    ["event"] = "ToolCallProgress",
                    ["callId"] = tcp.CallId,
                    ["text"] = tcp.Text ?? string.Empty,
                };

            case CanvasDirective cd:
                return new Dictionary<string, object?>
                {
                    ["event"] = "CanvasDirective",
                    ["messageId"] = cd.MessageId,
                    ["payload"] = new Dictionary<string, object?>
                    {
                        ["artifactId"] = cd.Payload.ArtifactId,
                        ["artifactType"] = cd.Payload.ArtifactType,
                        ["op"] = cd.Payload.Op.ToString(),
                        ["content"] = cd.Payload.Content,
                    },
                };

            case CompactionStarted cstart:
                // No direct Shell equivalent; envelope-only mapping.
                return new Dictionary<string, object?>
                {
                    ["event"] = "CompactionStarted",
                    ["estimatedTokens"] = cstart.EstimatedTokens,
                    ["triggerTokens"] = cstart.TriggerTokens,
                    ["limitTokens"] = cstart.LimitTokens,
                };

            case CompactionCompleted cend:
                // No direct Shell equivalent; envelope-only mapping.
                return new Dictionary<string, object?>
                {
                    ["event"] = "CompactionCompleted",
                    ["finalTokens"] = cend.FinalTokens,
                    ["limitTokens"] = cend.LimitTokens,
                };

            case MessageFinished mf:
                return new Dictionary<string, object?>
                {
                    ["event"] = "MessageFinished",
                    ["messageId"] = mf.MessageId,
                    ["finishReason"] = mf.FinishReason,
                };

            case GenerationStatus gs:
                return new Dictionary<string, object?>
                {
                    ["event"] = "GenerationStatus",
                    ["isBusy"] = gs.IsBusy,
                    ["statusText"] = gs.StatusText ?? string.Empty,
                };

            case TranscriptReset tr:
                // No direct Shell equivalent; emit an empty-ish envelope with
                // the message count so the round trip is observable.
                return new Dictionary<string, object?>
                {
                    ["event"] = "TranscriptReset",
                    ["messageCount"] = tr.Messages?.Count ?? 0,
                };

            default:
                // Unknown future event type: emit just the type name so the
                // Shell can decide what to do (it currently ignores unknowns).
                return new Dictionary<string, object?>
                {
                    ["event"] = e.GetType().Name,
                };
        }
    }

    // -----------------------------------------------------------------------
    // Helpers
    // -----------------------------------------------------------------------

    private static string MapRole(Automaton.UI.Models.ChatMessage.ChatMessageKind role)
    {
        if (role == Automaton.UI.Models.ChatMessage.ChatMessageKind.User)
        {
            return "User";
        }

        if (role == Automaton.UI.Models.ChatMessage.ChatMessageKind.Assistant)
        {
            return "Assistant";
        }

        return role.ToString();
    }
}
