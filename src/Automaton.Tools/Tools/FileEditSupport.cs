using System.IO;
using System.Text;
using System.Text.Json;
using Automaton.Core.Interfaces;
using Automaton.Core.Services;
using Automaton.Tools.Models;

namespace Automaton.Tools.Tools;

internal static class FileEditSupport
{
    public static async Task<string> ResolvePathAndCheckPermissionAsync(ToolContext context, string filePath)
    {
        var resolvedPath = Path.IsPathRooted(filePath)
            ? filePath
            : Path.Combine(context.Directory, filePath);

        await CheckPermissionAsync(context, resolvedPath);
        return resolvedPath;
    }

    public static async Task<string> ReadFileAsync(string filePath, CancellationToken cancellationToken)
    {
        return await File.ReadAllTextAsync(filePath, Encoding.UTF8, cancellationToken);
    }

    public static async Task WriteFileAsync(string filePath, string content, CancellationToken cancellationToken)
    {
        var utf8WithBom = new UTF8Encoding(true);
        await File.WriteAllTextAsync(filePath, content, utf8WithBom, cancellationToken);
    }

    public static ToolResult CreateEditResult(
        string filePath,
        string title,
        string originalContent,
        string newContent,
        Dictionary<string, object>? metadata = null)
    {
        var diff = GenerateDiff(originalContent, newContent, filePath);
        var resultMetadata = metadata ?? new Dictionary<string, object>();
        resultMetadata["filePath"] = filePath;
        resultMetadata["diff"] = diff;

        return new ToolResult
        {
            Title = title,
            Output = "Edit applied successfully." + Environment.NewLine + Environment.NewLine + diff,
            Metadata = resultMetadata
        };
    }

    public static string GenerateDiff(string oldContent, string newContent, string filePath)
    {
        var oldLines = oldContent.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None);
        var newLines = newContent.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None);

        var diff = new StringBuilder();
        diff.AppendLine($"--- {filePath}");
        diff.AppendLine($"+++ {filePath}");

        var i = 0;
        var j = 0;

        while (i < oldLines.Length || j < newLines.Length)
        {
            if (i < oldLines.Length && j < newLines.Length && oldLines[i] == newLines[j])
            {
                diff.AppendLine($" {oldLines[i]}");
                i++;
                j++;
            }
            else if (j < newLines.Length && (i >= oldLines.Length || !oldLines.Skip(i).Any(line => line == newLines[j])))
            {
                diff.AppendLine($"+{newLines[j]}");
                j++;
            }
            else if (i < oldLines.Length && (j >= newLines.Length || !newLines.Skip(j).Any(line => line == oldLines[i])))
            {
                diff.AppendLine($"-{oldLines[i]}");
                i++;
            }
            else
            {
                if (i < oldLines.Length)
                {
                    diff.AppendLine($"-{oldLines[i]}");
                    i++;
                }

                if (j < newLines.Length)
                {
                    diff.AppendLine($"+{newLines[j]}");
                    j++;
                }
            }
        }

        return diff.ToString();
    }

    private static async Task CheckPermissionAsync(ToolContext context, string filePath)
    {
        if (context.AskPermissionCallback == null)
        {
            return;
        }

        var request = new PermissionRequest
        {
            Permission = "edit",
            Patterns = new List<string> { filePath },
            Always = new List<string> { "*" },
            Metadata = new Dictionary<string, object>
            {
                ["filepath"] = filePath
            }
        };

        await context.AskPermissionCallback(request);
    }
}
