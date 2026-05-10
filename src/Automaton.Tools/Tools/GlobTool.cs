using System.Text.Json;
using Automaton.Core.Abstracts;
using Automaton.Core.Interfaces;
using Automaton.Core.Services;
using Automaton.Tools.Models;

namespace Automaton.Tools.Tools;

using Debug = AutomatonDebug;

/// <summary>
/// Tool for finding files by glob pattern.
/// </summary>
public class GlobTool : BaseTool<GlobToolParameters>
{
    public override string Id => "glob";

    public override string Description => "Fast file pattern matching tool that works with any codebase size. Supports glob patterns like \"**/*.js\" or \"src/**/*.ts\". Returns matching file paths sorted by modification time.";

    public override JsonSchema Parameters { get; }

    public GlobTool()
    {
        Parameters = CreateSchema(
            new Dictionary<string, JsonSchemaProperty>
            {
                ["pattern"] = Property("string", "The glob pattern to match files against"),
                ["path"] = Property("string", "The directory to search in. If not specified, the current working directory will be used.")
            },
            new List<string> { "pattern" }
        );
    }

    protected override async Task<ToolResult> ExecuteInternalAsync(GlobToolParameters parameters, ToolContext context)
    {
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[GlobTool.ExecuteInternalAsync] Entering for pattern: {parameters.Pattern}");
        
        if (string.IsNullOrEmpty(parameters.Pattern))
        {
            AutomatonDebug.Log(AutomatonDebug.DEBUG_ERROR, $"[GlobTool.ExecuteInternalAsync] pattern is required");
            throw new ArgumentException("pattern is required");
        }

        var searchPath = parameters.Path ?? context.Directory;
        if (!Path.IsPathRooted(searchPath))
        {
            searchPath = Path.Combine(context.Directory, searchPath);
        }
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[GlobTool.ExecuteInternalAsync] Search path: {searchPath}");

        // Check permission
        await CheckPermission(context, searchPath);
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[GlobTool.ExecuteInternalAsync] Permission check passed");

        if (!Directory.Exists(searchPath))
        {
            AutomatonDebug.Log(AutomatonDebug.DEBUG_ERROR, $"[GlobTool.ExecuteInternalAsync] Directory not found: {searchPath}");
            throw new DirectoryNotFoundException($"Directory not found: {searchPath}");
        }

        // Simple glob implementation (for now, can be enhanced with proper glob library)
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[GlobTool.ExecuteInternalAsync] Finding files with pattern: {parameters.Pattern}");
        var files = await FindFilesAsync(searchPath, parameters.Pattern, context.CancellationToken);
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[GlobTool.ExecuteInternalAsync] Found {files.Count} files");

        // Sort by modification time (newest first)
        var fileInfos = files.Select(f => new FileInfo(f)).ToList();
        fileInfos.Sort((a, b) => b.LastWriteTime.CompareTo(a.LastWriteTime));

        var output = new List<string>();
        if (fileInfos.Count == 0)
        {
            output.Add("No files found");
        }
        else
        {
            output.AddRange(fileInfos.Select(f => f.FullName));
        }

        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[GlobTool.ExecuteInternalAsync] Completed, found {fileInfos.Count} files");
        
        return new ToolResult
        {
            Title = Path.GetRelativePath(context.Directory, searchPath),
            Output = string.Join(Environment.NewLine, output),
            Metadata = new Dictionary<string, object>
            {
                ["count"] = fileInfos.Count,
                ["pattern"] = parameters.Pattern,
                ["path"] = searchPath
            }
        };
    }

    private async Task<List<string>> FindFilesAsync(string directory, string pattern, CancellationToken cancellationToken)
    {
        var files = new List<string>();

        // Simple glob pattern matching for common patterns
        // TODO: Replace with proper glob library
        try
        {
            var searchOption = pattern.Contains("**") ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;

            // Convert glob pattern to .NET search pattern
            var searchPattern = ConvertGlobToSearchPattern(pattern);

            files.AddRange(Directory.EnumerateFiles(directory, searchPattern, searchOption));
        }
        catch (UnauthorizedAccessException)
        {
            // Skip directories we can't access
        }
        catch (DirectoryNotFoundException)
        {
            // Directory doesn't exist
        }

        return files;
    }

    private string ConvertGlobToSearchPattern(string globPattern)
    {
        // Simple conversion for common patterns
        // Replace **/*.ext with *.ext for recursive search (handled by SearchOption)
        var pattern = globPattern;

        if (pattern.StartsWith("**/"))
        {
            pattern = pattern.Substring(3);
        }

        return pattern;
    }

    private async Task CheckPermission(ToolContext context, string directory)
    {
        if (context.AskPermissionCallback != null)
        {
            var request = new PermissionRequest
            {
                Permission = "glob",
                Patterns = new List<string> { directory },
                Always = new List<string> { "*" },
                Metadata = new Dictionary<string, object>
                {
                    ["directory"] = directory
                }
            };

            await context.AskPermissionCallback(request);
        }
    }
}