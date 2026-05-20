using System.Text.Json;
using Automaton.Core.Abstracts;
using Automaton.Core.Interfaces;
using Automaton.Core.Services;
using Automaton.Tools.Models;

namespace Automaton.Tools.Tools;

using Debug = AutomatonDebug;

/// <summary>
/// Tool for reading file contents.
/// </summary>
public class ReadTool : BaseTool<ReadToolParameters>, IRemoteInvokable
{
    private const int LargeFileThresholdBytes = 64 * 1024;
    private const int DefaultChunkLineCount = 200;
    private const int MaxExplicitLineCount = 400;
    private const int MaxReturnedCharacters = 24_000;

    public override string Id => "read";

    public override string Description => "Reads a file from the local filesystem. The tool checks file size first and returns safe, line-numbered chunks for larger files so you can continue with offset and limit.";

    public override JsonSchema Parameters { get; }

    public ReadTool()
    {
        Parameters = CreateSchema(
            new Dictionary<string, JsonSchemaProperty>
            {
                ["filePath"] = Property("string", "The absolute path to the file to read"),
                ["offset"] = Property("integer", "Zero-based line offset to start reading from. Use this to continue reading a file chunk by chunk."),
                ["limit"] = Property("integer", "Maximum number of lines to read for this request. Use small chunks for large or unknown-size files."),
                ["deviceId"] = Property("string", "Optional. Read the file from a remote Automaton device instead of locally. Accepts the device ID (GUID) or the device name. Leave unset to read from this device.")
            },
            new List<string> { "filePath" }
        );
    }

    protected override async Task<ToolResult> ExecuteInternalAsync(ReadToolParameters parameters, ToolContext context)
    {
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[ReadTool.ExecuteInternalAsync] Entering for filePath: {parameters.FilePath}");
        
        if (string.IsNullOrEmpty(parameters.FilePath))
        {
            AutomatonDebug.Log(AutomatonDebug.DEBUG_ERROR, $"[ReadTool.ExecuteInternalAsync] filePath is required");
            throw new ArgumentException("filePath is required");
        }

        // Check if file is within allowed directory
        await CheckPermission(context, parameters.FilePath);
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[ReadTool.ExecuteInternalAsync] Permission check passed");

        // Read file contents
        string content;
        string resolvedFilePath = parameters.FilePath;
        try
        {
            var filePath = Path.IsPathRooted(parameters.FilePath)
                ? parameters.FilePath
                : Path.Combine(context.Directory, parameters.FilePath);

            resolvedFilePath = filePath;

            if (!File.Exists(filePath))
            {
                AutomatonDebug.Log(AutomatonDebug.DEBUG_ERROR, $"[ReadTool.ExecuteInternalAsync] File not found: {filePath}");
                throw new FileNotFoundException($"File not found: {filePath}");
            }
            
            AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[ReadTool.ExecuteInternalAsync] File exists, reading: {filePath}");

            var fileInfo = new FileInfo(filePath);
            var requestedOffset = Math.Max(parameters.Offset ?? 0, 0);
            var explicitLimit = parameters.Limit.HasValue;
            var effectiveLineLimit = explicitLimit
                ? Math.Clamp(parameters.Limit!.Value, 1, MaxExplicitLineCount)
                : fileInfo.Length > LargeFileThresholdBytes
                    ? DefaultChunkLineCount
                    : (int?)null;

            if (explicitLimit && parameters.Limit > MaxExplicitLineCount)
            {
                AutomatonDebug.Log(
                    AutomatonDebug.DEBUG_WARNING,
                    $"[ReadTool.ExecuteInternalAsync] Clamped requested line count from {parameters.Limit} to {MaxExplicitLineCount}");
            }

            var readResult = await ReadSliceAsync(
                filePath,
                requestedOffset,
                effectiveLineLimit,
                context.CancellationToken);

            var outputLines = BuildOutput(
                fileInfo,
                requestedOffset,
                effectiveLineLimit,
                explicitLimit,
                readResult);

            content = string.Join(Environment.NewLine, outputLines);
            var actualLineCount = content.Split('\n').Length;
            AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[ReadTool.ExecuteInternalAsync] Read {actualLineCount} lines from file");
            AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[ReadTool.ExecuteInternalAsync] Completed successfully");

            return new ToolResult
            {
                Title = Path.GetFileName(parameters.FilePath),
                Output = content,
                Metadata = BuildMetadata(
                    parameters,
                    resolvedFilePath,
                    fileInfo,
                    requestedOffset,
                    effectiveLineLimit,
                    explicitLimit,
                    readResult)
            };
        }
        catch (UnauthorizedAccessException ex)
        {
            AutomatonDebug.Log(AutomatonDebug.DEBUG_ERROR, $"[ReadTool.ExecuteInternalAsync] Access denied to file: {parameters.FilePath}: {ex.Message}");
            throw new InvalidOperationException($"Access denied to file: {parameters.FilePath}", ex);
        }
        catch (IOException ex)
        {
            AutomatonDebug.Log(AutomatonDebug.DEBUG_ERROR, $"[ReadTool.ExecuteInternalAsync] Error reading file: {parameters.FilePath}: {ex.Message}");
            throw new InvalidOperationException($"Error reading file: {parameters.FilePath}", ex);
        }
    }

    private async Task CheckPermission(ToolContext context, string filePath)
    {
        // TODO: Implement proper permission checking
        // For now, just check if we have a permission callback
        if (context.AskPermissionCallback != null)
        {
            var request = new PermissionRequest
            {
                Permission = "read",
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

    private static async Task<ReadSliceResult> ReadSliceAsync(
        string filePath,
        int startLine,
        int? lineLimit,
        CancellationToken cancellationToken)
    {
        var selectedLines = new List<string>();
        var totalLinesSeen = 0;
        var emittedCharacters = 0;
        var hasMoreLines = false;
        var hitCharacterBudget = false;

        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);

        while (true)
        {
            var line = await reader.ReadLineAsync(cancellationToken);
            if (line == null)
            {
                break;
            }

            totalLinesSeen++;
            if (totalLinesSeen <= startLine)
            {
                continue;
            }

            if (lineLimit.HasValue && selectedLines.Count >= lineLimit.Value)
            {
                hasMoreLines = true;
                break;
            }

            var remainingCharacters = MaxReturnedCharacters - emittedCharacters;
            if (remainingCharacters <= 0)
            {
                hasMoreLines = true;
                hitCharacterBudget = true;
                break;
            }

            if (line.Length > remainingCharacters)
            {
                var truncatedLine = line[..remainingCharacters] + " ... [truncated]";
                selectedLines.Add(truncatedLine);
                emittedCharacters = MaxReturnedCharacters;
                hasMoreLines = true;
                hitCharacterBudget = true;
                break;
            }

            selectedLines.Add(line);
            emittedCharacters += line.Length + Environment.NewLine.Length;
        }

        var returnedFirstLine = selectedLines.Count == 0 ? 0 : startLine + 1;
        var returnedLastLine = selectedLines.Count == 0 ? 0 : startLine + selectedLines.Count;
        var reachedEndOfFile = !hasMoreLines;
        var totalLineCount = reachedEndOfFile ? (int?)totalLinesSeen : null;
        var offsetPastEnd = selectedLines.Count == 0 && reachedEndOfFile && startLine > 0 && totalLinesSeen < startLine;

        return new ReadSliceResult(
            selectedLines,
            returnedFirstLine,
            returnedLastLine,
            totalLineCount,
            hasMoreLines,
            hitCharacterBudget,
            offsetPastEnd);
    }

    private static List<string> BuildOutput(
        FileInfo fileInfo,
        int requestedOffset,
        int? effectiveLineLimit,
        bool explicitLimit,
        ReadSliceResult readResult)
    {
        var outputLines = new List<string>
        {
            $"File: {fileInfo.FullName}",
            $"Size: {FormatFileSize(fileInfo.Length)} ({fileInfo.Length:N0} bytes)"
        };

        if (readResult.OffsetPastEnd)
        {
            outputLines.Add($"Requested offset {requestedOffset} is past the end of the file.");
            outputLines.Add($"Total lines: {readResult.TotalLineCount ?? 0}");
            return outputLines;
        }

        var isSafeChunkedRead = !explicitLimit && fileInfo.Length > LargeFileThresholdBytes;
        if (readResult.SelectedLines.Count == 0)
        {
            outputLines.Add("The file is empty.");
            return outputLines;
        }

        if (readResult.TotalLineCount.HasValue && !readResult.HasMoreLines && !explicitLimit && !isSafeChunkedRead)
        {
            outputLines.Add($"Read entire file ({readResult.TotalLineCount.Value:N0} lines).");
        }
        else if (readResult.TotalLineCount.HasValue)
        {
            outputLines.Add($"Showing lines {readResult.FirstReturnedLineNumber}-{readResult.LastReturnedLineNumber} of {readResult.TotalLineCount.Value:N0}.");
        }
        else
        {
            outputLines.Add($"Showing lines {readResult.FirstReturnedLineNumber}-{readResult.LastReturnedLineNumber}.");
        }

        if (isSafeChunkedRead)
        {
            outputLines.Add($"This file is larger than {FormatFileSize(LargeFileThresholdBytes)}, so read returned a safe chunk automatically.");
        }

        if (readResult.HitCharacterBudget)
        {
            outputLines.Add($"Output stopped early to stay within the safe response budget (~{MaxReturnedCharacters:N0} characters).");
        }

        if (readResult.HasMoreLines)
        {
            outputLines.Add($"To continue, call read again with offset={readResult.LastReturnedLineNumber} and limit={effectiveLineLimit ?? DefaultChunkLineCount}.");
        }

        outputLines.Add(string.Empty);
        for (var i = 0; i < readResult.SelectedLines.Count; i++)
        {
            outputLines.Add($"{readResult.FirstReturnedLineNumber + i}: {readResult.SelectedLines[i]}");
        }

        return outputLines;
    }

    private static Dictionary<string, object> BuildMetadata(
        ReadToolParameters parameters,
        string resolvedFilePath,
        FileInfo fileInfo,
        int requestedOffset,
        int? effectiveLineLimit,
        bool explicitLimit,
        ReadSliceResult readResult)
    {
        var metadata = new Dictionary<string, object>
        {
            ["filePath"] = resolvedFilePath,
            ["requestedOffset"] = parameters.Offset ?? 0,
            ["requestedLimit"] = parameters.Limit ?? 0,
            ["returnedOffset"] = requestedOffset,
            ["returnedLineCount"] = readResult.SelectedLines.Count,
            ["fileSizeBytes"] = fileInfo.Length,
            ["hasMoreLines"] = readResult.HasMoreLines,
            ["hitCharacterBudget"] = readResult.HitCharacterBudget,
            ["usedAutomaticChunking"] = !explicitLimit && fileInfo.Length > LargeFileThresholdBytes
        };

        if (effectiveLineLimit.HasValue)
        {
            metadata["appliedLineLimit"] = effectiveLineLimit.Value;
        }

        if (readResult.TotalLineCount.HasValue)
        {
            metadata["totalLineCount"] = readResult.TotalLineCount.Value;
        }

        if (readResult.HasMoreLines)
        {
            metadata["nextOffset"] = readResult.LastReturnedLineNumber;
        }

        return metadata;
    }

    private static string FormatFileSize(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double size = bytes;
        var unitIndex = 0;

        while (size >= 1024 && unitIndex < units.Length - 1)
        {
            size /= 1024;
            unitIndex++;
        }

        return unitIndex == 0
            ? $"{size:0} {units[unitIndex]}"
            : $"{size:0.0} {units[unitIndex]}";
    }

    private sealed record ReadSliceResult(
        List<string> SelectedLines,
        int FirstReturnedLineNumber,
        int LastReturnedLineNumber,
        int? TotalLineCount,
        bool HasMoreLines,
        bool HitCharacterBudget,
        bool OffsetPastEnd);
}
