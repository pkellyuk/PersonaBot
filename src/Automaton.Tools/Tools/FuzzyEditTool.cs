using System.Text;
using System.Text.Json;
using Automaton.Core.Abstracts;
using Automaton.Core.Interfaces;
using Automaton.Core.Services;
using Automaton.Tools.Models;

namespace Automaton.Tools.Tools;

using Debug = AutomatonDebug;

/// <summary>
/// Tool for editing files with fuzzy string matching using Levenshtein distance.
/// Falls back to exact matching if exact match is found, otherwise uses fuzzy search.
/// </summary>
public class FuzzyEditTool : BaseTool<FuzzyEditToolParameters>
{
    private const int DefaultMaxDistance = 10;
    private const int SingleCandidateSimilarityThreshold = 70; // 0.7 as percentage
    private const int MultipleCandidatesSimilarityThreshold = 85; // 0.85 as percentage

    public override string Id => "fuzzy_edit";

    public override string Description =>
        "Performs string replacements in files with fuzzy matching support. " +
        "First attempts exact match, then falls back to fuzzy matching using Levenshtein distance. " +
        "Use this when the exact string isn't known but the general pattern is. " +
        "Returns candidates for the LLM to confirm if multiple approximate matches are found.";

    public override JsonSchema Parameters { get; }

    public FuzzyEditTool()
    {
        Parameters = CreateSchema(
            new Dictionary<string, JsonSchemaProperty>
            {
                ["filePath"] = Property("string", "The absolute path to the file to modify"),
                ["oldString"] = Property("string", "The text to replace. Can be an approximate match."),
                ["newString"] = Property("string", "The replacement text"),
                ["maxDistance"] = Property("integer", "Maximum Levenshtein distance to allow for fuzzy matching (default 10)"),
                ["replaceAll"] = Property("boolean", "If true and multiple fuzzy matches are found, replace all of them"),
                ["ignoreWhitespace"] = Property("boolean", "If true, ignore whitespace differences when matching")
            },
            new List<string> { "filePath", "oldString", "newString" }
        );
    }

    protected override async Task<ToolResult> ExecuteInternalAsync(FuzzyEditToolParameters parameters, ToolContext context)
    {
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[FuzzyEditTool.ExecuteInternalAsync] Entering for filePath: {parameters.FilePath}");

        if (string.IsNullOrEmpty(parameters.FilePath))
        {
            throw new ArgumentException("filePath is required");
        }

        if (string.IsNullOrEmpty(parameters.OldString))
        {
            throw new ArgumentException("oldString is required");
        }

        if (parameters.OldString == parameters.NewString)
        {
            throw new ArgumentException("No changes to apply: oldString and newString are identical.");
        }

        var filePath = await FileEditSupport.ResolvePathAndCheckPermissionAsync(context, parameters.FilePath);
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[FuzzyEditTool.ExecuteInternalAsync] Permission check passed, filePath: {filePath}");

        var originalContent = await FileEditSupport.ReadFileAsync(filePath, context.CancellationToken);
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[FuzzyEditTool.ExecuteInternalAsync] Read {originalContent.Length} chars");

        var maxDistance = parameters.MaxDistance ?? DefaultMaxDistance;

        // First, try exact match
        var exactMatches = CountExactMatches(originalContent, parameters.OldString);
        if (exactMatches > 0)
        {
            AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[FuzzyEditTool.ExecuteInternalAsync] Found exact match");
            
            if (exactMatches > 1 && !parameters.ReplaceAll)
            {
                throw new ArgumentException(
                    $"Found {exactMatches} exact matches for oldString. Use replaceAll to replace all of them, or provide more context to make the match unique.");
            }

            var newContent = parameters.ReplaceAll
                ? originalContent.Replace(parameters.OldString, parameters.NewString)
                : ReplaceFirst(originalContent, parameters.OldString, parameters.NewString);

            await FileEditSupport.WriteFileAsync(filePath, newContent, context.CancellationToken);
            AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[FuzzyEditTool.ExecuteInternalAsync] Exact match edit completed");

            return FileEditSupport.CreateEditResult(
                filePath,
                Path.GetFileName(filePath),
                originalContent,
                newContent,
                new Dictionary<string, object>
                {
                    ["method"] = "exact",
                    ["matchCount"] = exactMatches,
                    ["oldString"] = parameters.OldString,
                    ["newString"] = parameters.NewString,
                    ["replaceAll"] = parameters.ReplaceAll
                });
        }

        // Try normalized line ending match
        var normalizedMatch = TryMatchWithNormalizedLineEndings(originalContent, parameters.OldString);
        if (normalizedMatch != null)
        {
            AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[FuzzyEditTool.ExecuteInternalAsync] Found normalized line ending match");
            
            await FileEditSupport.WriteFileAsync(filePath, normalizedMatch.Content, context.CancellationToken);
            
            return FileEditSupport.CreateEditResult(
                filePath,
                Path.GetFileName(filePath),
                originalContent,
                normalizedMatch.Content,
                new Dictionary<string, object>
                {
                    ["method"] = "normalized_line_endings",
                    ["oldString"] = parameters.OldString,
                    ["newString"] = parameters.NewString,
                    ["distance"] = normalizedMatch.Distance
                });
        }

        // Fall back to fuzzy matching using Levenshtein distance
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[FuzzyEditTool.ExecuteInternalAsync] Attempting fuzzy match with maxDistance: {maxDistance}");

        var normalizedPattern = parameters.IgnoreWhitespace == true
            ? NormalizeWhitespace(parameters.OldString)
            : parameters.OldString;

        var normalizedContent = parameters.IgnoreWhitespace == true
            ? NormalizeWhitespace(originalContent)
            : originalContent;

        var matches = StringSimilarity.FindAllMatches(
            normalizedContent,
            normalizedPattern,
            maxMatches: 10,
            minSimilarity: 0.5,
            cancellationToken: context.CancellationToken
        );

        // Filter matches within maxDistance
        var candidateMatches = new List<FuzzyCandidateMatch>();
        foreach (var match in matches)
        {
            if (match.Distance <= maxDistance)
            {
                var originalText = originalContent.Substring(match.StartIndex, match.Length);
                candidateMatches.Add(new FuzzyCandidateMatch
                {
                    StartIndex = match.StartIndex,
                    Length = match.Length,
                    MatchedText = originalText,
                    Distance = match.Distance,
                    Similarity = match.Similarity
                });
            }
        }

        if (candidateMatches.Count == 0)
        {
            // Deliberately does not suggest raising maxDistance: a wider distance makes the
            // search dramatically more expensive without making a stale oldString match.
            // Re-reading the region is what actually resolves this.
            throw new ArgumentException(
                $"No fuzzy matches found for oldString within maxDistance {maxDistance}. " +
                "Re-read the region of the file you intend to change and retry with the exact " +
                "current text - the file may already contain your edit, or have moved on since " +
                "you last read it.");
        }

        if (candidateMatches.Count == 1)
        {
            var match = candidateMatches[0];
            if (match.Similarity * 100 < SingleCandidateSimilarityThreshold)
            {
                // Low similarity single match - return candidates for confirmation
                return CreateCandidatesResult(filePath, originalContent, candidateMatches, parameters.NewString);
            }

            AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[FuzzyEditTool.ExecuteInternalAsync] Single fuzzy match with similarity: {match.Similarity:F2}");

            var fuzzyNewContent = originalContent.Substring(0, match.StartIndex) 
                + parameters.NewString 
                + originalContent.Substring(match.StartIndex + match.Length);

            await FileEditSupport.WriteFileAsync(filePath, fuzzyNewContent, context.CancellationToken);

            return FileEditSupport.CreateEditResult(
                filePath,
                Path.GetFileName(filePath),
                originalContent,
                fuzzyNewContent,
                new Dictionary<string, object>
                {
                    ["method"] = "fuzzy",
                    ["distance"] = match.Distance,
                    ["similarity"] = match.Similarity,
                    ["matchIndex"] = match.StartIndex
                });
        }

        // Multiple candidates - return them for LLM to choose
        return CreateCandidatesResult(filePath, originalContent, candidateMatches, parameters.NewString);
    }

    private ToolResult CreateCandidatesResult(
        string filePath,
        string originalContent,
        List<FuzzyCandidateMatch> candidates,
        string newString)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Multiple fuzzy matches found. Please choose one by using anchor_edit or provide more context:");
        sb.AppendLine();
        
        for (var i = 0; i < candidates.Count; i++)
        {
            var c = candidates[i];
            sb.AppendLine($"Candidate {i + 1}:");
            sb.AppendLine($"  Index: {c.StartIndex}");
            sb.AppendLine($"  Length: {c.Length}");
            sb.AppendLine($"  Distance: {c.Distance}");
            sb.AppendLine($"  Similarity: {c.Similarity:P0}");
            sb.AppendLine($"  Text: {TruncateForDisplay(c.MatchedText, 100)}");
            sb.AppendLine();
        }

        return new ToolResult
        {
            Title = Path.GetFileName(filePath),
            Output = sb.ToString(),
            Metadata = new Dictionary<string, object>
            {
                ["method"] = "fuzzy_candidates",
                ["candidates"] = candidates,
                ["count"] = candidates.Count
            }
        };
    }

    private static int CountExactMatches(string content, string pattern)
    {
        var count = 0;
        var index = 0;
        while ((index = content.IndexOf(pattern, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += pattern.Length;
        }
        return count;
    }

    private static string ReplaceFirst(string text, string search, string replace)
    {
        var pos = text.IndexOf(search, StringComparison.Ordinal);
        if (pos < 0)
        {
            return text;
        }
        return text.Substring(0, pos) + replace + text.Substring(pos + search.Length);
    }

    private NormalizedMatchResult? TryMatchWithNormalizedLineEndings(string content, string pattern)
    {
        var normalizedContent = NormalizeLineEndings(content, out var contentMap);
        var normalizedPattern = NormalizeLineEndings(pattern, out _);

        var count = CountExactMatches(normalizedContent, normalizedPattern);
        if (count == 0)
        {
            return null;
        }

        if (count > 1)
        {
            throw new ArgumentException(
                $"Found {count} matches for oldString after normalizing line endings. Provide more surrounding context to make the match unique.");
        }

        // Find the actual position in original content
        var matchIndex = normalizedContent.IndexOf(normalizedPattern, StringComparison.Ordinal);
        var originalIndex = contentMap[matchIndex];
        var originalLength = GetOriginalLength(content, matchIndex, normalizedPattern.Length, contentMap);

        var newContent = content.Substring(0, originalIndex) 
            + pattern 
            + content.Substring(originalIndex + originalLength);

        return new NormalizedMatchResult
        {
            Content = newContent,
            Distance = 0
        };
    }

    private static string NormalizeLineEndings(string text, out List<int> positionMap)
    {
        positionMap = new List<int>();
        var result = new StringBuilder();
        var originalIndex = 0;

        foreach (var c in text)
        {
            positionMap.Add(originalIndex);
            if (c == '\r')
            {
                if (originalIndex + 1 < text.Length && text[originalIndex + 1] == '\n')
                {
                    result.Append('\n');
                    originalIndex += 2;
                }
                else
                {
                    result.Append('\n');
                    originalIndex++;
                }
            }
            else
            {
                result.Append(c);
                originalIndex++;
            }
        }
        positionMap.Add(originalIndex);

        return result.ToString();
    }

    private static int GetOriginalLength(string original, int normalizedStart, int normalizedLength, List<int> positionMap)
    {
        var startOriginal = positionMap[normalizedStart];
        var endNormalized = normalizedStart + normalizedLength;
        var endOriginal = endNormalized < positionMap.Count ? positionMap[endNormalized] : original.Length;
        return endOriginal - startOriginal;
    }

    private static string NormalizeWhitespace(string text)
    {
        return string.Join(" ", text.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries));
    }

    private static string TruncateForDisplay(string text, int maxLength)
    {
        if (text.Length <= maxLength)
        {
            return text;
        }
        return text.Substring(0, maxLength) + "...";
    }

    private class NormalizedMatchResult
    {
        public string Content { get; set; } = string.Empty;
        public int Distance { get; set; }
    }

    private class FuzzyCandidateMatch
    {
        public int StartIndex { get; set; }
        public int Length { get; set; }
        public string MatchedText { get; set; } = string.Empty;
        public int Distance { get; set; }
        public double Similarity { get; set; }
    }
}