using System.Text;
using System.Text.Json;
using Automaton.Core.Abstracts;
using Automaton.Core.Interfaces;
using Automaton.Core.Services;
using Automaton.Tools.Models;

namespace Automaton.Tools.Tools;

using Debug = AutomatonDebug;

/// <summary>
/// Tool for writing file contents.
/// </summary>
public class WriteTool : BaseTool<WriteToolParameters>, IRemoteInvokable
{
    public override string Id => "write";

    public override string Description => "Writes a file to the local filesystem. Overwrites existing file if present. Prefer Edit tool for modifying existing files.";

    public override JsonSchema Parameters { get; }

    public WriteTool()
    {
        Parameters = CreateSchema(
            new Dictionary<string, JsonSchemaProperty>
            {
                ["filePath"] = Property("string", "The absolute path to the file to write"),
                ["content"] = Property("string", "The content to write to the file"),
                ["deviceId"] = Property("string", "Optional. Write the file on a remote Automaton device instead of locally. Accepts the device ID (GUID) or the device name. Leave unset to write on this device.")
            },
            new List<string> { "filePath", "content" }
        );
    }

    protected override async Task<ToolResult> ExecuteInternalAsync(WriteToolParameters parameters, ToolContext context)
    {
        Debug.Log(Debug.DEBUG_INFO, $"[WriteTool.ExecuteInternalAsync] Entering for filePath: {parameters.FilePath}");
        
        if (string.IsNullOrEmpty(parameters.FilePath))
        {
            Debug.Log(Debug.DEBUG_ERROR, $"[WriteTool.ExecuteInternalAsync] filePath is required");
            throw new ArgumentException("filePath is required");
        }

        var filePath = Path.IsPathRooted(parameters.FilePath)
            ? parameters.FilePath
            : Path.Combine(context.Directory, parameters.FilePath);
        Debug.Log(Debug.DEBUG_INFO, $"[WriteTool.ExecuteInternalAsync] Resolved filePath: {filePath}");

        // Check permission
        await CheckPermission(context, filePath).ConfigureAwait(false);
        Debug.Log(Debug.DEBUG_INFO, $"[WriteTool.ExecuteInternalAsync] Permission check passed");

        try
        {
            // Use async file existence check to avoid blocking
            var existed = await FileExistsAsync(filePath, context.CancellationToken).ConfigureAwait(false);
            Debug.Log(Debug.DEBUG_INFO, $"[WriteTool.ExecuteInternalAsync] File exists: {existed}");

            // Create directory if it doesn't exist (sync is fine for mkdir)
            var directory = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
            {
                Debug.Log(Debug.DEBUG_INFO, $"[WriteTool.ExecuteInternalAsync] Creating directory: {directory}");
                Directory.CreateDirectory(directory);
            }

            // Write file with UTF-8 encoding (includes BOM for emoji compatibility)
            Debug.Log(Debug.DEBUG_INFO, $"[WriteTool.ExecuteInternalAsync] Writing {parameters.Content.Length} chars to file");
            var utf8WithBom = new System.Text.UTF8Encoding(true);
            await File.WriteAllTextAsync(filePath, parameters.Content, utf8WithBom, context.CancellationToken).ConfigureAwait(false);

            var action = existed ? "Overwritten" : "Created";
            Debug.Log(Debug.DEBUG_INFO, $"[WriteTool.ExecuteInternalAsync] {action} file: {filePath}");
            
            return new ToolResult
            {
                Title = Path.GetFileName(filePath),
                Output = $"{action} file: {filePath}",
                Metadata = new Dictionary<string, object>
                {
                    ["filePath"] = filePath,
                    ["action"] = action,
                    ["size"] = parameters.Content.Length
                }
            };
        }
        catch (IOException ex)
        {
            Debug.Log(Debug.DEBUG_ERROR, $"[WriteTool.ExecuteInternalAsync] Error writing file: {filePath}: {ex.Message}");
            throw new InvalidOperationException($"Error writing file: {filePath}", ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            Debug.Log(Debug.DEBUG_ERROR, $"[WriteTool.ExecuteInternalAsync] Access denied to file: {filePath}: {ex.Message}");
            throw new InvalidOperationException($"Access denied to file: {filePath}", ex);
        }
    }

    private async Task CheckPermission(ToolContext context, string filePath)
    {
        if (context.AskPermissionCallback != null)
        {
            var request = new PermissionRequest
            {
                Permission = "write",
                Patterns = new List<string> { filePath },
                Always = new List<string> { "*" },
                Metadata = new Dictionary<string, object>
                {
                    ["filepath"] = filePath
                }
            };

            await context.AskPermissionCallback(request).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Checks if a file exists asynchronously without blocking the calling thread.
    /// Uses File.GetAttributes which is faster than File.Exists for existence checks
    /// when combined with exception handling for true non-blocking behavior.
    /// </summary>
    private static async Task<bool> FileExistsAsync(string path, CancellationToken cancellationToken)
    {
        return await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                // File.Exists is relatively fast but we offload to thread pool anyway
                // to ensure this never blocks the UI thread
                return File.Exists(path);
            }
            catch
            {
                return false;
            }
        }, cancellationToken).ConfigureAwait(false);
    }
}
