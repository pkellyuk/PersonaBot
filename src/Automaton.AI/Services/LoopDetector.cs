using System.Text;
using System.Text.RegularExpressions;
using Automaton.Core.Interfaces;
using Automaton.Core.Services;

namespace Automaton.AI.Services;

/// <summary>
/// Detects when an LLM is stuck in a reasoning loop by analyzing recent assistant
/// messages for repetitive text patterns and common self-referential loop phrases.
/// When a loop is detected, provides a nudge message to inject into the conversation
/// so the model can break out.
///
/// Both channels are analyzed: the visible <see cref="Message.Content"/> and the
/// out-of-band reasoning carried in <c>Parts[type=reasoning]</c>. Thinking models
/// spiral almost entirely in the reasoning channel while emitting little or no
/// visible content, so a content-only analysis sees empty strings and never fires.
/// </summary>
public sealed class LoopDetector
{
    /// <summary>
    /// Number of recent assistant messages to examine.
    /// </summary>
    private readonly int _windowSize;

    /// <summary>
    /// Similarity threshold (0.0–1.0) above which two messages are considered repetitive.
    /// </summary>
    private readonly double _similarityThreshold;

    /// <summary>
    /// Minimum number of consecutive similar pairs required to declare a loop.
    /// For example, with windowSize=4 and minConsecutivePairs=2, we need messages
    /// [n-3]≈[n-2], [n-2]≈[n-1], and [n-1]≈[n] — three consecutive pairs.
    /// </summary>
    private readonly int _minConsecutivePairs;

    /// <summary>
    /// Tracks how many times we've already nudged in the current conversation
    /// to avoid infinite nudge injection.
    /// </summary>
    private int _nudgeCount;

    /// <summary>
    /// Maximum number of nudges we'll inject before giving up.
    /// </summary>
    private readonly int _maxNudges;

    // Common phrases the model emits when it's going in circles.
    private static readonly Regex[] LoopPhrasePatterns =
    [
        new(@"i(?:'m| am) going in circles", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"i realize i(?:'m| am) (?:going|repeating|stuck)", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"let me (?:try )?(?:again|start over|restart|approach this differently)", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"(?:ok|okay|alright),?\s+(?:i think )?(?:the )?(?:simplest|best|right) approach", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"i(?:'ll| will) (?:just |simply )?(?:add|replace|use) the (?:call |setter |method )", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"i need to replace the auto[- ]?generated", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"(?:actually|wait),?\s+(?:i realize|let me)", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"let me use the \[ObservableProperty\]", RegexOptions.IgnoreCase | RegexOptions.Compiled),
    ];

    /// <summary>
    /// Number of consecutive words forming one shingle for internal-repetition
    /// analysis. Long enough that ordinary phrasing overlap ("I need to check the")
    /// does not collide, short enough that a re-worded restatement of the same
    /// thought still shares shingles with its original.
    /// </summary>
    private const int ShingleSize = 12;

    /// <summary>
    /// Minimum token count before internal-repetition analysis runs at all.
    /// Short messages cannot carry a meaningful repetition signal.
    /// </summary>
    private const int MinTokensForInternalRepetition = 500;

    /// <summary>
    /// Fraction of shingle positions that must be repeats of an earlier shingle
    /// before the text is considered internally repetitive.
    /// </summary>
    private const double InternalRepetitionRatioThreshold = 0.75;

    /// <summary>
    /// A shingle must recur at least this many times before the ratio alone can
    /// declare a loop.
    ///
    /// Without this, restating something exactly once — a tool inventory listed
    /// twice, a command block quoted and then repeated — scores around 50% with a
    /// max repeat of 2 and was reported as a loop. Saying a thing twice is normal
    /// writing; a loop is the same content hammered over and over, which pushes
    /// the same longer phrase through several occurrences.
    /// </summary>
    private const int MinShingleRepeatForRatio = 4;

    /// <summary>
    /// Number of times a single shingle must recur to declare a loop on its own,
    /// regardless of the overall ratio. Catches a short phrase hammered many times
    /// inside an otherwise long and varied message.
    /// </summary>
    private const int MaxShingleRepeatThreshold = 12;

    /// <summary>
    /// Minimum token count on *both* sides of a pair before cross-message
    /// similarity is meaningful. Word-set overlap on short messages is near
    /// worthless: two brief status lines of the same shape ("Get the current
    /// date: date /t") share almost their whole vocabulary and score close to 1.0
    /// without either being a repeat of the other.
    /// </summary>
    private const int MinTokensForSimilarity = 150;

    /// <summary>
    /// Minimum token count before the loop-phrase check runs. The phrases are
    /// common in ordinary short narration and only indicate a loop when the model
    /// is producing substantial text alongside them.
    /// </summary>
    private const int MinTokensForPhraseCheck = 500;

    public LoopDetector(
        int windowSize = 6,
        double similarityThreshold = 0.92,
        int minConsecutivePairs = 4,
        int maxNudges = 3)
    {
        _windowSize = windowSize;
        _similarityThreshold = similarityThreshold;
        _minConsecutivePairs = minConsecutivePairs;
        _maxNudges = maxNudges;
    }

    /// <summary>
    /// Consecutive identical tool calls that trigger a nudge.
    /// </summary>
    public const int ToolCallRepeatNudgeThreshold = 3;

    /// <summary>
    /// Consecutive identical tool calls that abandon the turn outright.
    /// </summary>
    public const int ToolCallRepeatAbortThreshold = 5;

    /// <summary>
    /// Counts how many of the most recent assistant messages made the identical tool
    /// call - same tool, same arguments - ending at the newest one.
    /// </summary>
    /// <remarks>
    /// The text-based checks below are blind to this. A model can repeat one tool call
    /// indefinitely while emitting no content and no reasoning at all, which scores 0.00
    /// on every textual metric and reads as "no loop detected". That is not hypothetical:
    /// it burned an entire 80-round-trip budget on 37 identical glob calls, because the
    /// provider layer was stripping the model's tool calls out of the request and it
    /// genuinely could not see that it had already asked.
    /// </remarks>
    /// <param name="messages">Conversation messages, oldest first.</param>
    /// <param name="signature">The repeated call signature, when one was found.</param>
    /// <returns>Number of consecutive identical calls; 0 or 1 means no repetition.</returns>
    public int CountRepeatedTrailingToolCalls(List<Message> messages, out string? signature)
    {
        signature = null;

        if (messages == null)
        {
            throw new ArgumentNullException(nameof(messages));
        }

        var repeatCount = 0;

        for (var i = messages.Count - 1; i >= 0; i--)
        {
            var msg = messages[i];
            if (msg == null || msg.Role != "assistant")
            {
                continue;
            }

            var current = BuildToolCallSignature(msg);

            // An assistant turn that called nothing breaks the run: the model did
            // something other than repeat itself.
            if (current == null)
            {
                break;
            }

            if (signature == null)
            {
                signature = current;
                repeatCount = 1;
                continue;
            }

            if (!string.Equals(signature, current, StringComparison.Ordinal))
            {
                break;
            }

            repeatCount++;
        }

        if (repeatCount > 1)
        {
            AutomatonDebug.LogWarning($"LoopDetector.CountRepeatedTrailingToolCalls: {repeatCount} consecutive identical tool call(s) - {signature}");
        }

        return repeatCount;
    }

    /// <summary>
    /// Builds a stable signature for every tool call in one assistant message, or null
    /// when the message made no tool calls.
    /// </summary>
    private static string? BuildToolCallSignature(Message message)
    {
        if (message.Parts == null || message.Parts.Count == 0)
        {
            return null;
        }

        var signatures = new List<string>();

        foreach (var part in message.Parts)
        {
            if (part == null || part.Type != "tool" || string.IsNullOrWhiteSpace(part.Tool))
            {
                continue;
            }

            var arguments = "(no arguments)";
            var input = part.State?.Input;
            if (input != null && input.Count > 0)
            {
                // Sorted so that key ordering differences do not read as different calls.
                arguments = string.Join(
                    "|",
                    input.OrderBy(entry => entry.Key, StringComparer.Ordinal)
                         .Select(entry => $"{entry.Key}={entry.Value}"));
            }

            signatures.Add($"{part.Tool}({arguments})");
        }

        if (signatures.Count == 0)
        {
            return null;
        }

        return string.Join(";", signatures);
    }

    /// <summary>
    /// Nudge text for a model repeating one tool call.
    /// </summary>
    public static string BuildToolCallLoopNudge(string? signature, int repeatCount)
    {
        return $"You have now made the same tool call {repeatCount} times in a row: {signature ?? "(unknown)"}. " +
               "The result was already returned each time, so calling it again will not produce new information. " +
               "If you did not see a result, say so plainly instead of retrying. " +
               "Otherwise use what you already have and take the next step.";
    }

    /// <summary>
    /// Analyze the conversation messages and return a nudge message if a loop is detected,
    /// or null if no loop is detected.
    /// </summary>
    public string? DetectAndNudge(List<Message> messages)
    {
        AutomatonDebug.Log($"LoopDetector.DetectAndNudge: Entry - messageCount={messages?.Count ?? 0}, nudgeCount={_nudgeCount}/{_maxNudges}");

        if (messages == null)
        {
            throw new ArgumentNullException(nameof(messages));
        }

        if (_nudgeCount >= _maxNudges)
        {
            AutomatonDebug.Log("LoopDetector.DetectAndNudge: Exit - nudge budget exhausted");
            return null; // Already nudged too many times, give up.
        }

        // Collect the most recent assistant messages, merging the visible content
        // and the out-of-band reasoning channel. A thinking model can loop with an
        // empty Content and thousands of reasoning tokens, so filtering on Content
        // alone would discard exactly the messages we need to inspect.
        var recentTexts = new List<string>();
        for (var i = messages.Count - 1; i >= 0 && recentTexts.Count < _windowSize; i--)
        {
            var msg = messages[i];
            if (msg == null || msg.Role != "assistant")
            {
                continue;
            }

            var analyzable = ExtractAnalyzableText(msg);
            if (string.IsNullOrWhiteSpace(analyzable))
            {
                continue;
            }

            recentTexts.Add(analyzable);
        }

        AutomatonDebug.Log($"LoopDetector.DetectAndNudge: Collected {recentTexts.Count} assistant texts (window={_windowSize})");

        // One message is enough for the phrase and internal-repetition checks; only
        // the cross-message similarity check needs a pair. A single response can
        // spiral entirely within its own reasoning block, which is the common
        // failure mode for thinking models.
        if (recentTexts.Count < 1)
        {
            AutomatonDebug.Log("LoopDetector.DetectAndNudge: Exit - no assistant text to analyze");
            return null; // Not enough history to detect a loop.
        }

        recentTexts.Reverse(); // Oldest first.

        // --- Check 1: phrase-based detection on the latest message ---
        var latestText = recentTexts[^1];
        var latestTokenCount = Tokenize(latestText).Count;
        var phraseMatches = 0;
        if (latestTokenCount >= MinTokensForPhraseCheck)
        {
            foreach (var pattern in LoopPhrasePatterns)
            {
                if (pattern.IsMatch(latestText))
                {
                    phraseMatches++;
                }
            }
        }

        // Phrase matching is intentionally only a corroborating signal. These are
        // ordinary planning phrases in healthy reasoning, so do not interrupt a
        // response unless several of them occur in a long message and there is
        // also measurable internal repetition.
        var repetition = ComputeInternalRepetition(latestText);
        if (phraseMatches >= 3
            && repetition.RepeatRatio >= 0.50
            && repetition.MaxShingleRepeat >= MinShingleRepeatForRatio)
        {
            _nudgeCount++;
            AutomatonDebug.Log($"LoopDetector.DetectAndNudge: Exit - loop detected via phrases (matches={phraseMatches})");
            return BuildNudgeMessage(recentTexts.Count, "repeated self-referential phrases");
        }

        // --- Check 2: consecutive similarity across the window ---
        var consecutivePairs = 0;
        for (var i = 0; i < recentTexts.Count - 1; i++)
        {
            var tokensA = Tokenize(recentTexts[i]).Count;
            var tokensB = Tokenize(recentTexts[i + 1]).Count;
            if (tokensA < MinTokensForSimilarity || tokensB < MinTokensForSimilarity)
            {
                consecutivePairs = 0; // Too short to compare meaningfully.
                continue;
            }

            var similarity = ComputeSimilarity(recentTexts[i], recentTexts[i + 1]);
            if (similarity >= _similarityThreshold)
            {
                consecutivePairs++;
            }
            else
            {
                consecutivePairs = 0; // Reset streak.
            }
        }

        if (consecutivePairs >= _minConsecutivePairs)
        {
            _nudgeCount++;
            AutomatonDebug.Log($"LoopDetector.DetectAndNudge: Exit - loop detected via cross-message similarity (pairs={consecutivePairs})");
            return BuildNudgeMessage(recentTexts.Count, $"high text similarity across {consecutivePairs + 1} consecutive messages");
        }

        // --- Check 3: single-message internal repetition ---
        // The model may repeat itself *within* one long message — the dominant
        // failure mode for thinking models, which restate the same paragraph over
        // and over inside a single reasoning block.
        if (repetition.IsRepetitive)
        {
            _nudgeCount++;
            AutomatonDebug.Log($"LoopDetector.DetectAndNudge: Exit - loop detected via internal repetition (ratio={repetition.RepeatRatio:F2}, maxRepeat={repetition.MaxShingleRepeat}, tokens={repetition.TokenCount})");
            return BuildNudgeMessage(recentTexts.Count,
                $"internal repetition — {repetition.RepeatRatio:P0} of {ShingleSize}-word phrases recur, one repeated {repetition.MaxShingleRepeat} times");
        }

        AutomatonDebug.Log($"LoopDetector.DetectAndNudge: Exit - no loop detected (repeatRatio={repetition.RepeatRatio:F2}, maxRepeat={repetition.MaxShingleRepeat}, consecutivePairs={consecutivePairs}, phraseMatches={phraseMatches})");
        return null;
    }

    /// <summary>
    /// Reset the nudge counter (e.g. when starting a new user turn).
    /// </summary>
    public void Reset() => _nudgeCount = 0;

    // ─────────────────────── helpers ───────────────────────

    /// <summary>
    /// Nudge for a response that was cut short mid-stream by the live loop
    /// monitor. Distinct from the post-hoc nudge because the model needs telling
    /// that its previous message is a truncated fragment it should not try to
    /// continue from.
    /// </summary>
    public static string BuildStreamingAbortNudge(string? diagnosis)
    {
        var detail = string.IsNullOrWhiteSpace(diagnosis) ? "repeated phrasing" : diagnosis;
        return $"[SYSTEM] Your previous response was stopped mid-way because you were repeating yourself ({detail}). " +
               "That message is an incomplete fragment — do not continue it and do not summarize it.\n" +
               "Start fresh:\n" +
               "1. Re-read the user's original request.\n" +
               "2. Pick ONE concrete action that is different from what you were just attempting and execute it immediately.\n" +
               "3. Do NOT restate your reasoning or re-plan — act.\n" +
               "4. If the approach you were repeating cannot work, say so plainly and ask the user a specific question instead.";
    }

    private static string BuildNudgeMessage(int messageCount, string reason)
    {
        return $"[SYSTEM] The assistant appears to be stuck in a reasoning loop ({reason}). " +
               "You have been repeating similar thoughts without making progress. " +
               "STOP and take a completely different approach:\n" +
               "1. Re-read the user's original request carefully.\n" +
               "2. Pick ONE concrete action and execute it immediately (write code, run a command, etc.).\n" +
               "3. Do NOT re-explain your reasoning — just do it.\n" +
               "4. If you are unsure, ask the user a specific question instead of looping.";
    }

    /// <summary>
    /// Compute a simple similarity score between two strings using word-level Jaccard index.
    /// </summary>
    private static double ComputeSimilarity(string a, string b)
    {
        var wordsA = Tokenize(a);
        var wordsB = Tokenize(b);

        if (wordsA.Count == 0 && wordsB.Count == 0) return 1.0;
        if (wordsA.Count == 0 || wordsB.Count == 0) return 0.0;

        var setA = new HashSet<string>(wordsA);
        var setB = new HashSet<string>(wordsB);

        var intersection = 0;
        foreach (var w in setA)
        {
            if (setB.Contains(w)) intersection++;
        }

        var union = setA.Count + setB.Count - intersection;
        return union == 0 ? 0.0 : (double)intersection / union;
    }

    /// <summary>
    /// Tokenize text into lowercase words, stripping punctuation.
    /// </summary>
    private static List<string> Tokenize(string text)
    {
        var matches = Regex.Matches(text.ToLowerInvariant(), @"\b[a-z0-9_]{2,}\b");
        return matches.Select(m => m.Value).ToList();
    }

    /// <summary>
    /// Merges the analyzable text channels of one assistant message: the visible
    /// content plus every out-of-band reasoning part, in order.
    ///
    /// <see cref="ConversationMessageFactory.CreateAssistantMessage"/> routes the
    /// model's reasoning into <c>Parts[type=reasoning]</c> and never into
    /// <see cref="Message.Content"/>, so a content-only read of a thinking model's
    /// message is typically empty or a one-line summary while the loop itself sits
    /// unexamined in the reasoning part.
    /// </summary>
    private static string ExtractAnalyzableText(Message message)
    {
        if (message == null)
        {
            return string.Empty;
        }

        var builder = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(message.Content))
        {
            builder.Append(message.Content);
        }

        if (message.Parts == null)
        {
            return builder.ToString();
        }

        foreach (var part in message.Parts)
        {
            if (part == null || !string.Equals(part.Type, "reasoning", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(part.Text))
            {
                continue;
            }

            if (builder.Length > 0)
            {
                builder.Append('\n');
            }

            builder.Append(part.Text);
        }

        return builder.ToString();
    }

    /// <summary>
    /// Outcome of the internal-repetition analysis for one message.
    /// </summary>
    private readonly record struct InternalRepetition(
        bool IsRepetitive,
        double RepeatRatio,
        int MaxShingleRepeat,
        int TokenCount);

    /// <summary>
    /// Measures how much of a single message restates itself, by hashing every
    /// overlapping window of <see cref="ShingleSize"/> words and counting how often
    /// a window recurs.
    ///
    /// Shingles rather than whole sentences: a looping model rarely reproduces a
    /// sentence byte-for-byte — it re-punctuates, swaps a backtick, or splits one
    /// sentence across two lines. Exact sentence equality scores all of those as
    /// distinct and misses the loop; an 8-word window survives that drift while
    /// still being long enough that ordinary phrasing overlap does not collide.
    /// </summary>
    private static InternalRepetition ComputeInternalRepetition(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return new InternalRepetition(false, 0.0, 0, 0);
        }

        var tokens = Tokenize(text);
        if (tokens.Count < MinTokensForInternalRepetition)
        {
            return new InternalRepetition(false, 0.0, 0, tokens.Count);
        }

        var shingleCount = tokens.Count - ShingleSize + 1;
        if (shingleCount < 2)
        {
            return new InternalRepetition(false, 0.0, 0, tokens.Count);
        }

        var counts = new Dictionary<string, int>(shingleCount);
        var builder = new StringBuilder();
        var maxRepeat = 0;
        var repeatedPositions = 0;

        for (var i = 0; i < shingleCount; i++)
        {
            builder.Clear();
            for (var k = 0; k < ShingleSize; k++)
            {
                if (k > 0)
                {
                    builder.Append(' ');
                }

                builder.Append(tokens[i + k]);
            }

            var shingle = builder.ToString();
            var seen = counts.GetValueOrDefault(shingle);
            counts[shingle] = seen + 1;

            // Every occurrence after the first is a repeated position.
            if (seen > 0)
            {
                repeatedPositions++;
            }

            if (seen + 1 > maxRepeat)
            {
                maxRepeat = seen + 1;
            }
        }

        var ratio = (double)repeatedPositions / shingleCount;
        var isRepetitive =
            (ratio >= InternalRepetitionRatioThreshold && maxRepeat >= MinShingleRepeatForRatio)
            || maxRepeat >= MaxShingleRepeatThreshold;

        return new InternalRepetition(isRepetitive, ratio, maxRepeat, tokens.Count);
    }
}
