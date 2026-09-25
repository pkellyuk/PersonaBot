using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Automaton.Core.Services;

namespace Automaton.Core.Music;

/// <summary>What was asked for and what came back, saved beside each song as <c>&lt;song&gt;.json</c>.</summary>
public sealed class MusicSongInfo
{
    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("prompt")]
    public string Prompt { get; set; } = string.Empty;

    [JsonPropertyName("lyrics")]
    public string Lyrics { get; set; } = string.Empty;

    [JsonPropertyName("durationSeconds")]
    public double? DurationSeconds { get; set; }

    [JsonPropertyName("bpm")]
    public int? Bpm { get; set; }

    [JsonPropertyName("key")]
    public string Key { get; set; } = string.Empty;

    [JsonPropertyName("timeSignature")]
    public string TimeSignature { get; set; } = string.Empty;

    [JsonPropertyName("genres")]
    public string Genres { get; set; } = string.Empty;

    [JsonPropertyName("vocalLanguage")]
    public string VocalLanguage { get; set; } = string.Empty;

    [JsonPropertyName("seed")]
    public long? Seed { get; set; }

    [JsonPropertyName("model")]
    public string Model { get; set; } = string.Empty;

    [JsonPropertyName("thinking")]
    public bool Thinking { get; set; }

    /// <summary>The chat that made it; empty when it was made on the Music page.</summary>
    [JsonPropertyName("sourceChat")]
    public string SourceChat { get; set; } = string.Empty;

    /// <summary>1-based when a request made several variations; 0 for a single song.</summary>
    [JsonPropertyName("variation")]
    public int Variation { get; set; }

    [JsonPropertyName("createdAt")]
    public DateTimeOffset CreatedAt { get; set; }

    [JsonIgnore]
    public bool IsInstrumental => MusicRequest.IsInstrumentalLyrics(Lyrics);
}

/// <summary>One song on disk.</summary>
public sealed class MusicSong
{
    public string FilePath { get; init; } = string.Empty;
    public MusicSongInfo Info { get; init; } = new();

    /// <summary>False for an mp3 dropped into the folder without a sidecar.</summary>
    public bool HasSidecar { get; init; }

    public string FileName => Path.GetFileName(FilePath);
    public string SidecarPath => MusicLibrary.SidecarPathFor(FilePath);

    public string DisplayTitle => !string.IsNullOrWhiteSpace(Info.Title)
        ? Info.Title
        : Path.GetFileNameWithoutExtension(FilePath);
}

/// <summary>
/// The music output folder: song files and their sidecars. Songs made by chats and by the Music
/// page land in the same place, so both see all of them.
/// </summary>
public sealed class MusicLibrary
{
    private static readonly string[] AudioExtensions = [".mp3", ".wav", ".flac", ".ogg", ".opus", ".m4a", ".aac"];

    private static readonly JsonSerializerOptions SidecarJson = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public MusicLibrary(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder))
        {
            throw new ArgumentException("A music folder is required.", nameof(folder));
        }

        Folder = folder;
    }

    public string Folder { get; }

    public static string SidecarPathFor(string songPath) => Path.ChangeExtension(songPath, ".json");

    public static bool IsAudioFile(string path) =>
        AudioExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    /// <summary>Every song in the folder, newest first. A missing folder is an empty library.</summary>
    public IReadOnlyList<MusicSong> List()
    {
        AutomatonDebug.Log($"MusicLibrary.List: Entry - {Folder}");
        if (!Directory.Exists(Folder))
        {
            AutomatonDebug.Log("MusicLibrary.List: Exit - folder does not exist yet");
            return [];
        }

        var songs = new List<MusicSong>();
        foreach (var path in Directory.EnumerateFiles(Folder))
        {
            if (!IsAudioFile(path))
            {
                continue;
            }

            songs.Add(Load(path));
        }

        var ordered = songs
            .OrderByDescending(s => s.Info.CreatedAt)
            .ThenBy(s => s.FileName, StringComparer.OrdinalIgnoreCase)
            .ToList();
        AutomatonDebug.Log($"MusicLibrary.List: Exit - {ordered.Count} song(s), {ordered.Count(s => !s.HasSidecar)} without a sidecar");
        return ordered;
    }

    /// <summary>Reads one song and its sidecar; a missing or broken sidecar falls back to the file itself.</summary>
    public static MusicSong Load(string songPath)
    {
        if (string.IsNullOrWhiteSpace(songPath))
        {
            throw new ArgumentException("A song path is required.", nameof(songPath));
        }

        var sidecar = SidecarPathFor(songPath);
        if (File.Exists(sidecar))
        {
            try
            {
                var info = JsonSerializer.Deserialize<MusicSongInfo>(File.ReadAllText(sidecar), SidecarJson);
                if (info != null)
                {
                    if (info.CreatedAt == default)
                    {
                        info.CreatedAt = FileTime(songPath);
                    }

                    return new MusicSong { FilePath = songPath, Info = info, HasSidecar = true };
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                AutomatonDebug.LogWarning($"MusicLibrary.Load: sidecar {sidecar} unreadable ({ex.Message}); using the file alone");
            }
        }

        return new MusicSong
        {
            FilePath = songPath,
            Info = new MusicSongInfo
            {
                Title = Path.GetFileNameWithoutExtension(songPath),
                CreatedAt = FileTime(songPath)
            },
            HasSidecar = false
        };
    }

    public static void WriteSidecar(string songPath, MusicSongInfo info)
    {
        if (string.IsNullOrWhiteSpace(songPath))
        {
            throw new ArgumentException("A song path is required.", nameof(songPath));
        }

        if (info == null)
        {
            throw new ArgumentNullException(nameof(info));
        }

        var sidecar = SidecarPathFor(songPath);
        var temp = sidecar + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(info, SidecarJson));
        File.Move(temp, sidecar, overwrite: true);
        AutomatonDebug.Log($"MusicLibrary.WriteSidecar: wrote {sidecar}");
    }

    /// <summary>Deletes a song and its sidecar. Only files inside this library's folder are touched.</summary>
    public bool Delete(string songPath)
    {
        AutomatonDebug.Log($"MusicLibrary.Delete: Entry - {songPath}");
        if (string.IsNullOrWhiteSpace(songPath))
        {
            AutomatonDebug.Log("MusicLibrary.Delete: Exit - no path");
            return false;
        }

        if (!IsInFolder(songPath))
        {
            AutomatonDebug.LogWarning($"MusicLibrary.Delete: Exit - refused, {songPath} is outside {Folder}");
            return false;
        }

        var deleted = false;
        if (File.Exists(songPath))
        {
            File.Delete(songPath);
            deleted = true;
        }

        var sidecar = SidecarPathFor(songPath);
        if (File.Exists(sidecar))
        {
            File.Delete(sidecar);
        }

        AutomatonDebug.Log($"MusicLibrary.Delete: Exit - deleted={deleted}");
        return deleted;
    }

    /// <summary>The song called <paramref name="fileName"/> in this folder, or null. Rejects anything that is not a bare file name.</summary>
    public string? FindByName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return null;
        }

        if (fileName.Contains('/') || fileName.Contains('\\') || fileName.Contains("..", StringComparison.Ordinal) ||
            fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            AutomatonDebug.LogWarning($"MusicLibrary.FindByName: refused '{fileName}' - not a bare file name");
            return null;
        }

        if (!IsAudioFile(fileName))
        {
            return null;
        }

        var path = Path.Combine(Folder, fileName);
        return File.Exists(path) ? path : null;
    }

    /// <summary>
    /// Finds the song a person or a model means (MUSIC.md §4a): "latest", a number from
    /// <paramref name="songs"/> (1 = newest, as listed), an exact file name, or words from the title
    /// or style. Null with <paramref name="candidates"/> filled when the words match several.
    /// </summary>
    public static MusicSong? Resolve(string? reference, IReadOnlyList<MusicSong> songs, out IReadOnlyList<MusicSong> candidates)
    {
        candidates = [];
        if (songs == null || songs.Count == 0 || string.IsNullOrWhiteSpace(reference))
        {
            return null;
        }

        var text = reference.Trim().TrimStart('#');
        if (text.Equals("latest", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("newest", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("last", StringComparison.OrdinalIgnoreCase))
        {
            return songs[0];
        }

        if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
        {
            return number >= 1 && number <= songs.Count ? songs[number - 1] : null;
        }

        var byName = songs.FirstOrDefault(s =>
            string.Equals(s.FileName, text, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Path.GetFileNameWithoutExtension(s.FilePath), text, StringComparison.OrdinalIgnoreCase));
        if (byName != null)
        {
            return byName;
        }

        var byTitle = songs.Where(s => string.Equals(s.DisplayTitle, text, StringComparison.OrdinalIgnoreCase)).ToList();
        if (byTitle.Count >= 1)
        {
            // Several takes share a title; the newest is the one meant.
            return byTitle[0];
        }

        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var matches = songs.Where(s => words.All(w =>
            s.DisplayTitle.Contains(w, StringComparison.OrdinalIgnoreCase) ||
            s.Info.Prompt.Contains(w, StringComparison.OrdinalIgnoreCase) ||
            s.FileName.Contains(w, StringComparison.OrdinalIgnoreCase))).ToList();
        if (matches.Count == 1)
        {
            return matches[0];
        }

        candidates = matches;
        return null;
    }

    /// <summary>Songs whose title, style, lyrics or file name contain every word of <paramref name="query"/>.</summary>
    public static IReadOnlyList<MusicSong> Search(IReadOnlyList<MusicSong> songs, string? query)
    {
        if (songs == null)
        {
            return [];
        }

        if (string.IsNullOrWhiteSpace(query))
        {
            return songs;
        }

        var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return songs.Where(s => words.All(w =>
            s.DisplayTitle.Contains(w, StringComparison.OrdinalIgnoreCase) ||
            s.Info.Prompt.Contains(w, StringComparison.OrdinalIgnoreCase) ||
            s.Info.Lyrics.Contains(w, StringComparison.OrdinalIgnoreCase) ||
            s.FileName.Contains(w, StringComparison.OrdinalIgnoreCase))).ToList();
    }

    public bool IsInFolder(string path)
    {
        try
        {
            var folder = Path.GetFullPath(Folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return Path.GetFullPath(path).StartsWith(folder, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>
    /// "20260925-181502-night-shift" - sortable, readable, and unique within the folder. Variations
    /// of one request add "-v2", "-v3"... through <paramref name="variation"/>; a name already taken
    /// gets "-2", "-3"...
    /// </summary>
    public string NewSongPath(string titleOrPrompt, DateTimeOffset when, int variation, string extension = ".flac")
    {
        var stem = $"{when.ToLocalTime().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}-{Slug(titleOrPrompt)}";
        if (variation > 1)
        {
            stem += $"-v{variation}";
        }

        for (var attempt = 1; attempt <= 99; attempt++)
        {
            var candidate = Path.Combine(Folder, (attempt == 1 ? stem : $"{stem}-{attempt}") + extension);
            if (!File.Exists(candidate) && !File.Exists(SidecarPathFor(candidate)))
            {
                return candidate;
            }
        }

        return Path.Combine(Folder, $"{stem}-{Guid.NewGuid():N}{extension}");
    }

    /// <summary>Lower-case words joined by hyphens, at most 40 characters; "song" when nothing usable is left.</summary>
    public static string Slug(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "song";
        }

        var builder = new StringBuilder();
        var pendingHyphen = false;
        foreach (var c in text.Normalize(NormalizationForm.FormKD))
        {
            if (char.IsAsciiLetterOrDigit(c))
            {
                if (pendingHyphen && builder.Length > 0)
                {
                    builder.Append('-');
                }

                builder.Append(char.ToLowerInvariant(c));
                pendingHyphen = false;
                if (builder.Length >= 40)
                {
                    break;
                }
            }
            else if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
            {
                pendingHyphen = true;
            }
        }

        var slug = builder.ToString().Trim('-');
        return slug.Length == 0 ? "song" : slug;
    }

    private static DateTimeOffset FileTime(string path)
    {
        try
        {
            return new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return DateTimeOffset.MinValue;
        }
    }
}

/// <summary>
/// The <c>song: &lt;path&gt;</c> lines at the end of generate_music's output. The one place that writes
/// and reads them, so the desktop and web players find the songs in a live result, a reopened chat,
/// or a chat that ran in another process.
/// </summary>
public static class MusicToolOutput
{
    public const string ToolId = "generate_music";
    public const string ControlToolId = "music_control";
    public const string SongLinePrefix = "song: ";

    /// <summary>
    /// music_control's play/stop request, carried in its result's metadata to the desktop, which
    /// owns the speakers: the tool itself may run in a headless chat host.
    /// </summary>
    public const string PlaybackKey = "musicPlayback";
    public const string PlaybackPathKey = "musicPlaybackPath";
    public const string PlaybackIdKey = "musicPlaybackId";
    public const string PlaybackPlay = "play";
    public const string PlaybackStop = "stop";

    /// <summary>The tools whose results can name songs to show as players.</summary>
    public static bool IsMusicTool(string? toolName) =>
        string.Equals(toolName, ToolId, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(toolName, ControlToolId, StringComparison.OrdinalIgnoreCase);

    /// <summary>Both music tools are offered only while Music is turned on.</summary>
    public static bool IsGatedTool(string? toolId) => IsMusicTool(toolId);

    /// <summary>Reads a play/stop request from a tool result's metadata, which may have crossed the wire as JSON.</summary>
    public static bool TryReadPlayback(IReadOnlyDictionary<string, object>? metadata, out string action, out string path, out string requestId)
    {
        action = ReadMetadata(metadata, PlaybackKey);
        path = ReadMetadata(metadata, PlaybackPathKey);
        requestId = ReadMetadata(metadata, PlaybackIdKey);
        return action is PlaybackPlay or PlaybackStop && requestId.Length > 0;
    }

    private static string ReadMetadata(IReadOnlyDictionary<string, object>? metadata, string key)
    {
        if (metadata == null || !metadata.TryGetValue(key, out var value) || value == null)
        {
            return string.Empty;
        }

        return value is JsonElement element
            ? (element.ValueKind == JsonValueKind.String ? element.GetString() ?? string.Empty : element.ToString())
            : value.ToString() ?? string.Empty;
    }

    public static string SongLine(string path) => SongLinePrefix + path;

    /// <summary>Every song path named in <paramref name="output"/>, in order, without duplicates.</summary>
    public static IReadOnlyList<string> ReadSongPaths(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return [];
        }

        var paths = new List<string>();
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith(SongLinePrefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var path = line[SongLinePrefix.Length..].Trim();
            if (path.Length > 0 && !paths.Contains(path, StringComparer.OrdinalIgnoreCase))
            {
                paths.Add(path);
            }
        }

        return paths;
    }
}
