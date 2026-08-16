namespace Automaton.Core.ModelStudio;

/// <summary>A single .gguf file on disk that is part of a model entry.</summary>
public sealed class ModelFile
{
    public string Path { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public long Size { get; init; }
}

/// <summary>
/// A discovered local model: one or more split .gguf parts grouped together.
///
/// Mirrors the dict produced by the Python launcher's <c>scan_models</c>, and the WinUI
/// Model Studio's <c>ModelEntry</c>, because all three read the same directory layout and
/// the same <c>config.json</c>.
/// </summary>
public sealed class ModelEntry
{
    public string Provider { get; init; } = "Unknown";
    public string Model { get; init; } = string.Empty;
    public string Quant { get; init; } = string.Empty;
    public string BaseName { get; init; } = string.Empty;
    public string Dir { get; init; } = string.Empty;
    public List<ModelFile> Files { get; init; } = [];
    public long TotalSize { get; init; }

    public int FilesCount => Files.Count;

    public string SizeDisplay => ModelSizeFormatter.HumanSize(TotalSize);

    /// <summary>The first part is the file passed to llama-server behind <c>-m</c>.</summary>
    public string PrimaryPath => Files.Count > 0 ? Files[0].Path : string.Empty;

    /// <summary>
    /// Stable identity used to remember the last selection and to key per-model launch
    /// settings. Matches the Python launcher's <c>_model_key</c>, so a key written by
    /// either tool is understood by the other.
    /// </summary>
    public string Key => $"{Dir}|{BaseName}";

    /// <summary>What the list shows in its one-line summary column.</summary>
    public string Display => string.IsNullOrEmpty(Quant) || Quant == Model
        ? Model
        : $"{Model} · {Quant}";
}

/// <summary>
/// A downloadable GGUF selection from a Hugging Face repo: one quant, possibly split
/// across parts, or a standalone mmproj file.
/// </summary>
public sealed class GgufGroup
{
    public string Label { get; init; } = string.Empty;
    public List<string> Files { get; init; } = [];
    public int Parts { get; init; }
    public long? SizeBytes { get; init; }

    public string SizeDisplay => ModelSizeFormatter.HumanSize2(SizeBytes);
}

/// <summary>
/// Byte-size formatting.
///
/// Two spellings deliberately, because the launcher and the downloader in the Python
/// originals format differently and the numbers are compared against those tools by eye.
/// </summary>
public static class ModelSizeFormatter
{
    /// <summary>One decimal place. Matches the Python launcher's <c>human_size</c>.</summary>
    public static string HumanSize(long numBytes)
    {
        double size = numBytes;
        string[] units = ["B", "KB", "MB", "GB", "TB"];

        foreach (var unit in units)
        {
            if (size < 1024)
            {
                return $"{size:0.0} {unit}";
            }

            size /= 1024;
        }

        return $"{size:0.0} PB";
    }

    /// <summary>Two decimal places, capped at TB. Matches the downloader's <c>_format_size</c>.</summary>
    public static string HumanSize2(long? numBytes)
    {
        if (numBytes is null)
        {
            return "Unknown";
        }

        double size = numBytes.Value;
        string[] units = ["B", "KB", "MB", "GB", "TB"];

        foreach (var unit in units)
        {
            if (size < 1024 || unit == "TB")
            {
                return $"{size:0.00} {unit}";
            }

            size /= 1024;
        }

        return $"{size:0.00} TB";
    }
}
