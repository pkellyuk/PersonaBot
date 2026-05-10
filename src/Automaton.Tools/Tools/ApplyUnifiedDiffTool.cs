using System.Text.RegularExpressions;
using Automaton.Core.Abstracts;
using Automaton.Core.Interfaces;
using Automaton.Tools.Models;

namespace Automaton.Tools.Tools;

public sealed class ApplyUnifiedDiffTool : BaseTool<ApplyUnifiedDiffToolParameters>
{
    private static readonly Regex HunkHeaderRegex = new(@"^@@ -(?<oldStart>\d+)(,(?<oldCount>\d+))? \+(?<newStart>\d+)(,(?<newCount>\d+))? @@",
        RegexOptions.Compiled);

    public override string Id => "apply_unified_diff";

    public override string Description =>
        "Applies a unified diff hunk to a single file. Prefer this when you have a patch with stable context lines and multiple nearby edits.";

    public override JsonSchema Parameters { get; }

    public ApplyUnifiedDiffTool()
    {
        Parameters = CreateSchema(
            new Dictionary<string, JsonSchemaProperty>
            {
                ["filePath"] = Property("string", "The absolute path to the file to modify."),
                ["diff"] = Property("string", "A unified diff patch for this file, including one or more @@ hunk headers.")
            },
            new List<string> { "filePath", "diff" });
    }

    protected override async Task<ToolResult> ExecuteInternalAsync(ApplyUnifiedDiffToolParameters parameters, ToolContext context)
    {
        if (string.IsNullOrWhiteSpace(parameters.FilePath))
        {
            throw new ArgumentException("filePath is required");
        }

        if (string.IsNullOrWhiteSpace(parameters.Diff))
        {
            throw new ArgumentException("diff is required");
        }

        var filePath = await FileEditSupport.ResolvePathAndCheckPermissionAsync(context, parameters.FilePath);
        var originalContent = await FileEditSupport.ReadFileAsync(filePath, context.CancellationToken);
        var newContent = ApplyUnifiedDiff(originalContent, parameters.Diff);
        await FileEditSupport.WriteFileAsync(filePath, newContent, context.CancellationToken);

        return FileEditSupport.CreateEditResult(
            filePath,
            Path.GetFileName(filePath),
            originalContent,
            newContent,
            new Dictionary<string, object>
            {
                ["diffSource"] = parameters.Diff
            });
    }

    private static string ApplyUnifiedDiff(string originalContent, string diffText)
    {
        var originalLines = SplitLines(originalContent);
        var outputLines = new List<string>();
        var diffLines = SplitLines(diffText);
        var originalIndex = 0;
        var diffIndex = 0;

        while (diffIndex < diffLines.Count && !diffLines[diffIndex].StartsWith("@@", StringComparison.Ordinal))
        {
            diffIndex++;
        }

        while (diffIndex < diffLines.Count)
        {
            var header = HunkHeaderRegex.Match(diffLines[diffIndex]);
            if (!header.Success)
            {
                throw new ArgumentException($"Invalid unified diff hunk header: {diffLines[diffIndex]}");
            }

            var oldStart = int.Parse(header.Groups["oldStart"].Value);
            var targetIndex = Math.Max(oldStart - 1, 0);

            while (originalIndex < targetIndex && originalIndex < originalLines.Count)
            {
                outputLines.Add(originalLines[originalIndex]);
                originalIndex++;
            }

            diffIndex++;

            while (diffIndex < diffLines.Count && !diffLines[diffIndex].StartsWith("@@", StringComparison.Ordinal))
            {
                var line = diffLines[diffIndex];
                if (line.Length == 0)
                {
                    throw new ArgumentException("Malformed diff line inside hunk.");
                }

                var prefix = line[0];
                var payload = line[1..];

                switch (prefix)
                {
                    case ' ':
                        RequireOriginalLine(originalLines, originalIndex, payload, "context");
                        outputLines.Add(originalLines[originalIndex]);
                        originalIndex++;
                        break;
                    case '-':
                        RequireOriginalLine(originalLines, originalIndex, payload, "removal");
                        originalIndex++;
                        break;
                    case '+':
                        outputLines.Add(payload);
                        break;
                    case '\\':
                        break;
                    default:
                        throw new ArgumentException($"Unsupported diff line prefix '{prefix}'.");
                }

                diffIndex++;
            }
        }

        while (originalIndex < originalLines.Count)
        {
            outputLines.Add(originalLines[originalIndex]);
            originalIndex++;
        }

        var trailingNewline = originalContent.EndsWith("\n", StringComparison.Ordinal) || originalContent.EndsWith("\r", StringComparison.Ordinal);
        var result = string.Join(Environment.NewLine, outputLines);
        return trailingNewline ? result + Environment.NewLine : result;
    }

    private static void RequireOriginalLine(IReadOnlyList<string> originalLines, int index, string expected, string operation)
    {
        if (index >= originalLines.Count)
        {
            throw new ArgumentException($"Unified diff {operation} line exceeded the file length.");
        }

        if (!string.Equals(originalLines[index], expected, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"Unified diff {operation} mismatch at line {index + 1}. Expected '{expected}' but found '{originalLines[index]}'.");
        }
    }

    private static List<string> SplitLines(string content)
    {
        return content.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n')
            .ToList();
    }
}
