using System;
using System.Collections.Generic;

namespace Automaton.Tools.Tools;

/// <summary>
/// Utility class for calculating string similarity metrics.
/// </summary>
public static class StringSimilarity
{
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

        var sourceLength = source.Length;
        var targetLength = target.Length;

        // Use a 2D matrix for dynamic programming
        var distance = new int[sourceLength + 1, targetLength + 1];

        // Initialize first row and column
        for (var i = 0; i <= sourceLength; i++)
        {
            distance[i, 0] = i;
        }

        for (var j = 0; j <= targetLength; j++)
        {
            distance[0, j] = j;
        }

        // Fill the matrix
        for (var i = 1; i <= sourceLength; i++)
        {
            for (var j = 1; j <= targetLength; j++)
            {
                var cost = source[i - 1] == target[j - 1] ? 0 : 1;

                distance[i, j] = Math.Min(
                    Math.Min(
                        distance[i - 1, j] + 1,       // Deletion
                        distance[i, j - 1] + 1       // Insertion
                    ),
                    distance[i - 1, j - 1] + cost     // Substitution
                );
            }
        }

        return distance[sourceLength, targetLength];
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

        var maxLength = Math.Max(source.Length, target.Length);
        if (maxLength == 0)
        {
            return 1.0;
        }

        var distance = LevenshteinDistance(source, target);
        return 1.0 - (double)distance / maxLength;
    }

    /// <summary>
    /// Finds the best matching substring in a text that is most similar to the pattern.
    /// </summary>
    /// <param name="text">Text to search in.</param>
    /// <param name="pattern">Pattern to match.</param>
    /// <param name="maxDistance">Maximum Levenshtein distance to consider a match.</param>
    /// <returns>Best match result, or null if no match found within threshold.</returns>
    public static TextMatch? FindBestMatch(string text, string pattern, int maxDistance = 10)
    {
        if (string.IsNullOrEmpty(pattern) || string.IsNullOrEmpty(text))
        {
            return null;
        }

        TextMatch? bestMatch = null;

        // Try different window sizes to find similar blocks
        var patternLength = pattern.Length;
        var minWindow = Math.Max(1, patternLength - maxDistance);
        var maxWindow = patternLength + maxDistance;

        for (var windowSize = minWindow; windowSize <= maxWindow; windowSize++)
        {
            for (var i = 0; i <= text.Length - windowSize; i++)
            {
                var substring = text.Substring(i, windowSize);
                var distance = LevenshteinDistance(pattern, substring);

                if (distance <= maxDistance)
                {
                    if (bestMatch == null || distance < bestMatch.Distance)
                    {
                        bestMatch = new TextMatch
                        {
                            StartIndex = i,
                            Length = windowSize,
                            MatchedText = substring,
                            Distance = distance,
                            Similarity = SimilarityRatio(pattern, substring)
                        };

                        // If we found an exact match (distance 0), we can stop early
                        if (distance == 0)
                        {
                            return bestMatch;
                        }
                    }
                }
            }
        }

        return bestMatch;
    }

    /// <summary>
    /// Finds multiple candidate matches in text, ranked by similarity.
    /// </summary>
    /// <param name="text">Text to search in.</param>
    /// <param name="pattern">Pattern to match.</param>
    /// <param name="maxMatches">Maximum number of matches to return.</param>
    /// <param name="minSimilarity">Minimum similarity ratio (0.0 to 1.0).</param>
    /// <returns>List of matches sorted by distance (best first).</returns>
    public static List<TextMatch> FindAllMatches(string text, string pattern, int maxMatches = 5, double minSimilarity = 0.5)
    {
        var matches = new List<TextMatch>();

        if (string.IsNullOrEmpty(pattern) || string.IsNullOrEmpty(text))
        {
            return matches;
        }

        var patternLength = pattern.Length;
        var minWindow = Math.Max(1, (int)(patternLength * minSimilarity));
        var maxWindow = patternLength + (patternLength / 2);

        for (var windowSize = minWindow; windowSize <= maxWindow && matches.Count < maxMatches * 2; windowSize++)
        {
            for (var i = 0; i <= text.Length - windowSize; i++)
            {
                var substring = text.Substring(i, windowSize);
                var similarity = SimilarityRatio(pattern, substring);

                if (similarity >= minSimilarity)
                {
                    var distance = LevenshteinDistance(pattern, substring);
                    matches.Add(new TextMatch
                    {
                        StartIndex = i,
                        Length = windowSize,
                        MatchedText = substring,
                        Distance = distance,
                        Similarity = similarity
                    });
                }
            }
        }

        // Sort by distance and return top matches
        matches.Sort((a, b) => a.Distance.CompareTo(b.Distance));
        return matches.GetRange(0, Math.Min(matches.Count, maxMatches));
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