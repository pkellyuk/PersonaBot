using System.Globalization;
using System.Text;
using Automaton.Core.Abstracts;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Music;
using Automaton.Core.Services;
using Automaton.Tools.Models;

namespace Automaton.Tools.Tools;

/// <summary>
/// Everything about music except making a song (MUSIC.md §4a): the ACE-Step server's status, start
/// and stop, the song library, playback, deleting, and a few settings. Works from a headless chat
/// host as well as the desktop: the server is found through its state file, and play/stop go to
/// the desktop - which owns the speakers - as metadata on the result.
/// </summary>
public class MusicControlTool : BaseTool<MusicControlToolParameters>
{
    public const int DefaultListLimit = 10;
    public const int MaxListLimit = 50;

    private static readonly string[] Actions =
    [
        "status", "start_server", "stop_server", "list_songs", "play", "stop_playback", "delete_song", "configure"
    ];

    private readonly IConfigService _configService;
    private readonly MusicServerLauncher _launcher;

    public MusicControlTool(IConfigService configService)
        : this(configService, new MusicServerLauncher())
    {
    }

    public MusicControlTool(IConfigService configService, MusicServerLauncher launcher)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _launcher = launcher ?? throw new ArgumentNullException(nameof(launcher));

        Parameters = CreateSchema(
            new Dictionary<string, JsonSchemaProperty>
            {
                ["action"] = Property("string",
                    "status: is the music server up, and the settings. start_server / stop_server: start or stop the local music server (starting takes about half a minute). " +
                    "list_songs: the song library, newest first, numbered. play / stop_playback: play a song on this PC's speakers, or stop. " +
                    "delete_song: delete a song file (asks the user). configure: change audioFormat, gpu, autoStart, loadModelsAtStart or thinking.",
                    Actions.ToList()),
                ["song"] = Property("string", "For play and delete_song: \"latest\", a number from list_songs (1 = newest), the file name, or words from the title."),
                ["query"] = Property("string", "For list_songs: words to look for in titles, styles and lyrics."),
                ["limit"] = Property("integer", $"For list_songs: how many to show, default {DefaultListLimit}, at most {MaxListLimit}."),
                ["audioFormat"] = Property("string", "For configure: flac (works as installed), mp3 (needs an ffmpeg with MP3 support) or wav.", MusicConfig.AudioFormats.ToList()),
                ["gpu"] = Property("string", "For configure: the CUDA device(s) the server uses, e.g. \"1\"; empty for all. Takes effect at the next server start."),
                ["autoStart"] = Property("boolean", "For configure: start the music server when Automaton opens."),
                ["loadModelsAtStart"] = Property("boolean", "For configure: load the models when the server starts (true) or with the first song (false, keeps graphics memory free)."),
                ["thinking"] = Property("boolean", "For configure: let the music model's language model plan each song (better songs, a little slower).")
            },
            new List<string> { "action" });
    }

    public override string Id => MusicToolOutput.ControlToolId;

    public override string Description =>
        "Runs the local music setup: checks or starts/stops the music server, lists and searches the songs made so far, plays or stops a song on this PC's speakers, deletes a song, and changes music settings. Use generate_music to make a new song, or with mode cover or remix to remake one of these in a new style.";

    public override JsonSchema Parameters { get; }

    protected override async Task<ToolResult> ExecuteInternalAsync(MusicControlToolParameters parameters, ToolContext context)
    {
        if (parameters == null)
        {
            throw new ArgumentNullException(nameof(parameters));
        }

        if (context == null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        var action = (parameters.Action ?? string.Empty).Trim().ToLowerInvariant();
        AutomatonDebug.Log($"MusicControlTool.ExecuteInternalAsync: Entry - action={action}, song='{parameters.Song}', query='{parameters.Query}', session={context.SessionId}");

        var config = _configService.LoadOrCreateConfig().Music ?? new MusicConfig();
        if (!config.Enabled)
        {
            AutomatonDebug.Log("MusicControlTool.ExecuteInternalAsync: Exit - Music is turned off");
            throw new InvalidOperationException("Music is turned off. The user can turn it on with \"Offer to chats\" on the Music page.");
        }

        var result = action switch
        {
            "status" => await StatusAsync(config, context.CancellationToken).ConfigureAwait(false),
            "start_server" => await StartServerAsync(config, context).ConfigureAwait(false),
            "stop_server" => await StopServerAsync(config, context.CancellationToken).ConfigureAwait(false),
            "list_songs" => ListSongs(config, parameters),
            "play" => Play(config, parameters),
            "stop_playback" => StopPlayback(),
            "delete_song" => await DeleteSongAsync(config, parameters, context).ConfigureAwait(false),
            "configure" => Configure(parameters),
            _ => throw new ArgumentException($"Unknown action '{parameters.Action}'. Use one of: {string.Join(", ", Actions)}.")
        };

        AutomatonDebug.Log($"MusicControlTool.ExecuteInternalAsync: Exit - {action}: {result.Title}");
        return result;
    }

    // ------------------------------------------------------------------ server

    private async Task<ToolResult> StatusAsync(MusicConfig config, CancellationToken cancellationToken)
    {
        var health = await CheckHealthAsync(config, cancellationToken).ConfigureAwait(false);
        var ours = _launcher.ReadLiveState();
        var library = new MusicLibrary(config.ResolveOutputFolder());
        var count = library.List().Count;

        var builder = new StringBuilder();
        builder.AppendLine(DescribeServer(config, health, ours));
        builder.AppendLine($"Songs: {count} in {library.Folder}.");
        builder.AppendLine($"Settings: format {config.ResolveAudioFormat()}, GPU {(string.IsNullOrWhiteSpace(config.Gpu) ? "all" : config.Gpu)}, " +
                           $"auto start {OnOff(config.AutoStart)}, load models at start {OnOff(config.LoadModelsAtStart)}, LM planning {OnOff(config.Thinking)}.");
        if (health == null)
        {
            _ = MusicServerLauncher.Plan(config, out var problem);
            builder.AppendLine(problem.Length > 0
                ? $"It cannot be started from here yet: {problem}"
                : "Start it with action start_server.");
        }

        return new ToolResult
        {
            Title = health == null ? "Music server not running" : "Music server running",
            Output = builder.ToString().TrimEnd(),
            Metadata = new Dictionary<string, object>
            {
                ["running"] = health != null,
                ["modelsLoaded"] = health?.ModelsInitialized ?? false,
                ["startedByAutomaton"] = ours != null,
                ["songs"] = count
            }
        };
    }

    private async Task<ToolResult> StartServerAsync(MusicConfig config, ToolContext context)
    {
        var start = _launcher.Start(config, "chat", MusicServerLauncher.ShouldTieToThisProcess());
        if (start.Outcome == MusicServerStartOutcome.NotConfigured)
        {
            throw new InvalidOperationException($"The music server cannot be started: {start.Message}");
        }

        context.ProgressCallback?.Invoke(start.Outcome == MusicServerStartOutcome.Started
            ? "Starting the music server…"
            : "The music server is already running; checking it…");

        var health = await _launcher.WaitUntilReadyAsync(config, context.CancellationToken).ConfigureAwait(false);
        if (health == null)
        {
            var tail = LastLines(_launcher.ReadLogTail(4000), 12);
            throw new InvalidOperationException($"The music server stopped before it answered. The end of its log:\n{tail}");
        }

        return new ToolResult
        {
            Title = "Music server ready",
            Output = start.Outcome == MusicServerStartOutcome.Started
                ? $"The music server is up at {config.ResolveServerUri()}. {(health.ModelsInitialized ? "Its models are loaded." : "Its models load with the first song, which then takes a minute or two longer.")}"
                : $"{start.Message} {(health.ModelsInitialized ? "Its models are loaded." : "Its models load with the first song.")}",
            Metadata = new Dictionary<string, object>
            {
                ["started"] = start.Outcome == MusicServerStartOutcome.Started,
                ["modelsLoaded"] = health.ModelsInitialized
            }
        };
    }

    private async Task<ToolResult> StopServerAsync(MusicConfig config, CancellationToken cancellationToken)
    {
        if (_launcher.Stop())
        {
            return new ToolResult { Title = "Music server stopped", Output = "Stopped the music server. Its graphics memory is free again." };
        }

        var health = await CheckHealthAsync(config, cancellationToken).ConfigureAwait(false);
        return new ToolResult
        {
            Title = health == null ? "Music server not running" : "Music server not stopped",
            Output = health == null
                ? "The music server is not running."
                : "A music server is running, but Automaton did not start it, so it will not stop it. The user can close it where it was started."
        };
    }

    private static async Task<MusicServerHealth?> CheckHealthAsync(MusicConfig config, CancellationToken cancellationToken)
    {
        using var client = new AceStepClient(config.ResolveServerUri(), config.ApiKey);
        return await client.GetHealthAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static string DescribeServer(MusicConfig config, MusicServerHealth? health, DetachedServerState? ours)
    {
        if (health == null)
        {
            return $"The music server is not running (expected at {config.ResolveServerUri()}).";
        }

        var who = ours == null
            ? "started outside Automaton"
            : $"started by the {ours.StartedBy} at {ours.StartedAtUtc.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture)}";
        return health.ModelsInitialized
            ? $"The music server is running at {config.ResolveServerUri()} ({who}), with {health.LoadedModel} loaded."
            : $"The music server is running at {config.ResolveServerUri()} ({who}); its models load with the first song.";
    }

    // ------------------------------------------------------------------ library

    private static ToolResult ListSongs(MusicConfig config, MusicControlToolParameters parameters)
    {
        var library = new MusicLibrary(config.ResolveOutputFolder());
        var all = library.List();
        var matches = MusicLibrary.Search(all, parameters.Query);
        var limit = Math.Clamp(parameters.Limit ?? DefaultListLimit, 1, MaxListLimit);

        var builder = new StringBuilder();
        if (all.Count == 0)
        {
            builder.Append($"No songs yet. They are saved in {library.Folder}.");
        }
        else if (matches.Count == 0)
        {
            builder.Append($"No song matches \"{parameters.Query}\" ({all.Count} in the library).");
        }
        else
        {
            builder.AppendLine(string.IsNullOrWhiteSpace(parameters.Query)
                ? $"{all.Count} song(s), newest first. The numbers work with play and delete_song."
                : $"{matches.Count} of {all.Count} song(s) match \"{parameters.Query}\". The numbers are their place in the whole library, for play and delete_song.");
            foreach (var song in matches.Take(limit))
            {
                var number = IndexOf(all, song) + 1;
                builder.AppendLine($"{number}. {DescribeSong(song)}");
            }

            if (matches.Count > limit)
            {
                builder.AppendLine($"…and {matches.Count - limit} more (raise limit to see them).");
            }
        }

        return new ToolResult
        {
            Title = $"{matches.Count} song(s)",
            Output = builder.ToString().TrimEnd(),
            Metadata = new Dictionary<string, object> { ["total"] = all.Count, ["matches"] = matches.Count }
        };
    }

    private static ToolResult Play(MusicConfig config, MusicControlToolParameters parameters)
    {
        var song = ResolveSong(config, parameters.Song, out var all);
        var output = new StringBuilder()
            .AppendLine($"Playing {DescribeSong(song)} on this PC.")
            .Append(MusicToolOutput.SongLine(song.FilePath))
            .ToString();

        return new ToolResult
        {
            Title = $"Playing {song.DisplayTitle}",
            Output = output,
            Metadata = new Dictionary<string, object>
            {
                [MusicToolOutput.PlaybackKey] = MusicToolOutput.PlaybackPlay,
                [MusicToolOutput.PlaybackPathKey] = song.FilePath,
                [MusicToolOutput.PlaybackIdKey] = Guid.NewGuid().ToString("N"),
                ["number"] = IndexOf(all, song) + 1
            }
        };
    }

    private static ToolResult StopPlayback() => new()
    {
        Title = "Stopped playback",
        Output = "Stopped whatever song was playing.",
        Metadata = new Dictionary<string, object>
        {
            [MusicToolOutput.PlaybackKey] = MusicToolOutput.PlaybackStop,
            [MusicToolOutput.PlaybackIdKey] = Guid.NewGuid().ToString("N")
        }
    };

    private static async Task<ToolResult> DeleteSongAsync(MusicConfig config, MusicControlToolParameters parameters, ToolContext context)
    {
        var song = ResolveSong(config, parameters.Song, out _);
        var library = new MusicLibrary(config.ResolveOutputFolder());

        if (context.AskPermissionCallback != null)
        {
            await context.AskPermissionCallback(new PermissionRequest
            {
                Permission = "music_delete",
                Patterns = new List<string> { song.FilePath },
                Always = new List<string> { Path.Combine(library.Folder, "*") },
                Metadata = new Dictionary<string, object>
                {
                    ["title"] = song.DisplayTitle,
                    ["path"] = song.FilePath
                }
            }).ConfigureAwait(false);
        }

        try
        {
            if (!library.Delete(song.FilePath))
            {
                throw new InvalidOperationException($"{song.FileName} was not deleted: it is outside the music folder, or already gone.");
            }
        }
        catch (IOException ex)
        {
            AutomatonDebug.LogWarning($"MusicControlTool.DeleteSongAsync: {song.FilePath} is in use - {ex.Message}");
            throw new InvalidOperationException($"\"{song.DisplayTitle}\" could not be deleted because it is open - probably playing. Stop playback (action stop_playback) and try again.");
        }

        return new ToolResult
        {
            Title = $"Deleted {song.DisplayTitle}",
            Output = $"Deleted \"{song.DisplayTitle}\" ({song.FileName}) and its details file."
        };
    }

    /// <summary>The song meant, or an error that lists the choices so the model can ask or pick.</summary>
    private static MusicSong ResolveSong(MusicConfig config, string? reference, out IReadOnlyList<MusicSong> all)
    {
        var library = new MusicLibrary(config.ResolveOutputFolder());
        all = library.List();
        if (all.Count == 0)
        {
            throw new InvalidOperationException("There are no songs yet. Make one with generate_music.");
        }

        if (string.IsNullOrWhiteSpace(reference))
        {
            throw new ArgumentException("Say which song: \"latest\", a number from list_songs, a file name, or words from its title.");
        }

        var song = MusicLibrary.Resolve(reference, all, out var candidates);
        if (song != null)
        {
            return song;
        }

        // An out parameter cannot be used inside a lambda; this copy can.
        var listed = all;
        if (candidates.Count > 1)
        {
            var choices = string.Join("\n", candidates.Take(10).Select(c => $"{IndexOf(listed, c) + 1}. {DescribeSong(c)}"));
            throw new ArgumentException($"\"{reference}\" matches {candidates.Count} songs; say which by number:\n{choices}");
        }

        throw new ArgumentException($"No song matches \"{reference}\". Use list_songs to see what there is ({all.Count} song(s)).");
    }

    // ------------------------------------------------------------------ settings

    private ToolResult Configure(MusicControlToolParameters parameters)
    {
        var changes = new List<string>();
        var config = _configService.LoadOrCreateConfig();
        config.Music ??= new MusicConfig();
        var music = config.Music;

        if (parameters.AudioFormat != null)
        {
            var format = MusicConfig.NormaliseAudioFormat(parameters.AudioFormat);
            if (!string.Equals(format, parameters.AudioFormat.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException($"audioFormat must be one of {string.Join(", ", MusicConfig.AudioFormats)}.");
            }

            music.AudioFormat = format;
            changes.Add($"format {format}{(format == "mp3" ? " (needs an ffmpeg with MP3 support on the server's PATH; if a song then fails to save, switch back to flac)" : string.Empty)}");
        }

        if (parameters.Gpu != null)
        {
            music.Gpu = parameters.Gpu.Trim();
            changes.Add($"GPU {(music.Gpu.Length == 0 ? "all" : music.Gpu)} (from the next server start)");
        }

        if (parameters.AutoStart != null)
        {
            music.AutoStart = parameters.AutoStart.Value;
            changes.Add($"auto start {OnOff(music.AutoStart)}");
        }

        if (parameters.LoadModelsAtStart != null)
        {
            music.LoadModelsAtStart = parameters.LoadModelsAtStart.Value;
            changes.Add($"load models at start {OnOff(music.LoadModelsAtStart)} (from the next server start)");
        }

        if (parameters.Thinking != null)
        {
            music.Thinking = parameters.Thinking.Value;
            changes.Add($"LM planning {OnOff(music.Thinking)}");
        }

        if (changes.Count == 0)
        {
            throw new ArgumentException("Nothing to change: give audioFormat, gpu, autoStart, loadModelsAtStart or thinking.");
        }

        _configService.SaveConfig(config);
        AutomatonDebug.Log($"MusicControlTool.Configure: saved {string.Join("; ", changes)}");
        return new ToolResult
        {
            Title = "Music settings changed",
            Output = $"Changed: {string.Join("; ", changes)}."
        };
    }

    // ------------------------------------------------------------------ helpers

    internal static string DescribeSong(MusicSong song)
    {
        var parts = new List<string>();
        if (song.Info.DurationSeconds is > 0)
        {
            parts.Add(TimeSpan.FromSeconds(song.Info.DurationSeconds.Value).ToString(@"m\:ss", CultureInfo.InvariantCulture));
        }

        if (song.HasSidecar)
        {
            parts.Add(song.Info.IsInstrumental ? "instrumental" : "vocals");
        }

        if (song.Info.IsDerived && !string.IsNullOrWhiteSpace(song.Info.SourceTitle))
        {
            parts.Add($"{song.Info.Mode} of \"{song.Info.SourceTitle}\"");
        }

        if (!string.IsNullOrWhiteSpace(song.Info.Prompt))
        {
            parts.Add(Clip(song.Info.Prompt, 70));
        }

        if (song.Info.CreatedAt != DateTimeOffset.MinValue)
        {
            parts.Add(song.Info.CreatedAt.ToLocalTime().ToString("d MMM HH:mm", CultureInfo.InvariantCulture));
        }

        return $"\"{song.DisplayTitle}\" ({string.Join(", ", parts)}) [{song.FileName}]";
    }

    private static int IndexOf(IReadOnlyList<MusicSong> songs, MusicSong song)
    {
        for (var i = 0; i < songs.Count; i++)
        {
            if (string.Equals(songs[i].FilePath, song.FilePath, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }

    private static string OnOff(bool value) => value ? "on" : "off";

    private static string Clip(string text, int max)
    {
        var flat = text.Replace('\n', ' ').Trim();
        return flat.Length <= max ? flat : flat[..max] + "…";
    }

    private static string LastLines(string text, int lines)
    {
        var all = text.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        return string.Join("\n", all.TakeLast(lines));
    }
}
