using System.Text;
using Automaton.Core.Abstracts;
using Automaton.Core.Interfaces;
using Automaton.Core.Services;
using Automaton.Tools.Models;
using ManagedWget;

namespace Automaton.Tools.Tools;

using Debug = AutomatonDebug;

/// <summary>
/// Tool for downloading files from HTTP(S) URLs using fully managed C# code.
/// </summary>
public class DownloadTool : BaseTool<DownloadToolParameters>
{
    private const int DefaultTimeoutMs = 120000;
    private const int MaxTimeoutMs = 600000;

    public override string Id => "download";

    public override string Description => "Downloads a file from an HTTP or HTTPS URL and saves it to disk. Uses fully managed C# code (no native dependencies). Returns the download result including file path, size, and download statistics.";

    public override JsonSchema Parameters { get; }

    public DownloadTool()
    {
        Parameters = CreateSchema(
            new Dictionary<string, JsonSchemaProperty>
            {
                ["url"] = Property("string", "The HTTP or HTTPS URL to download from"),
                ["outputPath"] = Property("string", "Optional output file path. If not specified, the file will be saved in the current directory with the name from the URL."),
                ["timeout"] = Property("integer", "Optional timeout in milliseconds (max 600000). Defaults to 120000.")
            },
            new List<string> { "url" }
        );
    }

    protected override async Task<ToolResult> ExecuteInternalAsync(DownloadToolParameters parameters, ToolContext context)
    {
        Debug.Log(Debug.DEBUG_INFO, $"[DownloadTool.ExecuteInternalAsync] Entering for URL: {parameters.Url}");

        if (string.IsNullOrWhiteSpace(parameters.Url))
        {
            Debug.Log(Debug.DEBUG_ERROR, "[DownloadTool.ExecuteInternalAsync] url is required");
            throw new ArgumentException("url is required");
        }

        if (!Uri.TryCreate(parameters.Url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            Debug.Log(Debug.DEBUG_ERROR, $"[DownloadTool.ExecuteInternalAsync] Invalid URL: {parameters.Url}");
            throw new ArgumentException("url must be an absolute http or https URL");
        }

        var timeout = Math.Clamp(parameters.Timeout ?? DefaultTimeoutMs, 1, MaxTimeoutMs);
        
        // Determine output path
        var outputPath = parameters.OutputPath ?? GetDefaultOutputPath(uri, context.Directory);
        var absoluteOutputPath = Path.IsPathRooted(outputPath) 
            ? outputPath 
            : Path.Combine(context.Directory, outputPath);

        await CheckPermissionAsync(context, uri);

        context.MetadataCallback?.Invoke("download", new Dictionary<string, object>
        {
            ["url"] = uri.ToString(),
            ["outputPath"] = absoluteOutputPath,
            ["status"] = "starting"
        });

        // Create cancellation token with timeout
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
        cts.CancelAfter(timeout);

        try
        {
            // Perform the download using ManagedWget on a background thread
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            
            await Task.Run(() => Wget.DownloadAsync(uri.ToString(), absoluteOutputPath, cts.Token));
            
            stopwatch.Stop();
            var downloadTimeMs = stopwatch.ElapsedMilliseconds;

            // Get file info
            var fileInfo = new System.IO.FileInfo(absoluteOutputPath);
            var fileSize = fileInfo.Length;
            var downloadSpeed = fileSize > 0 ? ((double)fileSize / downloadTimeMs * 1000) : 0;

            context.MetadataCallback?.Invoke("download", new Dictionary<string, object>
            {
                ["url"] = uri.ToString(),
                ["outputPath"] = absoluteOutputPath,
                ["status"] = "completed",
                ["fileSize"] = fileSize,
                ["downloadTimeMs"] = downloadTimeMs,
                ["downloadSpeedBps"] = downloadSpeed
            });

            var output = new StringBuilder();
            output.AppendLine($"Downloaded: {uri}");
            output.AppendLine($"To: {absoluteOutputPath}");
            output.AppendLine($"Size: {FormatFileSize(fileSize)}");
            output.AppendLine($"Time: {downloadTimeMs}ms");
            output.AppendLine($"Speed: {FormatFileSize((long)downloadSpeed)}/s");

            return new ToolResult
            {
                Title = $"Downloaded {Path.GetFileName(absoluteOutputPath)}",
                Output = output.ToString(),
                Metadata = new Dictionary<string, object>
                {
                    ["url"] = uri.ToString(),
                    ["outputPath"] = absoluteOutputPath,
                    ["fileSize"] = fileSize,
                    ["downloadTimeMs"] = downloadTimeMs,
                    ["downloadSpeedBps"] = downloadSpeed,
                    ["fileName"] = Path.GetFileName(absoluteOutputPath)
                }
            };
        }
        catch (OperationCanceledException) when (!context.CancellationToken.IsCancellationRequested)
        {
            Debug.Log(Debug.DEBUG_ERROR, $"[DownloadTool.ExecuteInternalAsync] Timed out downloading: {uri}");
            throw new TimeoutException($"Downloading {uri} timed out after {timeout}ms");
        }
        catch (Exception ex)
        {
            Debug.Log(Debug.DEBUG_ERROR, $"[DownloadTool.ExecuteInternalAsync] Failed downloading {uri}: {ex.Message}");
            throw new InvalidOperationException($"Failed to download {uri}: {ex.Message}", ex);
        }
    }

    private static string GetDefaultOutputPath(Uri uri, string currentDirectory)
    {
        // Extract filename from URL
        var path = uri.AbsolutePath;
        var fileName = Path.GetFileName(path);
        
        // If no filename in URL, use hash of URL
        if (string.IsNullOrWhiteSpace(fileName) || fileName == "/")
        {
            fileName = $"download_{GetUrlHash(uri)}";
        }
        
        return fileName;
    }

    private static string GetUrlHash(Uri uri)
    {
        // Simple hash based on URL
        return uri.ToString().GetHashCode().ToString("x");
    }

    private static string FormatFileSize(long bytes)
    {
        string[] sizes = { "B", "KB", "MB", "GB", "TB" };
        int order = 0;
        double size = bytes;
        
        while (size >= 1024 && order < sizes.Length - 1)
        {
            order++;
            size /= 1024;
        }
        
        return $"{size:0.##} {sizes[order]}";
    }

    private async Task CheckPermissionAsync(ToolContext context, Uri uri)
    {
        if (context.AskPermissionCallback == null)
        {
            return;
        }

        var request = new PermissionRequest
        {
            Permission = "download",
            Patterns = new List<string> { uri.ToString() },
            Always = new List<string> { uri.GetLeftPart(UriPartial.Authority) + "/*" },
            Metadata = new Dictionary<string, object>
            {
                ["url"] = uri.ToString(),
                ["host"] = uri.Host
            }
        };

        await context.AskPermissionCallback(request);
    }
}
