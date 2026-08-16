using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using Automaton.Core.Services;

namespace Automaton.Core.ModelStudio;

/// <summary>
/// Lists and downloads GGUF quantizations from the Hugging Face Hub.
///
/// A port of the Python downloader's repo-id extraction, tree fetch, grouping and
/// download. Anonymous: it reads public repo trees and files, and sends no token, so a
/// gated repo fails with an HTTP error rather than appearing empty.
/// </summary>
public sealed partial class HuggingFaceModelClient
{
    /// <summary>One megabyte. Large enough that progress updates are not per-packet.</summary>
    private const int DownloadBufferBytes = 1024 * 1024;

    private static readonly HttpClient Http = CreateClient();

    [GeneratedRegex(@"huggingface\.co/([^/]+/[^/]+)", RegexOptions.Compiled)]
    private static partial Regex RepoFromUrlRegex();

    [GeneratedRegex(@"-(\d{5})-of-(\d{5})$", RegexOptions.Compiled)]
    private static partial Regex SplitSuffixRegex();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient
        {
            // A large quant over a slow link takes far longer than the 100-second default,
            // and the per-read cancellation token is what actually bounds a download.
            Timeout = Timeout.InfiniteTimeSpan
        };

        client.DefaultRequestHeaders.UserAgent.ParseAdd("Automaton-ModelStudio/1.0");
        return client;
    }

    /// <summary>
    /// Accepts a bare "org/name" or any Hugging Face URL containing one. Returns empty
    /// when the text is neither, so the caller can say so rather than requesting nonsense.
    /// </summary>
    public static string ExtractRepoId(string? urlOrId)
    {
        if (string.IsNullOrWhiteSpace(urlOrId))
        {
            return string.Empty;
        }

        var text = urlOrId.Trim();

        var match = RepoFromUrlRegex().Match(text);
        if (match.Success)
        {
            return match.Groups[1].Value;
        }

        // "org/name" typed directly. A space means it is prose, not an id.
        if (text.Contains('/') && !text.Contains(' '))
        {
            return text;
        }

        return string.Empty;
    }

    /// <summary>Lists the repo's GGUF files, grouped into one selection per quant.</summary>
    public async Task<List<GgufGroup>> FetchGroupsAsync(string repoId, CancellationToken cancellationToken = default)
    {
        AutomatonDebug.LogInfo($"HuggingFaceModelClient.FetchGroupsAsync: Entry - repo='{repoId}'");

        if (string.IsNullOrWhiteSpace(repoId))
        {
            AutomatonDebug.LogError("HuggingFaceModelClient.FetchGroupsAsync: repoId is null or empty");
            throw new ArgumentException("A repository id is required.", nameof(repoId));
        }

        var url = $"https://huggingface.co/api/models/{repoId}/tree/main?recursive=1";
        var json = await Http.GetStringAsync(url, cancellationToken).ConfigureAwait(false);

        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            AutomatonDebug.LogWarning("HuggingFaceModelClient.FetchGroupsAsync: Exit - unexpected tree response");
            return [];
        }

        var sizes = new Dictionary<string, long?>();
        var ggufFiles = new List<string>();

        foreach (var item in document.RootElement.EnumerateArray())
        {
            if (!item.TryGetProperty("type", out var typeElement) || typeElement.GetString() != "file")
            {
                continue;
            }

            if (!item.TryGetProperty("path", out var pathElement))
            {
                continue;
            }

            var path = pathElement.GetString();
            if (string.IsNullOrEmpty(path))
            {
                continue;
            }

            sizes[path] = ReadSize(item);

            if (path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
            {
                ggufFiles.Add(path);
            }
        }

        ggufFiles.Sort(StringComparer.Ordinal);
        var groups = GroupGgufFiles(ggufFiles, sizes);

        AutomatonDebug.LogInfo($"HuggingFaceModelClient.FetchGroupsAsync: Exit - {groups.Count} group(s)");
        return groups;
    }

    /// <summary>
    /// A GGUF is an LFS object, so its real size is usually under "lfs", with the plain
    /// "size" reporting the pointer file. Either may be missing.
    /// </summary>
    private static long? ReadSize(JsonElement item)
    {
        if (item.TryGetProperty("size", out var sizeElement) && sizeElement.ValueKind == JsonValueKind.Number)
        {
            return sizeElement.GetInt64();
        }

        if (item.TryGetProperty("lfs", out var lfsElement) &&
            lfsElement.ValueKind == JsonValueKind.Object &&
            lfsElement.TryGetProperty("size", out var lfsSize) &&
            lfsSize.ValueKind == JsonValueKind.Number)
        {
            return lfsSize.GetInt64();
        }

        return null;
    }

    /// <summary>
    /// Collapses split parts into one selection and lists mmproj files separately, because
    /// an mmproj is downloaded alongside a quant rather than instead of one.
    /// </summary>
    public static List<GgufGroup> GroupGgufFiles(List<string> ggufFiles, Dictionary<string, long?> sizes)
    {
        if (ggufFiles == null || sizes == null)
        {
            AutomatonDebug.LogError("HuggingFaceModelClient.GroupGgufFiles: null input");
            return [];
        }

        var groups = new Dictionary<string, List<string>>();
        var extras = new List<GgufGroup>();

        foreach (var name in ggufFiles)
        {
            if (name.Contains("mmproj", StringComparison.OrdinalIgnoreCase))
            {
                extras.Add(new GgufGroup
                {
                    Label = Path.GetFileName(name),
                    Files = [name],
                    Parts = 1,
                    SizeBytes = sizes.TryGetValue(name, out var mmprojSize) ? mmprojSize : null
                });

                continue;
            }

            var baseName = name.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)
                ? name[..^".gguf".Length]
                : name;

            var match = SplitSuffixRegex().Match(baseName);
            if (match.Success)
            {
                baseName = baseName[..match.Index];
            }

            if (!groups.TryGetValue(baseName, out var list))
            {
                list = [];
                groups[baseName] = list;
            }

            list.Add(name);
        }

        var result = new List<GgufGroup>(groups.Count);
        foreach (var (baseName, files) in groups)
        {
            var ordered = files.OrderBy(f => f, StringComparer.Ordinal).ToList();

            var quant = baseName.Contains('-')
                ? baseName[(baseName.LastIndexOf('-') + 1)..]
                : baseName;

            long total = 0;
            var anyKnown = false;
            foreach (var file in ordered)
            {
                if (sizes.TryGetValue(file, out var size) && size.HasValue)
                {
                    total += size.Value;
                    anyKnown = true;
                }
            }

            var suffix = ordered.Count > 1 ? $" ({ordered.Count} files)" : string.Empty;

            result.Add(new GgufGroup
            {
                Label = $"{quant}{suffix}",
                Files = ordered,
                Parts = ordered.Count,
                SizeBytes = anyKnown ? total : null
            });
        }

        result = result.OrderBy(g => g.Label, StringComparer.Ordinal).ToList();
        result.AddRange(extras.OrderBy(e => e.Label, StringComparer.Ordinal));
        return result;
    }

    /// <summary>
    /// Streams the group's files into <c>&lt;downloadRoot&gt;\&lt;org&gt;_&lt;name&gt;</c>,
    /// which is the layout the model scanner expects, so a download landing under the model
    /// root shows up as a launchable model.
    /// </summary>
    public async Task<string> DownloadAsync(
        string repoId,
        GgufGroup group,
        string downloadRoot,
        IProgress<int>? progress,
        Action<string>? log,
        CancellationToken cancellationToken = default)
    {
        AutomatonDebug.LogInfo($"HuggingFaceModelClient.DownloadAsync: Entry - repo='{repoId}', group='{group?.Label}'");

        if (string.IsNullOrWhiteSpace(repoId))
        {
            AutomatonDebug.LogError("HuggingFaceModelClient.DownloadAsync: repoId is null or empty");
            throw new ArgumentException("A repository id is required.", nameof(repoId));
        }

        if (group == null)
        {
            AutomatonDebug.LogError("HuggingFaceModelClient.DownloadAsync: group is null");
            throw new ArgumentNullException(nameof(group));
        }

        if (string.IsNullOrWhiteSpace(downloadRoot))
        {
            AutomatonDebug.LogError("HuggingFaceModelClient.DownloadAsync: downloadRoot is null or empty");
            throw new ArgumentException("A download folder is required.", nameof(downloadRoot));
        }

        var targetDir = Path.Combine(downloadRoot, repoId.Replace("/", "_"));
        Directory.CreateDirectory(targetDir);

        var totalKnown = group.SizeBytes ?? 0;
        long downloaded = 0;
        var buffer = new byte[DownloadBufferBytes];

        for (var index = 0; index < group.Files.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var filename = group.Files[index];
            var fileUrl = $"https://huggingface.co/{repoId}/resolve/main/{filename}";
            var targetPath = Path.Combine(targetDir, Path.GetFileName(filename));

            log?.Invoke($"  [{index + 1}/{group.Files.Count}] {Path.GetFileName(filename)}");

            using var response = await Http
                .GetAsync(fileUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            response.EnsureSuccessStatusCode();

            // The tree gave no size for this file, so the response header is the only
            // total available and progress would otherwise never move.
            if (totalKnown == 0 && response.Content.Headers.ContentLength.HasValue)
            {
                totalKnown = response.Content.Headers.ContentLength.Value;
            }

            using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var output = File.Create(targetPath);

            int read;
            while ((read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                downloaded += read;

                if (totalKnown > 0)
                {
                    progress?.Report((int)Math.Min(downloaded * 100 / totalKnown, 100));
                }
            }
        }

        progress?.Report(100);

        AutomatonDebug.LogInfo($"HuggingFaceModelClient.DownloadAsync: Exit - {targetDir}");
        return targetDir;
    }
}
