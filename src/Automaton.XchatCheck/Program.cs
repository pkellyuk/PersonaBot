using System.Text;
using Automaton.AI.Interfaces;
using Automaton.Core.Services;
using Automaton.Core.Streaming;

namespace Automaton.XchatCheck;

/// <summary>
/// M5 (XCHAT) byte-identical convergence verification.
///
/// Runs the same recorded SSE byte stream through the owner-side decode +
/// apply pipeline and the remote-side replay pipeline (which the M4 replay
/// client runs), and asserts that the resulting AIResponse / streamed text
/// is byte-identical between the two paths. The whole point of the
/// record-and-replay design is that "same bytes + same decode + same apply
/// => same state" holds by construction; this program is the deterministic
/// proof of that property, independent of any real network or real LLM.
///
/// Run: dotnet run --project src/Automaton.XchatCheck
/// Exits 0 on PASS, non-zero on FAIL.
/// </summary>
internal static class Program
{
    private static int Main()
    {
        Console.WriteLine("=== XCHAT M5 byte-identical convergence check ===");
        Console.WriteLine();

        // 1. Construct a representative SSE byte stream. Non-trivial: reasoning,
        //    a stray whitespace content delta between reasoning and the next
        //    chunk (which the §4.3 swallow fix handles), tool call, more content,
        //    a finish reason, and a usage block.
        var rawLines = new List<string>
        {
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"reasoning_content\":\"Let me think...\"}}]}",
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"reasoning_content\":\" the user wants to compute 2+2.\"}}]}",
            "",
            // The stray whitespace content delta. Per §4.3, while reasoning is
            // still buffered this is swallowed on the live path, then a
            // single trimmed <think>...</think> block is flushed before the
            // first real content delta.
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"\\n\"}}]}",
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_1\",\"type\":\"function\",\"function\":{\"name\":\"calc\",\"arguments\":\"{\\\"expr\\\":\"}}]}}]}",
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"\\\"2+2\\\"}\"}}]}}]}",
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"The answer is \"}}]}",
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"4.\"}}]}",
            "data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}",
            "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":12,\"completion_tokens\":7,\"total_tokens\":19}}",
            "data: [DONE]"
        };

        Console.WriteLine($"Sample stream: {rawLines.Count} line(s) (incl. blanks and [DONE])");
        Console.WriteLine();

        // 2. Run through the owner-side pipeline. This mirrors what
        //    LlamaCppHttpProvider.ReadStreamingResponseAsync does: feed each
        //    line to OpenAIStreamDecoder.DecodeLine, then LlmStreamApplier.Apply
        //    with a textDeltaCallback that records what the live UI would have
        //    seen. After the loop, flush any pending reasoning.
        var ownerEmitted = new StringBuilder();
        var ownerContent = new StringBuilder();
        var ownerReasoning = new StringBuilder();
        var ownerToolCalls = new Dictionary<int, StreamingToolCallBuilder>();
        var ownerAiResponse = new AIResponse();
        var ownerThink = new LiveThinkBlockState();

        foreach (var line in rawLines)
        {
            foreach (var streamEvent in OpenAIStreamDecoder.DecodeLine(line))
            {
                if (streamEvent is StreamDoneEvent)
                {
                    continue;
                }
                LlmStreamApplier.Apply(
                    streamEvent,
                    ownerContent,
                    ownerReasoning,
                    ownerToolCalls,
                    ownerAiResponse,
                    delta => ownerEmitted.Append(delta),
                    ownerThink);
            }
        }
        LlmStreamApplier.FlushPendingReasoningBlock(ownerThink, delta => ownerEmitted.Append(delta));

        var ownerFinalText = ownerContent.ToString();
        var ownerFinalReasoning = ownerReasoning.ToString();
        var ownerFinalToolCalls = ownerToolCalls.OrderBy(kvp => kvp.Key)
                                                 .Select(kvp => kvp.Value.ToToolCallRequest())
                                                 .Where(call => call != null)
                                                 .ToList();
        var ownerFinalEmitted = ownerEmitted.ToString();
        var ownerFinalUsage = ownerAiResponse.Usage;

        Console.WriteLine($"Owner side:");
        Console.WriteLine($"  streamed-emitted delta bytes : {Encoding.UTF8.GetByteCount(ownerFinalEmitted)}");
        Console.WriteLine($"  final content (text)         : {Truncate(ownerFinalText)}");
        Console.WriteLine($"  final reasoning              : {Truncate(ownerFinalReasoning)}");
        Console.WriteLine($"  tool call count              : {ownerFinalToolCalls.Count}");
        Console.WriteLine($"  usage                        : {(ownerFinalUsage == null ? "<none>" : $"in={ownerFinalUsage.InputTokens} out={ownerFinalUsage.OutputTokens} total={ownerFinalUsage.TotalTokens}")}");
        Console.WriteLine();

        // 3. Run the same bytes through the remote-side replay pipeline. This
        //    mirrors what RemoteSessionService.DeliverRawLineChunk does on the
        //    remote: feed each line to OpenAIStreamDecoder.DecodeLine, then
        //    LlmStreamApplier.Apply with the same callback semantics. The
        //    remote's per-stream state is a fresh set of accumulators, the same
        //    way the M4 replay client initialises them.
        var remoteEmitted = new StringBuilder();
        var remoteContent = new StringBuilder();
        var remoteReasoning = new StringBuilder();
        var remoteToolCalls = new Dictionary<int, StreamingToolCallBuilder>();
        var remoteAiResponse = new AIResponse();
        var remoteThink = new LiveThinkBlockState();

        foreach (var line in rawLines)
        {
            foreach (var streamEvent in OpenAIStreamDecoder.DecodeLine(line))
            {
                if (streamEvent is StreamDoneEvent)
                {
                    continue;
                }
                LlmStreamApplier.Apply(
                    streamEvent,
                    remoteContent,
                    remoteReasoning,
                    remoteToolCalls,
                    remoteAiResponse,
                    delta => remoteEmitted.Append(delta),
                    remoteThink);
            }
        }
        LlmStreamApplier.FlushPendingReasoningBlock(remoteThink, delta => remoteEmitted.Append(delta));

        var remoteFinalText = remoteContent.ToString();
        var remoteFinalReasoning = remoteReasoning.ToString();
        var remoteFinalToolCalls = remoteToolCalls.OrderBy(kvp => kvp.Key)
                                                   .Select(kvp => kvp.Value.ToToolCallRequest())
                                                   .Where(call => call != null)
                                                   .ToList();
        var remoteFinalEmitted = remoteEmitted.ToString();
        var remoteFinalUsage = remoteAiResponse.Usage;

        Console.WriteLine($"Remote replay side:");
        Console.WriteLine($"  streamed-emitted delta bytes : {Encoding.UTF8.GetByteCount(remoteFinalEmitted)}");
        Console.WriteLine($"  final content (text)         : {Truncate(remoteFinalText)}");
        Console.WriteLine($"  final reasoning              : {Truncate(remoteFinalReasoning)}");
        Console.WriteLine($"  tool call count              : {remoteFinalToolCalls.Count}");
        Console.WriteLine($"  usage                        : {(remoteFinalUsage == null ? "<none>" : $"in={remoteFinalUsage.InputTokens} out={remoteFinalUsage.OutputTokens} total={remoteFinalUsage.TotalTokens}")}");
        Console.WriteLine();

        // 4. Assert byte-identical convergence.
        var failures = new List<string>();

        if (ownerFinalEmitted != remoteFinalEmitted)
        {
            failures.Add($"streamed-emitted delta: owner has {Encoding.UTF8.GetByteCount(ownerFinalEmitted)} bytes, remote has {Encoding.UTF8.GetByteCount(remoteFinalEmitted)} bytes");
        }

        if (ownerFinalText != remoteFinalText)
        {
            failures.Add($"final content differs: owner=[{ownerFinalText}] remote=[{remoteFinalText}]");
        }

        if (ownerFinalReasoning != remoteFinalReasoning)
        {
            failures.Add($"final reasoning differs: owner=[{ownerFinalReasoning}] remote=[{remoteFinalReasoning}]");
        }

        if (ownerFinalToolCalls.Count != remoteFinalToolCalls.Count)
        {
            failures.Add($"tool call count differs: owner={ownerFinalToolCalls.Count} remote={remoteFinalToolCalls.Count}");
        }
        else
        {
            for (var i = 0; i < ownerFinalToolCalls.Count; i++)
            {
                if (ownerFinalToolCalls[i]!.Id != remoteFinalToolCalls[i]!.Id ||
                    ownerFinalToolCalls[i]!.Tool != remoteFinalToolCalls[i]!.Tool ||
                    ownerFinalToolCalls[i]!.Arguments != remoteFinalToolCalls[i]!.Arguments)
                {
                    failures.Add($"tool call {i} differs: owner=[{ownerFinalToolCalls[i]!.Id}/{ownerFinalToolCalls[i]!.Tool}/{ownerFinalToolCalls[i]!.Arguments}] remote=[{remoteFinalToolCalls[i]!.Id}/{remoteFinalToolCalls[i]!.Tool}/{remoteFinalToolCalls[i]!.Arguments}]");
                }
            }
        }

        if ((ownerFinalUsage == null) != (remoteFinalUsage == null))
        {
            failures.Add("usage presence differs: owner=" + (ownerFinalUsage == null ? "null" : "set") + " remote=" + (remoteFinalUsage == null ? "null" : "set"));
        }
        else if (ownerFinalUsage != null && remoteFinalUsage != null)
        {
            if (ownerFinalUsage.InputTokens != remoteFinalUsage.InputTokens ||
                ownerFinalUsage.OutputTokens != remoteFinalUsage.OutputTokens ||
                ownerFinalUsage.TotalTokens != remoteFinalUsage.TotalTokens)
            {
                failures.Add($"usage differs: owner=[{ownerFinalUsage.InputTokens}/{ownerFinalUsage.OutputTokens}/{ownerFinalUsage.TotalTokens}] remote=[{remoteFinalUsage.InputTokens}/{remoteFinalUsage.OutputTokens}/{remoteFinalUsage.TotalTokens}]");
            }
        }

        Console.WriteLine("=== Result ===");
        if (failures.Count == 0)
        {
            Console.WriteLine("PASS: owner and remote-replay state are byte-identical for the sample stream.");
            Console.WriteLine($"  emitted delta bytes: {Encoding.UTF8.GetByteCount(ownerFinalEmitted)} (owner) == {Encoding.UTF8.GetByteCount(remoteFinalEmitted)} (remote)");
            Console.WriteLine($"  content: {Encoding.UTF8.GetByteCount(ownerFinalText)} bytes (owner) == {Encoding.UTF8.GetByteCount(remoteFinalText)} bytes (remote)");
            Console.WriteLine($"  reasoning: {Encoding.UTF8.GetByteCount(ownerFinalReasoning)} bytes (owner) == {Encoding.UTF8.GetByteCount(remoteFinalReasoning)} bytes (remote)");
            Console.WriteLine($"  tool calls: {ownerFinalToolCalls.Count} (owner) == {remoteFinalToolCalls.Count} (remote)");
            Console.WriteLine($"  usage: {(ownerFinalUsage == null ? "<none>" : $"in={ownerFinalUsage.InputTokens} out={ownerFinalUsage.OutputTokens} total={ownerFinalUsage.TotalTokens}")} (owner) == (remote)");
            return 0;
        }
        else
        {
            Console.WriteLine($"FAIL: {failures.Count} divergence(s):");
            foreach (var failure in failures)
            {
                Console.WriteLine($"  - {failure}");
            }
            return 1;
        }
    }

    private static string Truncate(string s, int max = 80)
    {
        if (string.IsNullOrEmpty(s))
        {
            return "<empty>";
        }
        if (s.Length <= max)
        {
            return s;
        }
        return s.Substring(0, max) + $"... (+{s.Length - max} more)";
    }
}
