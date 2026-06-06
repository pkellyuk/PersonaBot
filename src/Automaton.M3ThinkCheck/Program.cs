using System.Text;
using System.Text.RegularExpressions;
using Automaton.AI.Interfaces;
using Automaton.Core.Streaming;

namespace Automaton.M3ThinkCheck;

/// <summary>
/// Guard check for the Minimax M3 duplicated/truncated &lt;think&gt; bug.
///
/// M3 emits its reasoning on TWO channels at once: the out-of-band
/// `reasoning_content` delta field AND a duplicate copy wrapped in literal
/// `&lt;think&gt;` tags in the `content` field. Before the fix, the inline
/// opener triggered an early flush of the still-incomplete out-of-band buffer,
/// producing a truncated "ghost" `&lt;think&gt;` block immediately followed by
/// the full duplicate — exactly what showed up in exported transcripts.
///
/// This program drives the real OpenAIStreamDecoder + LlmStreamApplier pipeline
/// (the same one LlamaCppHttpProvider.ReadStreamingResponseAsync uses) and
/// asserts:
///   1. The live stream contains exactly ONE think block, and it is the FULL
///      reasoning (no truncated ghost).
///   2. The persisted content is clean (no inline `&lt;think&gt;` left behind).
///   3. A single-channel inline-only model is UNCHANGED (no regression).
///   4. The InlineThinkStripper handles tags split across delta boundaries.
///
/// Run: dotnet run --project src/Automaton.M3ThinkCheck
/// Exits 0 on PASS, non-zero on FAIL.
/// </summary>
internal static class Program
{
    private static int Main()
    {
        Console.WriteLine("=== Minimax M3 dual-channel <think> dedupe check ===");
        Console.WriteLine();

        var failures = new List<string>();

        CheckDualChannelM3(failures);
        CheckInlineOnlyRegression(failures);
        CheckStripperSplitTags(failures);

        Console.WriteLine();
        Console.WriteLine("=== Result ===");
        if (failures.Count == 0)
        {
            Console.WriteLine("PASS: all dual-channel <think> dedupe assertions hold.");
            return 0;
        }

        Console.WriteLine($"FAIL: {failures.Count} assertion failure(s):");
        foreach (var f in failures)
        {
            Console.WriteLine($"  - {f}");
        }

        return 1;
    }

    // Scenario 1: M3-style dual channel. Reasoning streams out-of-band AND is
    // mirrored inline as <think> in content (opener split across deltas, as the
    // real wire does), then the visible answer follows.
    private static void CheckDualChannelM3(List<string> failures)
    {
        const string reasoning = "Let me check the system services first.";

        var rawLines = new List<string>
        {
            // Out-of-band reasoning, two deltas.
            Sse(reasoningContent: "Let me check the system"),
            Sse(reasoningContent: " services first."),
            // Inline duplicate in the content channel — opener split across deltas
            // to exercise the stripper's cross-boundary handling.
            Sse(content: "<th"),
            Sse(content: "ink>Let me check the system services first.</think>"),
            // The real visible answer.
            Sse(content: "Found "),
            Sse(content: "the BattlEye service."),
            SseFinish("stop"),
            "data: [DONE]"
        };

        var (emitted, content, reasoningOut) = RunPipeline(rawLines);

        Console.WriteLine("Scenario 1 — M3 dual channel:");
        Console.WriteLine($"  live emitted : {Escape(emitted)}");
        Console.WriteLine($"  content      : {Escape(content)}");
        Console.WriteLine($"  reasoning    : {Escape(reasoningOut)}");

        var openCount = CountOccurrences(emitted, "<think>");
        var closeCount = CountOccurrences(emitted, "</think>");

        if (openCount != 1 || closeCount != 1)
        {
            failures.Add($"[M3] expected exactly one think block in live stream, got open={openCount} close={closeCount} (the duplicated/ghost bug)");
        }

        var blockBody = ExtractThinkBody(emitted);
        if (blockBody == null)
        {
            failures.Add("[M3] no <think>...</think> block found in live stream");
        }
        else if (blockBody.Trim() != reasoning)
        {
            failures.Add($"[M3] think block is not the full reasoning (truncated ghost?): expected [{reasoning}] got [{blockBody.Trim()}]");
        }

        if (content.Contains("<think>", StringComparison.OrdinalIgnoreCase) ||
            content.Contains("</think>", StringComparison.OrdinalIgnoreCase))
        {
            failures.Add($"[M3] persisted content still contains inline think tags: [{Escape(content)}]");
        }

        if (content != "Found the BattlEye service.")
        {
            failures.Add($"[M3] visible content wrong: expected [Found the BattlEye service.] got [{Escape(content)}]");
        }

        if (reasoningOut != reasoning)
        {
            failures.Add($"[M3] out-of-band reasoning not preserved: expected [{reasoning}] got [{Escape(reasoningOut)}]");
        }
    }

    // Scenario 2: single-channel model that only emits inline <think> (no
    // out-of-band reasoning). The fix must NOT touch this path — the think tags
    // should flow through to content untouched (they get split out downstream by
    // SplitInlineThinking, exactly as before).
    private static void CheckInlineOnlyRegression(List<string> failures)
    {
        var rawLines = new List<string>
        {
            Sse(content: "<think>reasoning here</think>"),
            Sse(content: "The answer."),
            SseFinish("stop"),
            "data: [DONE]"
        };

        var (_, content, reasoningOut) = RunPipeline(rawLines);

        Console.WriteLine();
        Console.WriteLine("Scenario 2 — inline-only (regression guard):");
        Console.WriteLine($"  content   : {Escape(content)}");
        Console.WriteLine($"  reasoning : {Escape(reasoningOut)}");

        if (content != "<think>reasoning here</think>The answer.")
        {
            failures.Add($"[inline-only] content was altered though no out-of-band reasoning was present: [{Escape(content)}]");
        }

        if (!string.IsNullOrEmpty(reasoningOut))
        {
            failures.Add($"[inline-only] reasoningBuilder should be empty for inline-only stream, got [{Escape(reasoningOut)}]");
        }
    }

    // Scenario 3: direct unit checks of the stripper's cross-delta behavior.
    private static void CheckStripperSplitTags(List<string> failures)
    {
        Console.WriteLine();
        Console.WriteLine("Scenario 3 — InlineThinkStripper unit cases:");

        // Tag split across three deltas.
        var s1 = new InlineThinkStripper();
        var o1 = s1.Strip("<thi") + s1.Strip("nk>secret reasoning</thi") + s1.Strip("nk>visible") + s1.Flush();
        Report(failures, "split-tags", o1, "visible");

        // Surrounding text in a single delta.
        var s2 = new InlineThinkStripper();
        var o2 = s2.Strip("before <think>x</think> after") + s2.Flush();
        Report(failures, "surrounding-text", o2, "before  after");

        // False partial at end of stream is real content and must be flushed.
        var s3 = new InlineThinkStripper();
        var o3 = s3.Strip("ok <");
        var f3 = s3.Flush();
        Report(failures, "false-partial-flush", o3 + f3, "ok <");

        // Unterminated think span at end of stream: carry is reasoning, dropped.
        var s4 = new InlineThinkStripper();
        var o4 = s4.Strip("keep<think>dropped");
        var f4 = s4.Flush();
        Report(failures, "unterminated-drop", o4 + f4, "keep");

        // A literal "<thinker>" must NOT be mistaken for a think tag.
        var s5 = new InlineThinkStripper();
        var o5 = s5.Strip("a <thinker> b") + s5.Flush();
        Report(failures, "no-false-positive", o5, "a <thinker> b");
    }

    // ---- pipeline harness (mirrors ReadStreamingResponseAsync) ----------------

    private static (string Emitted, string Content, string Reasoning) RunPipeline(IEnumerable<string> rawLines)
    {
        var emitted = new StringBuilder();
        var content = new StringBuilder();
        var reasoning = new StringBuilder();
        var toolCalls = new Dictionary<int, StreamingToolCallBuilder>();
        var aiResponse = new AIResponse();
        var think = new LiveThinkBlockState();

        foreach (var line in rawLines)
        {
            foreach (var ev in OpenAIStreamDecoder.DecodeLine(line))
            {
                if (ev is StreamDoneEvent)
                {
                    continue;
                }

                LlmStreamApplier.Apply(ev, content, reasoning, toolCalls, aiResponse, d => emitted.Append(d), think);
            }
        }

        LlmStreamApplier.FlushInlineThinkCarry(think, content, d => emitted.Append(d));
        LlmStreamApplier.FlushPendingReasoningBlock(think, d => emitted.Append(d));

        return (emitted.ToString(), content.ToString(), reasoning.ToString());
    }

    // ---- helpers --------------------------------------------------------------

    private static void Report(List<string> failures, string name, string actual, string expected)
    {
        var ok = actual == expected;
        Console.WriteLine($"  {(ok ? "ok  " : "FAIL")} {name}: [{Escape(actual)}]");
        if (!ok)
        {
            failures.Add($"[stripper:{name}] expected [{Escape(expected)}] got [{Escape(actual)}]");
        }
    }

    private static string Sse(string? content = null, string? reasoningContent = null)
    {
        var delta = new StringBuilder("{");
        var first = true;
        if (reasoningContent != null)
        {
            delta.Append($"\"reasoning_content\":\"{JsonEscape(reasoningContent)}\"");
            first = false;
        }

        if (content != null)
        {
            if (!first)
            {
                delta.Append(',');
            }

            delta.Append($"\"content\":\"{JsonEscape(content)}\"");
        }

        delta.Append('}');
        return $"data: {{\"choices\":[{{\"index\":0,\"delta\":{delta}}}]}}";
    }

    private static string SseFinish(string reason) =>
        $"data: {{\"choices\":[{{\"index\":0,\"delta\":{{}},\"finish_reason\":\"{reason}\"}}]}}";

    private static string JsonEscape(string s) =>
        s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r");

    private static int CountOccurrences(string haystack, string needle)
    {
        var count = 0;
        var idx = 0;
        while ((idx = haystack.IndexOf(needle, idx, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            count++;
            idx += needle.Length;
        }

        return count;
    }

    private static string? ExtractThinkBody(string s)
    {
        var m = Regex.Match(s, "<think>(.*?)</think>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value : null;
    }

    private static string Escape(string s) => s.Replace("\r", "\\r").Replace("\n", "\\n");
}
