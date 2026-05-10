using Automaton.Core.Abstracts;
using Automaton.Core.Interfaces;
using Automaton.Tools.Models;

namespace Automaton.Tools.Tools;

public sealed class AnchorEditTool : BaseTool<AnchorEditToolParameters>
{
    public override string Id => "anchor_edit";

    public override string Description =>
        "Replaces a region in a file using unique start and end anchor strings. Prefer this when exact replacement is brittle but nearby context is stable.";

    public override JsonSchema Parameters { get; }

    public AnchorEditTool()
    {
        Parameters = CreateSchema(
            new Dictionary<string, JsonSchemaProperty>
            {
                ["filePath"] = Property("string", "The absolute path to the file to modify."),
                ["startAnchor"] = Property("string", "Unique text marking the start of the region to replace."),
                ["endAnchor"] = Property("string", "Unique text marking the end of the region to replace."),
                ["newText"] = Property("string", "Replacement text for the anchored region."),
                ["includeAnchors"] = Property("boolean", "If true, replace the anchors themselves too. Default false.")
            },
            new List<string> { "filePath", "startAnchor", "endAnchor", "newText" });
    }

    protected override async Task<ToolResult> ExecuteInternalAsync(AnchorEditToolParameters parameters, ToolContext context)
    {
        if (string.IsNullOrWhiteSpace(parameters.FilePath))
        {
            throw new ArgumentException("filePath is required");
        }

        if (string.IsNullOrWhiteSpace(parameters.StartAnchor))
        {
            throw new ArgumentException("startAnchor is required");
        }

        if (string.IsNullOrWhiteSpace(parameters.EndAnchor))
        {
            throw new ArgumentException("endAnchor is required");
        }

        var filePath = await FileEditSupport.ResolvePathAndCheckPermissionAsync(context, parameters.FilePath);
        var originalContent = await FileEditSupport.ReadFileAsync(filePath, context.CancellationToken);

        var startMatches = FindOccurrences(originalContent, parameters.StartAnchor);
        if (startMatches.Count == 0)
        {
            throw new ArgumentException("startAnchor was not found in the file.");
        }

        if (startMatches.Count > 1)
        {
            throw new ArgumentException($"startAnchor matched {startMatches.Count} times. Provide a more specific anchor.");
        }

        var endMatches = FindOccurrences(originalContent, parameters.EndAnchor);
        if (endMatches.Count == 0)
        {
            throw new ArgumentException("endAnchor was not found in the file.");
        }

        if (endMatches.Count > 1)
        {
            throw new ArgumentException($"endAnchor matched {endMatches.Count} times. Provide a more specific anchor.");
        }

        var startIndex = startMatches[0];
        var endIndex = endMatches[0];

        if (endIndex < startIndex)
        {
            throw new ArgumentException("endAnchor appears before startAnchor.");
        }

        var replaceStart = parameters.IncludeAnchors ? startIndex : startIndex + parameters.StartAnchor.Length;
        var replaceEnd = parameters.IncludeAnchors ? endIndex + parameters.EndAnchor.Length : endIndex;

        if (replaceEnd < replaceStart)
        {
            throw new ArgumentException("The computed replacement region is invalid.");
        }

        var newContent = originalContent[..replaceStart] + parameters.NewText + originalContent[replaceEnd..];
        await FileEditSupport.WriteFileAsync(filePath, newContent, context.CancellationToken);

        return FileEditSupport.CreateEditResult(
            filePath,
            Path.GetFileName(filePath),
            originalContent,
            newContent,
            new Dictionary<string, object>
            {
                ["startAnchor"] = parameters.StartAnchor,
                ["endAnchor"] = parameters.EndAnchor,
                ["includeAnchors"] = parameters.IncludeAnchors
            });
    }

    private static List<int> FindOccurrences(string content, string search)
    {
        var matches = new List<int>();
        var index = 0;

        while ((index = content.IndexOf(search, index, StringComparison.Ordinal)) >= 0)
        {
            matches.Add(index);
            index += search.Length;
        }

        return matches;
    }
}
