using System.Text.RegularExpressions;
using Automaton.Core.Interfaces;

namespace Automaton.AI.Services;

/// <summary>
/// Detects when an LLM is stuck in a reasoning loop by analyzing recent assistant
/// messages for repetitive text patterns and common self-referential loop phrases.
/// When a loop is detected, provides a nudge message to inject into the conversation
/// so the model can break out.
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

    public LoopDetector(
        int windowSize = 5,
        double similarityThreshold = 0.70,
        int minConsecutivePairs = 2,
        int maxNudges = 3)
    {
        _windowSize = windowSize;
        _similarityThreshold = similarityThreshold;
        _minConsecutivePairs = minConsecutivePairs;
        _maxNudges = maxNudges;
    }

    /// <summary>
    /// Analyze the conversation messages and return a nudge message if a loop is detected,
    /// or null if no loop is detected.
    /// </summary>
    public string? DetectAndNudge(List<Message> messages)
    {
        if (_nudgeCount >= _maxNudges)
        {
            return null; // Already nudged too many times, give up.
        }

        // Collect the most recent assistant text messages.
        var recentTexts = new List<string>();
        for (var i = messages.Count - 1; i >= 0 && recentTexts.Count < _windowSize; i--)
        {
            var msg = messages[i];
            if (msg.Role == "assistant" && !string.IsNullOrWhiteSpace(msg.Content))
            {
                recentTexts.Add(msg.Content);
            }
        }

        if (recentTexts.Count < 2)
        {
            return null; // Not enough history to detect a loop.
        }

        recentTexts.Reverse(); // Oldest first.

        // --- Check 1: phrase-based detection on the latest message ---
        var latestText = recentTexts[^1];
        var phraseMatches = 0;
        foreach (var pattern in LoopPhrasePatterns)
        {
            if (pattern.IsMatch(latestText))
            {
                phraseMatches++;
            }
        }

        // If multiple loop phrases appear in the latest message, that's a strong signal.
        if (phraseMatches >= 2)
        {
            _nudgeCount++;
            return BuildNudgeMessage(recentTexts.Count, "repeated self-referential phrases");
        }

        // --- Check 2: consecutive similarity across the window ---
        var consecutivePairs = 0;
        for (var i = 0; i < recentTexts.Count - 1; i++)
        {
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
            return BuildNudgeMessage(recentTexts.Count, $"high text similarity across {consecutivePairs + 1} consecutive messages");
        }

        // --- Check 3: single-message sentence-level repetition ---
        // The model may repeat itself *within* one long message.
        if (latestText.Length > 200)
        {
            var sentences = SplitIntoSentences(latestText);
            if (sentences.Count >= 4)
            {
                var duplicateRatio = ComputeInternalRepetition(sentences);
                if (duplicateRatio >= 0.5)
                {
                    _nudgeCount++;
                    return BuildNudgeMessage(recentTexts.Count,
                        $"internal sentence repetition ({duplicateRatio:P0} of sentences are duplicates)");
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Reset the nudge counter (e.g. when starting a new user turn).
    /// </summary>
    public void Reset() => _nudgeCount = 0;

    // ─────────────────────── helpers ───────────────────────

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
    /// Split text into sentences (rough heuristic).
    /// </summary>
    private static List<string> SplitIntoSentences(string text)
    {
        var parts = Regex.Split(text, @"(?<=[.!?])\s+");
        return parts.Where(s => s.Length > 10).ToList();
    }

    /// <summary>
    /// What fraction of sentences appear more than once?
    /// </summary>
    private static double ComputeInternalRepetition(List<string> sentences)
    {
        var normalized = sentences.Select(s =>
            Regex.Replace(s.ToLowerInvariant(), @"\s+", " ").Trim()
        ).ToList();

        var counts = new Dictionary<string, int>();
        foreach (var s in normalized)
        {
            counts[s] = counts.GetValueOrDefault(s) + 1;
        }

        var duplicates = counts.Values.Count(c => c > 1);
        return sentences.Count == 0 ? 0.0 : (double)duplicates / counts.Count;
    }
}
