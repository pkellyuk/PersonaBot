using System.Text.RegularExpressions;
using Automaton.Core.Services;

namespace Automaton.Core.ModelStudio;

/// <summary>
/// Discovers local GGUF models and their companion mmproj files.
///
/// A port of the Python launcher's <c>scan_models</c> / <c>find_mmproj</c>, kept
/// behaviour-identical so a model list here matches the one those tools show. In
/// particular: mmproj files are never listed as models, split parts collapse into one
/// entry, and the provider is the first path segment under the model root.
/// </summary>
public sealed partial class ModelScanner
{
    /// <summary>Matches the split-model suffix "-00001-of-00003".</summary>
    [GeneratedRegex(@"-(\d{5})-of-(\d{5})$", RegexOptions.Compiled)]
    private static partial Regex SplitSuffixRegex();

    public List<ModelEntry> ScanModels(string? rootDir)
    {
        AutomatonDebug.LogInfo($"ModelScanner.ScanModels: Entry - root='{rootDir}'");

        if (string.IsNullOrWhiteSpace(rootDir))
        {
            AutomatonDebug.LogWarning("ModelScanner.ScanModels: Exit - no root supplied");
            return [];
        }

        if (!Directory.Exists(rootDir))
        {
            AutomatonDebug.LogWarning($"ModelScanner.ScanModels: Exit - root does not exist: {rootDir}");
            return [];
        }

        IEnumerable<string> ggufFiles;
        try
        {
            ggufFiles = Directory.EnumerateFiles(rootDir, "*.gguf", SearchOption.AllDirectories);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"ModelScanner.ScanModels: enumeration failed: {ex.GetType().Name}: {ex.Message}");
            return [];
        }

        // Split parts are grouped by (directory, base name), which is what makes a
        // three-part model one row rather than three.
        var groups = new Dictionary<(string Dir, string Base), List<ModelFile>>();

        foreach (var fullPath in ggufFiles)
        {
            var name = Path.GetFileName(fullPath);

            // An mmproj is a companion to a model, not a model. Listing it as one would
            // offer the user something llama-server cannot load with -m.
            if (name.Contains("mmproj", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            long size;
            try
            {
                size = new FileInfo(fullPath).Length;
            }
            catch (IOException)
            {
                // A file being written by an in-flight download. Size zero is better than
                // dropping the model from the list entirely.
                size = 0;
            }

            var dirPath = Path.GetDirectoryName(fullPath) ?? rootDir;
            var baseName = name[..^".gguf".Length];

            var match = SplitSuffixRegex().Match(baseName);
            if (match.Success)
            {
                baseName = baseName[..match.Index];
            }

            var key = (dirPath, baseName);
            if (!groups.TryGetValue(key, out var files))
            {
                files = [];
                groups[key] = files;
            }

            files.Add(new ModelFile { Path = fullPath, Name = name, Size = size });
        }

        var results = new List<ModelEntry>(groups.Count);
        foreach (var (key, files) in groups)
        {
            results.Add(BuildEntry(rootDir, key.Dir, key.Base, files));
        }

        results = results
            .OrderBy(m => m.Model, StringComparer.OrdinalIgnoreCase)
            .ThenBy(m => m.Quant, StringComparer.OrdinalIgnoreCase)
            .ToList();

        AutomatonDebug.LogInfo($"ModelScanner.ScanModels: Exit - {results.Count} model(s)");
        return results;
    }

    private static ModelEntry BuildEntry(string rootDir, string dirPath, string baseName, List<ModelFile> files)
    {
        var ordered = files.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ToList();

        // The quant is the trailing dash-separated token: "Qwen3.8-27B-Q4_K_M" gives model
        // "Qwen3.8-27B" and quant "Q4_K_M". A name with no dash is both.
        string modelName;
        string quant;
        var dash = baseName.LastIndexOf('-');
        if (dash >= 0)
        {
            modelName = baseName[..dash];
            quant = baseName[(dash + 1)..];
        }
        else
        {
            modelName = baseName;
            quant = baseName;
        }

        return new ModelEntry
        {
            Provider = DeriveProvider(rootDir, dirPath),
            Model = modelName,
            Quant = quant,
            BaseName = baseName,
            Dir = dirPath,
            Files = ordered,
            TotalSize = ordered.Sum(f => f.Size)
        };
    }

    /// <summary>The first path segment under the model root, as the Python launcher does it.</summary>
    private static string DeriveProvider(string rootDir, string dirPath)
    {
        string relative;
        try
        {
            relative = Path.GetRelativePath(rootDir, dirPath);
        }
        catch (ArgumentException)
        {
            return "Unknown";
        }

        if (string.IsNullOrEmpty(relative) || relative == ".")
        {
            return "Unknown";
        }

        return relative.Split(Path.DirectorySeparatorChar, 2)[0];
    }

    /// <summary>The first mmproj sitting beside a model, or empty when there is none.</summary>
    public string FindMmproj(string? modelDir)
    {
        AutomatonDebug.Log($"ModelScanner.FindMmproj: Entry - '{modelDir}'");

        if (string.IsNullOrWhiteSpace(modelDir) || !Directory.Exists(modelDir))
        {
            AutomatonDebug.Log("ModelScanner.FindMmproj: Exit - no directory");
            return string.Empty;
        }

        try
        {
            var candidate = Directory
                .EnumerateFiles(modelDir, "*.gguf", SearchOption.TopDirectoryOnly)
                .Where(f => Path.GetFileName(f).Contains("mmproj", StringComparison.OrdinalIgnoreCase))
                .OrderBy(Path.GetFileName, StringComparer.Ordinal)
                .FirstOrDefault() ?? string.Empty;

            AutomatonDebug.Log($"ModelScanner.FindMmproj: Exit - '{candidate}'");
            return candidate;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"ModelScanner.FindMmproj: {ex.GetType().Name}: {ex.Message}");
            return string.Empty;
        }
    }

    /// <summary>
    /// Turns the configured mmproj setting into a usable path: empty means auto-discover,
    /// and a relative path is resolved from the model's own directory rather than from the
    /// working directory, which is what makes a stored bare filename keep working.
    /// </summary>
    public string ResolveMmproj(string? modelDir, string? configuredPath)
    {
        var path = configuredPath?.Trim() ?? string.Empty;

        if (string.IsNullOrEmpty(path))
        {
            return FindMmproj(modelDir);
        }

        if (Path.IsPathRooted(path))
        {
            return path;
        }

        return string.IsNullOrWhiteSpace(modelDir)
            ? path
            : Path.GetFullPath(path, modelDir);
    }
}
