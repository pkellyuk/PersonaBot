using System.Text;
using System.Text.Json;
using Automaton.Core.Abstracts;
using Automaton.Core.Interfaces;
using Automaton.Core.Services;
using Automaton.Tools.Models;

namespace Automaton.Tools.Tools;

using Debug = AutomatonDebug;

/// <summary>
/// Tool for editing file contents by replacing text.
/// </summary>
public class EditTool : BaseTool<EditToolParameters>
{
    public override string Id => "edit";

    public override string Description => "Performs exact string replacements in files. When editing text from Read tool output, ensure you preserve the exact indentation (tabs/spaces) as it appears. The edit will FAIL if oldString is not unique in the file. Either provide a larger string with more surrounding context to make it unique or use replaceAll to change every instance of oldString.";

    public override JsonSchema Parameters { get; }

    public EditTool()
    {
        Parameters = CreateSchema(
            new Dictionary<string, JsonSchemaProperty>
            {
                ["filePath"] = Property("string", "The absolute path to the file to modify"),
                ["oldString"] = Property("string", "The text to replace"),
                ["newString"] = Property("string", "The text to replace it with (must be different from oldString)"),
                ["replaceAll"] = Property("boolean", "Replace all occurrences of oldString (default false)")
            },
            new List<string> { "filePath", "oldString", "newString" }
        );
    }

    protected override async Task<ToolResult> ExecuteInternalAsync(EditToolParameters parameters, ToolContext context)
    {
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[EditTool.ExecuteInternalAsync] Entering for filePath: {parameters.FilePath}");
        
        if (string.IsNullOrEmpty(parameters.FilePath))
        {
            AutomatonDebug.Log(AutomatonDebug.DEBUG_ERROR, $"[EditTool.ExecuteInternalAsync] filePath is required");
            throw new ArgumentException("filePath is required");
        }

        if (parameters.OldString == parameters.NewString)
        {
            AutomatonDebug.Log(AutomatonDebug.DEBUG_WARNING, $"[EditTool.ExecuteInternalAsync] oldString and newString are identical");
            throw new ArgumentException("No changes to apply: oldString and newString are identical.");
        }

        var filePath = await FileEditSupport.ResolvePathAndCheckPermissionAsync(context, parameters.FilePath);
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[EditTool.ExecuteInternalAsync] Permission check passed, filePath: {filePath}");

        string originalContent;
        string newContent;

        try
        {
            // Read file
            AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[EditTool.ExecuteInternalAsync] Reading file: {filePath}");
            originalContent = await FileEditSupport.ReadFileAsync(filePath, context.CancellationToken);
            AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[EditTool.ExecuteInternalAsync] Read {originalContent.Length} chars");

            // Perform replacement
            AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[EditTool.ExecuteInternalAsync] Performing replacement");
            newContent = Replace(originalContent, parameters.OldString, parameters.NewString, parameters.ReplaceAll);
            AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[EditTool.ExecuteInternalAsync] Replacement done, new content length: {newContent.Length}");

            // Write file
            AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[EditTool.ExecuteInternalAsync] Writing file: {filePath}");
            await FileEditSupport.WriteFileAsync(filePath, newContent, context.CancellationToken);
            AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[EditTool.ExecuteInternalAsync] File written successfully");
        }
        catch (IOException ex)
        {
            AutomatonDebug.Log(AutomatonDebug.DEBUG_ERROR, $"[EditTool.ExecuteInternalAsync] Error accessing file: {filePath}: {ex.Message}");
            throw new InvalidOperationException($"Error accessing file: {filePath}", ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            AutomatonDebug.Log(AutomatonDebug.DEBUG_ERROR, $"[EditTool.ExecuteInternalAsync] Access denied to file: {filePath}: {ex.Message}");
            throw new InvalidOperationException($"Access denied to file: {filePath}", ex);
        }

        // Generate diff
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[EditTool.ExecuteInternalAsync] Generating diff");
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[EditTool.ExecuteInternalAsync] Edit completed successfully");

        return FileEditSupport.CreateEditResult(
            filePath,
            Path.GetFileName(filePath),
            originalContent,
            newContent,
            new Dictionary<string, object>
            {
                ["oldString"] = parameters.OldString,
                ["newString"] = parameters.NewString,
                ["replaceAll"] = parameters.ReplaceAll
            });
    }

    private string Replace(string content, string oldString, string newString, bool replaceAll)
    {
        // Handle empty oldString (insertion at beginning)
        if (string.IsNullOrEmpty(oldString))
        {
            return newString + content;
        }

        // Count occurrences
        var count = CountOccurrences(content, oldString);

        if (count > 0)
        {
            if (count > 1 && !replaceAll)
            {
                throw new ArgumentException(
                    $"Found {count} matches for oldString. Provide more surrounding context to make the match unique, or set replaceAll to true.");
            }

            return replaceAll
                ? content.Replace(oldString, newString)
                : ReplaceFirst(content, oldString, newString);
        }

        var normalizedMatch = TryReplaceWithNormalizedLineEndings(content, oldString, newString, replaceAll);
        if (normalizedMatch != null)
        {
            return normalizedMatch;
        }

        throw new ArgumentException(
            "Could not find oldString in the file. It must match exactly, including whitespace and indentation. Line-ending differences are tolerated automatically.");
    }

    private int CountOccurrences(string content, string pattern)
    {
        int count = 0;
        int index = 0;

        while ((index = content.IndexOf(pattern, index, StringComparison.Ordinal)) != -1)
        {
            count++;
            index += pattern.Length;
        }

        return count;
    }

    private string ReplaceFirst(string text, string search, string replace)
    {
        var pos = text.IndexOf(search, StringComparison.Ordinal);
        if (pos < 0)
        {
            return text;
        }

        return text.Substring(0, pos) + replace + text.Substring(pos + search.Length);
    }

    private string? TryReplaceWithNormalizedLineEndings(string content, string oldString, string newString, bool replaceAll)
    {
        var normalizedContent = NormalizeLineEndings(content, out var contentMap);
        var normalizedOldString = NormalizeLineEndings(oldString, out _);

        var normalizedCount = CountOccurrences(normalizedContent, normalizedOldString);
        if (normalizedCount == 0)
        {
            return null;
        }

        if (normalizedCount > 1 && !replaceAll)
        {
            throw new ArgumentException(
                $"Found {normalizedCount} matches for oldString after normalizing line endings. Provide more surrounding context to make the match unique, or set replaceAll to true.");
        }

        var replacement = ConvertToPreferredLineEnding(newString, DetectPreferredLineEnding(content));
        var matches = FindMatchRanges(normalizedContent, normalizedOldString, contentMap);

        if (!replaceAll)
        {
            var match = matches[0];
            return content[..match.Start] + replacement + content[match.End..];
        }

        var builder = new StringBuilder(content);
        for (var index = matches.Count - 1; index >= 0; index--)
        {
            var match = matches[index];
            builder.Remove(match.Start, match.End - match.Start);
            builder.Insert(match.Start, replacement);
        }

        return builder.ToString();
    }

    private static List<(int Start, int End)> FindMatchRanges(string normalizedContent, string normalizedOldString, IReadOnlyList<int> contentMap)
    {
        var matches = new List<(int Start, int End)>();
        var searchIndex = 0;

        while (true)
        {
            var normalizedIndex = normalizedContent.IndexOf(normalizedOldString, searchIndex, StringComparison.Ordinal);
            if (normalizedIndex < 0)
            {
                break;
            }

            matches.Add((contentMap[normalizedIndex], contentMap[normalizedIndex + normalizedOldString.Length]));
            searchIndex = normalizedIndex + normalizedOldString.Length;
        }

        return matches;
    }

    private static string NormalizeLineEndings(string text, out List<int> indexMap)
    {
        indexMap = new List<int>(text.Length + 1);
        var builder = new StringBuilder(text.Length);

        for (var i = 0; i < text.Length; i++)
        {
            indexMap.Add(i);

            if (text[i] == '\r')
            {
                if (i + 1 < text.Length && text[i + 1] == '\n')
                {
                    i++;
                }

                builder.Append('\n');
                continue;
            }

            builder.Append(text[i]);
        }

        indexMap.Add(text.Length);
        return builder.ToString();
    }

    private static string DetectPreferredLineEnding(string content)
    {
        if (content.Contains("\r\n", StringComparison.Ordinal))
        {
            return "\r\n";
        }

        if (content.Contains('\n'))
        {
            return "\n";
        }

        if (content.Contains('\r'))
        {
            return "\r";
        }

        return Environment.NewLine;
    }

    private static string ConvertToPreferredLineEnding(string text, string lineEnding)
    {
        return text
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Replace("\n", lineEnding, StringComparison.Ordinal);
    }

}
