using System;
using System.Collections.Generic;
using System.Threading;
using Automaton.Core.Services;

namespace Automaton.Tools.Tools;

/// <summary>
/// Utility class for calculating string similarity metrics.
/// </summary>
/// <remarks>
/// The search methods here are called on whole source files, so they are written to
/// stay bounded and to remain cancellable. The previous implementation scanned every
/// character offset at every window size and allocated a full O(n*m) matrix per
/// candidate, which on a 120 KB file worked out at roughly three hours of
/// uninterruptible CPU per call.
/// </remarks>
public static class StringSimilarity
{
    /// <summary>
    /// Sentinel used for cells outside the banded region. Divided so that adding 1
    /// during the relaxation step cannot overflow.
    /// </summary>
    private const int Unreachable = int.MaxValue / 4;

    /// <summary>
    /// Cancellation is polled every this many candidate windows. Frequent enough that
    /// Stop feels immediate, rare enough not to dominate the loop.
    /// </summary>
    private const int CancellationPollInterval = 512;

    /// <summary>
    /// Upper bound on candidate windows examined in a single search. A backstop against
    /// pathological inputs; cancellation is the primary safety mechanism.
    /// </summary>
    private const int MaxCandidateWindows = 2_000_000;

    /// <summary>
    /// Largest text for which the dense (every-offset) fallback scan is attempted when
    /// line-aligned matching finds nothing.
    /// </summary>
    private const int DenseScanMaxChars = 8192;

    /// <summary>
    /// Calculates the Levenshtein distance between two strings.
    /// This is the minimum number of single-character edits (insertions, deletions, substitutions)
    /// required to transform one string into another.
    /// </summary>
    /// <param name="source">Source string.</param>
    /// <param name="target">Target string.</param>
    /// <returns>Edit distance as integer.</returns>
    public static int LevenshteinDistance(string source, string target)
    {
        if (string.IsNullOrEmpty(source))
        {
            return string.IsNullOrEmpty(target) ? 0 : target.Length;
        }

        if (string.IsNullOrEmpty(target))
        {
            return source.Length;
        }

        // No ceiling: ask for the exact distance by allowing the largest possible one.
        var maxPossible = Math.Max(source.Length, target.Length);
        return LevenshteinDistanceWithin(source.AsSpan(), target.AsSpan(), maxPossible);
    }

    /// <summary>
    /// Banded Levenshtein distance with early abandonment. Returns -1 as soon as the
    /// distance is known to exceed <paramref name="maxDistance"/>, which lets callers
    /// reject a non-matching window after a few rows instead of filling a whole matrix.
    /// </summary>
    /// <param name="source">Source text.</param>
    /// <param name="target">Target text.</param>
    /// <param name="maxDistance">Largest distance of interest; must not be negative.</param>
    /// <returns>The edit distance, or -1 when it exceeds <paramref name="maxDistance"/>.</returns>
    public static int LevenshteinDistanceWithin(ReadOnlySpan<char> source, ReadOnlySpan<char> target, int maxDistance)
    {
        if (maxDistance < 0)
        {
            return -1;
        }

        var sourceLength = source.Length;
        var targetLength = target.Length;

        // A length difference alone already costs that many edits.
        if (Math.Abs(sourceLength - targetLength) > maxDistance)
        {
            return -1;
        }

        if (sourceLength == 0)
        {
            return targetLength <= maxDistance ? targetLength : -1;
        }

        if (targetLength == 0)
        {
            return sourceLength <= maxDistance ? sourceLength : -1;
        }

        var previous = new int[targetLength + 1];
        var current = new int[targetLength + 1];

        for (var j = 0; j <= targetLength; j++)
        {
            previous[j] = j;
        }

        for (var i = 1; i <= sourceLength; i++)
        {
            // Only cells within maxDistance of the diagonal can contribute to a result
            // at or below maxDistance, so the rest are left unreachable.
            var from = Math.Max(1, i - maxDistance);
            var to = Math.Min(targetLength, i + maxDistance);

            Array.Fill(current, Unreachable);
            current[0] = i;

            var rowMinimum = current[0];

            for (var j = from; j <= to; j++)
            {
                var cost = source[i - 1] == target[j - 1] ? 0 : 1;

                var deletion = previous[j] + 1;
                var insertion = current[j - 1] + 1;
                var substitution = previous[j - 1] + cost;

                var value = Math.Min(Math.Min(deletion, insertion), substitution);
                current[j] = value;

                if (value < rowMinimum)
                {
                    rowMinimum = value;
                }
            }

            // Every remaining path runs through this row, so if the whole row already
            // exceeds the ceiling the final distance must too.
            if (rowMinimum > maxDistance)
            {
                return -1;
            }

            (previous, current) = (current, previous);
        }

        var distance = previous[targetLength];
        return distance <= maxDistance ? distance : -1;
    }

    /// <summary>
    /// Calculates the similarity ratio between two strings (0.0 to 1.0).
    /// Higher values indicate more similar strings.
    /// </summary>
    /// <param name="source">Source string.</param>
    /// <param name="target">Target string.</param>
    /// <returns>Similarity ratio between 0.0 and 1.0.</returns>
    public static double SimilarityRatio(string source, string target)
    {
        if (string.IsNullOrEmpty(source) && string.IsNullOrEmpty(target))
        {
            return 1.0;
        }

        var maxLength = Math.Max(source?.Length ?? 0, target?.Length ?? 0);
        if (maxLength == 0)
        {
            return 1.0;
        }

        var distance = LevenshteinDistance(source ?? string.Empty, target ?? string.Empty);
        return RatioFromDistance(distance, maxLength);
    }

    /// <summary>
    /// Converts an edit distance into a similarity ratio for a given window length.
    /// </summary>
    private static double RatioFromDistance(int distance, int maxLength)
    {
        if (maxLength <= 0)
        {
            return 1.0;
        }

        return 1.0 - (double)distance / maxLength;
    }

    /// <summary>
    /// Finds the best matching substring in a text that is most similar to the pattern.
    /// </summary>
    /// <param name="text">Text to search in.</param>
    /// <param name="pattern">Pattern to match.</param>
    /// <param name="maxDistance">Maximum Levenshtein distance to consider a match.</param>
    /// <param name="cancellationToken">Cancels a long-running search.</param>
    /// <returns>Best match result, or null if no match found within threshold.</returns>
    public static TextMatch? FindBestMatch(
        string text,
        string pattern,
        int maxDistance = 10,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(pattern) || string.IsNullOrEmpty(text))
        {
            return null;
        }

        var minWindow = Math.Max(1, pattern.Length - maxDistance);
        var maxWindow = pattern.Length + maxDistance;

        var matches = SearchCandidates(text, pattern, minWindow, maxWindow, maxDistance, 0.0, 1, cancellationToken);
        if (matches.Count == 0)
        {
            return null;
        }

        matches.Sort((a, b) => a.Distance.CompareTo(b.Distance));
        return matches[0];
    }

    /// <summary>
    /// Finds multiple candidate matches in text, ranked by similarity.
    /// </summary>
    /// <param name="text">Text to search in.</param>
    /// <param name="pattern">Pattern to match.</param>
    /// <param name="maxMatches">Maximum number of matches to return.</param>
    /// <param name="minSimilarity">Minimum similarity ratio (0.0 to 1.0).</param>
    /// <param name="cancellationToken">Cancels a long-running search.</param>
    /// <returns>List of matches sorted by distance (best first).</returns>
    public static List<TextMatch> FindAllMatches(
        string text,
        string pattern,
        int maxMatches = 5,
        double minSimilarity = 0.5,
        CancellationToken cancellationToken = default)
    {
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO,
            $"[StringSimilarity.FindAllMatches] Entry - textLength={text?.Length ?? 0}, patternLength={pattern?.Length ?? 0}, maxMatches={maxMatches}, minSimilarity={minSimilarity:F2}");

        var matches = new List<TextMatch>();

        if (string.IsNullOrEmpty(pattern) || string.IsNullOrEmpty(text))
        {
            AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, "[StringSimilarity.FindAllMatches] Exit - empty text or pattern, no matches");
            return matches;
        }

        var patternLength = pattern.Length;
        var minWindow = Math.Max(1, (int)(patternLength * minSimilarity));
        var maxWindow = patternLength + (patternLength / 2);

        // The loosest window still allowed to qualify sets the distance ceiling, which is
        // what lets the banded distance abandon hopeless candidates early.
        var maxDistance = (int)Math.Ceiling((1.0 - minSimilarity) * maxWindow);

        matches = SearchCandidates(text, pattern, minWindow, maxWindow, maxDistance, minSimilarity, maxMatches * 2, cancellationToken);

        matches.Sort((a, b) => a.Distance.CompareTo(b.Distance));
        if (matches.Count > maxMatches)
        {
            matches = matches.GetRange(0, maxMatches);
        }

        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO,
            $"[StringSimilarity.FindAllMatches] Exit - returning {matches.Count} match(es)");
        return matches;
    }

    /// <summary>
    /// Scans candidate windows for matches within <paramref name="maxDistance"/>.
    /// Candidate windows start and end on line boundaries, because the patterns these
    /// tools search for are whole lines of source. That reduces the search from every
    /// character offset to roughly one per line. If nothing is found and the text is
    /// small enough to afford it, a dense every-offset scan runs as a fallback so
    /// mid-line patterns still match.
    /// </summary>
    private static List<TextMatch> SearchCandidates(
        string text,
        string pattern,
        int minWindow,
        int maxWindow,
        int maxDistance,
        double minSimilarity,
        int wantedMatches,
        CancellationToken cancellationToken)
    {
        var lineStarts = GetLineStarts(text);
        var matches = ScanLineAligned(text, pattern, lineStarts, minWindow, maxWindow, maxDistance, minSimilarity, wantedMatches, cancellationToken);

        if (matches.Count > 0)
        {
            return matches;
        }

        if (text.Length > DenseScanMaxChars)
        {
            AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO,
                $"[StringSimilarity] No line-aligned match and text is {text.Length} chars (> {DenseScanMaxChars}); skipping dense scan");
            return matches;
        }

        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, "[StringSimilarity] No line-aligned match; running dense fallback scan");
        return ScanDense(text, pattern, minWindow, maxWindow, maxDistance, minSimilarity, wantedMatches, cancellationToken);
    }

    /// <summary>
    /// Scans windows that begin and end on line boundaries.
    /// </summary>
    private static List<TextMatch> ScanLineAligned(
        string text,
        string pattern,
        List<int> lineStarts,
        int minWindow,
        int maxWindow,
        int maxDistance,
        double minSimilarity,
        int wantedMatches,
        CancellationToken cancellationToken)
    {
        var matches = new List<TextMatch>();
        var patternSpan = pattern.AsSpan();
        var examined = 0;
        var cap = maxDistance;

        for (var startIndex = 0; startIndex < lineStarts.Count; startIndex++)
        {
            var start = lineStarts[startIndex];

            for (var endIndex = startIndex + 1; endIndex <= lineStarts.Count; endIndex++)
            {
                var end = endIndex < lineStarts.Count ? lineStarts[endIndex] : text.Length;
                var windowLength = end - start;

                if (windowLength < minWindow)
                {
                    continue;
                }

                if (windowLength > maxWindow)
                {
                    break;
                }

                if (!ShouldContinue(ref examined, cancellationToken))
                {
                    return matches;
                }

                TryAddMatch(text, patternSpan, start, windowLength, cap, minSimilarity, matches);
                cap = TightenCap(matches, wantedMatches, cap);

                // A window ending at a line start includes that line's terminator. Patterns
                // are usually written without a trailing newline, so the same window with
                // the terminator trimmed is also a candidate - otherwise an otherwise exact
                // block can never score distance 0.
                var trimmedLength = TrimTrailingNewline(text, start, windowLength);
                if (trimmedLength != windowLength && trimmedLength >= minWindow)
                {
                    TryAddMatch(text, patternSpan, start, trimmedLength, cap, minSimilarity, matches);
                    cap = TightenCap(matches, wantedMatches, cap);
                }
            }
        }

        return matches;
    }

    /// <summary>
    /// Once enough matches are held, drops the weakest and returns the distance of the
    /// worst one still kept. Using that as the new ceiling prunes the remaining scan
    /// without ever discarding a candidate that would have ranked.
    /// </summary>
    private static int TightenCap(List<TextMatch> matches, int wantedMatches, int currentCap)
    {
        if (matches.Count < wantedMatches)
        {
            return currentCap;
        }

        matches.Sort((a, b) => a.Distance.CompareTo(b.Distance));
        if (matches.Count > wantedMatches)
        {
            matches.RemoveRange(wantedMatches, matches.Count - wantedMatches);
        }

        var worstKept = matches[matches.Count - 1].Distance;
        return Math.Min(currentCap, worstKept);
    }

    /// <summary>
    /// Returns the window length with a single trailing line terminator removed.
    /// </summary>
    private static int TrimTrailingNewline(string text, int start, int windowLength)
    {
        if (windowLength <= 0)
        {
            return windowLength;
        }

        var last = start + windowLength - 1;
        if (text[last] != '\n')
        {
            return windowLength;
        }

        windowLength--;

        if (windowLength > 0 && text[start + windowLength - 1] == '\r')
        {
            windowLength--;
        }

        return windowLength;
    }

    /// <summary>
    /// Scans every character offset. Only used on small texts.
    /// </summary>
    private static List<TextMatch> ScanDense(
        string text,
        string pattern,
        int minWindow,
        int maxWindow,
        int maxDistance,
        double minSimilarity,
        int wantedMatches,
        CancellationToken cancellationToken)
    {
        var matches = new List<TextMatch>();
        var patternSpan = pattern.AsSpan();
        var examined = 0;
        var cap = maxDistance;

        for (var windowLength = minWindow; windowLength <= maxWindow; windowLength++)
        {
            for (var start = 0; start <= text.Length - windowLength; start++)
            {
                if (!ShouldContinue(ref examined, cancellationToken))
                {
                    return matches;
                }

                TryAddMatch(text, patternSpan, start, windowLength, cap, minSimilarity, matches);
                cap = TightenCap(matches, wantedMatches, cap);
            }
        }

        return matches;
    }

    /// <summary>
    /// Measures one window and records it when it is both within the absolute distance
    /// ceiling and at or above the caller's similarity floor. Folding the similarity
    /// floor into the distance cap also tightens the band, so weak candidates are
    /// abandoned sooner.
    /// </summary>
    private static void TryAddMatch(
        string text,
        ReadOnlySpan<char> pattern,
        int start,
        int windowLength,
        int maxDistance,
        double minSimilarity,
        List<TextMatch> matches)
    {
        var maxLength = Math.Max(pattern.Length, windowLength);

        var cap = maxDistance;
        if (minSimilarity > 0.0)
        {
            var similarityCap = (int)Math.Floor((1.0 - minSimilarity) * maxLength);
            cap = Math.Min(cap, similarityCap);
        }

        var window = text.AsSpan(start, windowLength);
        var distance = LevenshteinDistanceWithin(pattern, window, cap);

        if (distance < 0)
        {
            return;
        }

        matches.Add(new TextMatch
        {
            StartIndex = start,
            Length = windowLength,
            MatchedText = text.Substring(start, windowLength),
            Distance = distance,
            Similarity = RatioFromDistance(distance, maxLength)
        });
    }

    /// <summary>
    /// Polls cancellation and the work ceiling. Returns false when the scan should stop.
    /// </summary>
    private static bool ShouldContinue(ref int examined, CancellationToken cancellationToken)
    {
        examined++;

        if (examined > MaxCandidateWindows)
        {
            AutomatonDebug.LogWarning($"[StringSimilarity] Candidate window ceiling of {MaxCandidateWindows} reached; stopping scan early");
            return false;
        }

        if (examined % CancellationPollInterval != 0)
        {
            return true;
        }

        cancellationToken.ThrowIfCancellationRequested();
        return true;
    }

    /// <summary>
    /// Returns the index of the first character of every line in the text.
    /// </summary>
    private static List<int> GetLineStarts(string text)
    {
        var starts = new List<int> { 0 };

        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n' && i + 1 < text.Length)
            {
                starts.Add(i + 1);
            }
        }

        return starts;
    }
}

/// <summary>
/// Represents a match result from text search operations.
/// </summary>
public class TextMatch
{
    /// <summary>
    /// Starting index of the match in the source text.
    /// </summary>
    public int StartIndex { get; set; }

    /// <summary>
    /// Length of the matched text.
    /// </summary>
    public int Length { get; set; }

    /// <summary>
    /// The actual matched text.
    /// </summary>
    public string MatchedText { get; set; } = string.Empty;

    /// <summary>
    /// Levenshtein distance from the pattern.
    /// </summary>
    public int Distance { get; set; }

    /// <summary>
    /// Similarity ratio (0.0 to 1.0).
    /// </summary>
    public double Similarity { get; set; }

    /// <summary>
    /// End index of the match.
    /// </summary>
    public int EndIndex => StartIndex + Length;

    public override string ToString()
    {
        return $"[Index: {StartIndex}, Length: {Length}, Distance: {Distance}, Similarity: {Similarity:F2}] \"{MatchedText}\"";
    }
}
