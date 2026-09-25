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
/// Makes a song on the local ACE-Step server and saves it to the music folder (MUSIC.md §4). The
/// output ends with one <c>song: &lt;path&gt;</c> line per file, which is how the chat shows a player
/// for it - live, after a restart, and from a headless host alike.
/// </summary>
public class GenerateMusicTool : BaseTool<GenerateMusicToolParameters>
{
    private readonly IConfigService _configService;

    public GenerateMusicTool(IConfigService configService)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));

        Parameters = CreateSchema(
            new Dictionary<string, JsonSchemaProperty>
            {
                ["prompt"] = Property("string", "The musical style as comma-separated tags and phrases: genre, era, instruments, mood, tempo feel, and the voice (e.g. \"synthwave, 80s, analog synths, driving bass, melancholic, female vocals\"). Describe the sound, not the story."),
                ["lyrics"] = Property("string", "The lyrics, with a section tag on its own line before each part: [Intro], [Verse], [Pre-Chorus], [Chorus], [Bridge], [Outro]. Leave empty (or \"[Instrumental]\") for an instrumental."),
                ["title"] = Property("string", "A short title, used for the file name."),
                ["durationSeconds"] = Property("number", $"Length in seconds, {MusicRequest.MinDurationSeconds}-{MusicRequest.MaxDurationSeconds}. Omit to let the model fit it to the lyrics."),
                ["bpm"] = Property("integer", "Tempo in beats per minute, 30-300. Omit to let the model choose."),
                ["key"] = Property("string", "Key and scale, e.g. \"C Major\" or \"A minor\". Omit to let the model choose."),
                ["timeSignature"] = Property("string", "\"4/4\", \"3/4\", \"2/4\" or \"6/8\". Omit to let the model choose."),
                ["vocalLanguage"] = Property("string", "Language of the lyrics as an ISO 639-1 code (en, es, fr, ja, zh...). Omit to detect it."),
                ["seed"] = Property("integer", "A fixed seed to reproduce a song; omit for a new one each time."),
                ["variations"] = Property("integer", $"How many different takes to make at once, 1-{MusicRequest.MaxVariations}. Default 1."),
                ["mode"] = Property("string",
                    "new (default): a new song. cover: the source song redone in the style of prompt, keeping its melody and structure. " +
                    "remix: a looser reinterpretation of the source in the style of prompt. Length, bpm, key and time signature come from the source.",
                    MusicModes.All.ToList()),
                ["source"] = Property("string", "For cover and remix: the song to start from - \"latest\", a number from music_control list_songs, words from its title, or the full path of an audio file on this PC."),
                ["strength"] = Property("number", $"For cover and remix: 0-1, how closely to follow the source (1 = very close). Defaults: cover {MusicModes.DefaultCoverStrength}, remix {MusicModes.DefaultRemixStrength}; about 0.2 keeps only a hint of it.")
            },
            new List<string> { "prompt" });
    }

    public override string Id => MusicToolOutput.ToolId;

    public override string Description =>
        "Composes and records a complete song (vocals and backing, or an instrumental) from a style description and optional lyrics, using the local music model, and saves it. The user gets a player for it in the chat. It can take a few minutes, longer for the very first song. Write the lyrics yourself when the user gives a theme rather than words. " +
        "With mode cover or remix it remakes an existing song (source) in a new style; a library song's lyrics are reused unless new ones are given, and an outside song keeps its vocals only if its lyrics are given.";

    public override JsonSchema Parameters { get; }

    protected override async Task<ToolResult> ExecuteInternalAsync(GenerateMusicToolParameters parameters, ToolContext context)
    {
        if (parameters == null)
        {
            throw new ArgumentNullException(nameof(parameters));
        }

        if (context == null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        AutomatonDebug.Log($"GenerateMusicTool.ExecuteInternalAsync: Entry - session={context.SessionId}, title='{parameters.Title}', prompt='{Clip(parameters.Prompt)}', lyrics={(parameters.Lyrics?.Length ?? 0)} chars, duration={parameters.DurationSeconds?.ToString(CultureInfo.InvariantCulture) ?? "auto"}, variations={parameters.Variations?.ToString(CultureInfo.InvariantCulture) ?? "1"}");
        if (string.IsNullOrWhiteSpace(parameters.Prompt))
        {
            AutomatonDebug.Log("GenerateMusicTool.ExecuteInternalAsync: Exit - no prompt");
            throw new ArgumentException("prompt is required: describe the style (genre, instruments, mood, voice).");
        }

        var config = _configService.LoadOrCreateConfig().Music ?? new MusicConfig();
        if (!config.Enabled)
        {
            // Offered only when enabled, but a chat created before it was turned off still has it.
            AutomatonDebug.Log("GenerateMusicTool.ExecuteInternalAsync: Exit - Music is turned off");
            throw new InvalidOperationException("Music is turned off. The user can turn it on with \"Offer to chats\" on the Music page.");
        }

        MusicSource? source = null;
        var mode = MusicModes.Normalise(parameters.Mode);
        if (MusicModes.UsesSource(mode))
        {
            source = new MusicLibrary(config.ResolveOutputFolder()).ResolveSource(parameters.Source);
            if (!source.IsInLibrary && context.AskPermissionCallback != null)
            {
                // A file from elsewhere on the PC is read and uploaded to the music server.
                await context.AskPermissionCallback(new PermissionRequest
                {
                    Permission = "read",
                    Patterns = new List<string> { source.FilePath },
                    Always = new List<string> { Path.Combine(Path.GetDirectoryName(source.FilePath) ?? source.FilePath, "*") },
                    Metadata = new Dictionary<string, object>
                    {
                        ["path"] = source.FilePath,
                        ["purpose"] = $"{mode} it with the music server"
                    }
                }).ConfigureAwait(false);
            }

            AutomatonDebug.Log($"GenerateMusicTool.ExecuteInternalAsync: {mode} of {source.FilePath} (library={source.IsInLibrary}, known lyrics={source.Lyrics.Length} chars)");
        }

        var request = BuildRequest(parameters, config, context, source);
        var service = MusicGenerationService.Create(config, out var client);
        using (client)
        {
            var result = await service.GenerateAsync(
                request,
                progress => context.ProgressCallback?.Invoke(progress.Text),
                context.CancellationToken).ConfigureAwait(false);

            var output = DescribeResult(result, service.Library.Folder);
            AutomatonDebug.Log($"GenerateMusicTool.ExecuteInternalAsync: Exit - {result.Songs.Count} song(s) in {result.Elapsed.TotalSeconds:0}s");
            return new ToolResult
            {
                Title = result.Songs.Count == 1 ? $"Song: {result.Songs[0].DisplayTitle}" : $"{result.Songs.Count} songs",
                Output = output,
                Metadata = new Dictionary<string, object>
                {
                    ["songs"] = result.Songs.Select(s => s.FilePath).ToList(),
                    ["folder"] = service.Library.Folder,
                    ["elapsedSeconds"] = Math.Round(result.Elapsed.TotalSeconds),
                    ["resubmissions"] = result.Resubmissions
                }
            };
        }
    }

    internal static MusicRequest BuildRequest(GenerateMusicToolParameters parameters, MusicConfig config, ToolContext context, MusicSource? source = null)
    {
        double? duration = parameters.DurationSeconds is > 0
            ? Math.Clamp(parameters.DurationSeconds.Value, MusicRequest.MinDurationSeconds, MusicRequest.MaxDurationSeconds)
            : null;
        var mode = source == null ? MusicModes.New : MusicModes.Normalise(parameters.Mode);
        var lyrics = parameters.Lyrics?.Trim() ?? string.Empty;
        var title = parameters.Title?.Trim() ?? string.Empty;
        if (source != null)
        {
            // Empty lyrics would make ACE-Step drop the vocals; a library song's own lyrics keep them.
            if (lyrics.Length == 0)
            {
                lyrics = source.Lyrics;
            }

            if (title.Length == 0)
            {
                title = $"{source.Title} ({mode})";
            }
        }

        return new MusicRequest
        {
            Prompt = parameters.Prompt.Trim(),
            Lyrics = lyrics,
            Title = title,
            Mode = mode,

            // Not sent for a cover (it follows the source); kept for the sidecar, which the server leaves without a length.
            DurationSeconds = source?.DurationSeconds ?? duration,
            SourceAudioPath = source?.FilePath ?? string.Empty,
            SourceTitle = source?.Title ?? string.Empty,
            Strength = parameters.Strength is { } strength ? Math.Clamp(strength, 0, 1) : null,
            Bpm = parameters.Bpm is > 0 ? Math.Clamp(parameters.Bpm.Value, 30, 300) : null,
            Key = parameters.Key?.Trim() ?? string.Empty,
            TimeSignature = parameters.TimeSignature?.Trim() ?? string.Empty,
            VocalLanguage = parameters.VocalLanguage?.Trim() ?? string.Empty,
            Seed = parameters.Seed is >= 0 ? parameters.Seed : null,
            Variations = Math.Clamp(parameters.Variations ?? 1, 1, MusicRequest.MaxVariations),
            Thinking = config.Thinking,
            InferenceSteps = config.InferenceSteps > 0 ? config.InferenceSteps : MusicConfig.DefaultInferenceSteps,
            Model = config.Model ?? string.Empty,
            AudioFormat = config.ResolveAudioFormat(),
            SourceChat = string.IsNullOrWhiteSpace(context.ProjectName)
                ? context.SessionId
                : $"{context.ProjectName} ({context.SessionId})"
        };
    }

    /// <summary>A short summary for the model, then the song lines the players read.</summary>
    internal static string DescribeResult(MusicGenerationResult result, string folder)
    {
        var builder = new StringBuilder();
        builder.Append(result.Songs.Count == 1 ? "Made 1 song" : $"Made {result.Songs.Count} songs")
            .Append(" in ").Append(FormatClock(result.Elapsed)).Append('.');
        if (result.Resubmissions > 0)
        {
            builder.Append($" (The music server restarted along the way; it was asked again {result.Resubmissions} time(s).)");
        }

        builder.AppendLine();
        foreach (var song in result.Songs)
        {
            var details = new List<string>();
            if (song.Info.DurationSeconds is > 0)
            {
                details.Add(FormatClock(TimeSpan.FromSeconds(song.Info.DurationSeconds.Value)));
            }

            if (song.Info.Bpm is > 0)
            {
                details.Add($"{song.Info.Bpm} BPM");
            }

            if (!string.IsNullOrWhiteSpace(song.Info.Key))
            {
                details.Add(song.Info.Key);
            }

            if (!string.IsNullOrWhiteSpace(song.Info.TimeSignature))
            {
                details.Add(song.Info.TimeSignature.Contains('/') ? song.Info.TimeSignature : $"{song.Info.TimeSignature}/4");
            }

            details.Add(song.Info.IsInstrumental ? "instrumental" : "with vocals");
            if (song.Info.IsDerived)
            {
                details.Add($"{song.Info.Mode} of \"{song.Info.SourceTitle}\" at strength {song.Info.Strength?.ToString("0.##", CultureInfo.InvariantCulture)}");
            }
            builder.AppendLine($"- {song.DisplayTitle}: {string.Join(", ", details)}");
        }

        builder.AppendLine($"Saved in {folder}. The user can play it from the player in this chat or on the Music page.");
        foreach (var song in result.Songs)
        {
            builder.AppendLine(MusicToolOutput.SongLine(song.FilePath));
        }

        return builder.ToString().TrimEnd();
    }

    private static string FormatClock(TimeSpan span) =>
        span.TotalHours >= 1
            ? span.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture)
            : span.ToString(@"m\:ss", CultureInfo.InvariantCulture);

    private static string Clip(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var flat = text.Replace('\n', ' ');
        return flat.Length <= 80 ? flat : flat[..80] + "…";
    }
}
