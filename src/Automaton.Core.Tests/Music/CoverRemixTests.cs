using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Music;
using Automaton.Core.Services;
using Automaton.Tools.Models;
using Automaton.Tools.Tools;
using Xunit;

namespace Automaton.Core.Tests.Music;

/// <summary>Cover and remix (MUSIC.md §4b): ACE-Step's cover task at two strengths, from an uploaded source.</summary>
public sealed class CoverRemixTests : IDisposable
{
    private readonly TempFolder _songs = new();
    private readonly TempFolder _elsewhere = new();

    public void Dispose()
    {
        _songs.Dispose();
        _elsewhere.Dispose();
    }

    private string AddLibrarySong(string file, string title, string lyrics, int minutesAgo = 5)
    {
        var path = Path.Combine(_songs.Path, file);
        File.WriteAllText(path, "fLaC-source");
        MusicLibrary.WriteSidecar(path, new MusicSongInfo
        {
            Title = title,
            Prompt = "pop",
            Lyrics = lyrics,
            CreatedAt = DateTimeOffset.Now.AddMinutes(-minutesAgo)
        });
        return path;
    }

    [Theory]
    [InlineData("cover", 0.8)]
    [InlineData("remix", 0.45)]
    [InlineData("REMIX", 0.45)]
    public void ThePayload_IsACoverTask_AtTheModesStrength(string mode, double strength)
    {
        var payload = AceStepClient.BuildReleasePayload(new MusicRequest
        {
            Prompt = "jazz trio",
            Lyrics = "[Verse] hi",
            Mode = mode,
            SourceAudioPath = @"C:\x.flac",
            DurationSeconds = 120,
            Bpm = 100,
            Key = "C Major",
            TimeSignature = "3/4"
        });

        Assert.Equal("cover", payload.Str("task_type"));
        Assert.Equal(strength, payload["audio_cover_strength"]!.GetValue<double>());

        // Length, tempo, key and metre come from the source.
        Assert.False(payload.ContainsKey("audio_duration"));
        Assert.False(payload.ContainsKey("bpm"));
        Assert.False(payload.ContainsKey("key_scale"));
        Assert.False(payload.ContainsKey("time_signature"));
    }

    [Fact]
    public void AGivenStrength_IsClamped()
    {
        Assert.Equal(1.0, new MusicRequest { Mode = "cover", Strength = 3 }.ResolveStrength());
        Assert.Equal(0.2, new MusicRequest { Mode = "remix", Strength = 0.2 }.ResolveStrength());
    }

    [Fact]
    public void ANewSong_HasNoTaskTypeOrStrength()
    {
        var payload = AceStepClient.BuildReleasePayload(new MusicRequest { Prompt = "x", Mode = "sideways" });

        Assert.False(payload.ContainsKey("task_type"));
        Assert.False(payload.ContainsKey("audio_cover_strength"));
    }

    [Fact]
    public async Task ACover_UploadsTheSourceAsMultipart_AndRecordsIt()
    {
        var source = AddLibrarySong("orig.flac", "Night Drive", "[Verse] neon");
        var server = new FakeAceStepServer();
        using var client = new AceStepClient(new Uri("http://127.0.0.1:8001/"), null, server);
        var service = new MusicGenerationService(client, new MusicLibrary(_songs.Path))
        {
            PollInterval = TimeSpan.Zero,
            RetryDelay = _ => TimeSpan.Zero,
            StartupGrace = TimeSpan.Zero
        };

        var result = await service.GenerateAsync(new MusicRequest
        {
            Prompt = "acoustic folk",
            Lyrics = "[Verse] neon",
            Title = "Night Drive (cover)",
            Mode = MusicModes.Cover,
            SourceAudioPath = source,
            SourceTitle = "Night Drive"
        }, null, CancellationToken.None);

        var sent = Assert.Single(server.Submissions);
        Assert.Equal("cover", sent.Str("task_type"));
        Assert.Equal("0.8", sent.Str("audio_cover_strength"));
        Assert.Equal("acoustic folk", sent.Str("prompt"));
        Assert.Equal("true", sent.Str("use_random_seed"));
        Assert.StartsWith("<file orig.flac 11 bytes audio/flac>", sent.Str("src_audio"));

        var info = result.Songs[0].Info;
        Assert.Equal("cover", info.Mode);
        Assert.Equal("Night Drive", info.SourceTitle);
        Assert.Equal(source, info.SourceFile);
        Assert.Equal(0.8, info.Strength);
        Assert.True(info.IsDerived);
        Assert.True(MusicLibrary.Load(result.Songs[0].FilePath).Info.IsDerived);
    }

    [Fact]
    public async Task AMissingSource_FailsBeforeAnythingIsQueued()
    {
        var server = new FakeAceStepServer();
        using var client = new AceStepClient(new Uri("http://127.0.0.1:8001/"), null, server);
        var service = new MusicGenerationService(client, new MusicLibrary(_songs.Path)) { StartupGrace = TimeSpan.Zero };

        var ex = await Assert.ThrowsAsync<MusicServerException>(() => service.GenerateAsync(new MusicRequest
        {
            Prompt = "x",
            Mode = MusicModes.Remix,
            SourceAudioPath = Path.Combine(_songs.Path, "gone.flac")
        }, null, CancellationToken.None));

        Assert.Contains("remix", ex.Message);
        Assert.Empty(server.Submissions);
    }

    [Fact]
    public void ResolveSource_FindsLibrarySongs_WithTheirLyrics()
    {
        AddLibrarySong("a.flac", "Rainy Day", "[Verse] rain", 30);
        var newest = AddLibrarySong("b.flac", "Night Drive", "[Verse] neon", 5);
        var library = new MusicLibrary(_songs.Path);

        var latest = library.ResolveSource("latest");
        Assert.Equal(newest, latest.FilePath);
        Assert.Equal("[Verse] neon", latest.Lyrics);
        Assert.True(latest.IsInLibrary);

        Assert.Equal("Rainy Day", library.ResolveSource("rainy").Title);
        Assert.Equal("Rainy Day", library.ResolveSource("2").Title);
    }

    [Fact]
    public void ResolveSource_TakesAFileFromElsewhere_ByFullPath()
    {
        var outside = Path.Combine(_elsewhere.Path, "my song.mp3");
        File.WriteAllText(outside, "ID3");

        var source = new MusicLibrary(_songs.Path).ResolveSource($"\"{outside}\"");

        Assert.Equal(outside, source.FilePath);
        Assert.Equal("my song", source.Title);
        Assert.False(source.IsInLibrary);
        Assert.Empty(source.Lyrics);
    }

    [Fact]
    public void ResolveSource_ExplainsWhatIsWrong()
    {
        AddLibrarySong("a.flac", "Drive One", "", 30);
        AddLibrarySong("b.flac", "Drive Two", "", 5);
        var notAudio = Path.Combine(_elsewhere.Path, "notes.txt");
        File.WriteAllText(notAudio, "x");
        var library = new MusicLibrary(_songs.Path);

        Assert.Contains("matches 2 songs", Assert.Throws<ArgumentException>(() => library.ResolveSource("drive")).Message);
        Assert.Contains("not an audio file", Assert.Throws<ArgumentException>(() => library.ResolveSource(notAudio)).Message);
        Assert.Throws<FileNotFoundException>(() => library.ResolveSource(Path.Combine(_elsewhere.Path, "nope.mp3")));
        Assert.Throws<ArgumentException>(() => library.ResolveSource(" "));
    }

    [Fact]
    public void TheTool_ReusesALibrarySongsLyrics_AndNamesTheCover()
    {
        var source = new MusicSource { FilePath = @"C:\m\b.flac", Title = "Night Drive", Lyrics = "[Verse] neon", IsInLibrary = true };

        var request = GenerateMusicTool.BuildRequest(
            new GenerateMusicToolParameters { Prompt = "folk", Mode = "remix", Strength = 7, DurationSeconds = 60 },
            new MusicConfig(),
            new ToolContext { SessionId = "s" },
            source);

        Assert.Equal(MusicModes.Remix, request.Mode);
        Assert.Equal("[Verse] neon", request.Lyrics);
        Assert.Equal("Night Drive (remix)", request.Title);
        Assert.Equal(@"C:\m\b.flac", request.SourceAudioPath);
        Assert.Equal(1.0, request.Strength);
    }

    [Fact]
    public void TheTool_GivenLyrics_WinOverTheSources()
    {
        var source = new MusicSource { FilePath = @"C:\m\b.flac", Title = "Night Drive", Lyrics = "[Verse] neon", IsInLibrary = true };

        var request = GenerateMusicTool.BuildRequest(
            new GenerateMusicToolParameters { Prompt = "folk", Mode = "cover", Lyrics = "[Verse] new words", Title = "Mine" },
            new MusicConfig(),
            new ToolContext(),
            source);

        Assert.Equal("[Verse] new words", request.Lyrics);
        Assert.Equal("Mine", request.Title);
        Assert.Null(request.Strength);
        Assert.Equal(MusicModes.DefaultCoverStrength, request.ResolveStrength());
    }

    [Fact]
    public async Task TheTool_AsksBeforeReadingAFileFromElsewhere()
    {
        var outside = Path.Combine(_elsewhere.Path, "theirs.mp3");
        File.WriteAllText(outside, "ID3");
        var config = new AppConfig { Music = new MusicConfig { Enabled = true, OutputFolder = _songs.Path, ServerUrl = "http://127.0.0.1:9" } };
        var tool = new GenerateMusicTool(new FixedConfig(config));
        PermissionRequest? asked = null;

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => tool.ExecuteAsync(
            System.Text.Json.JsonSerializer.Serialize(new { prompt = "jazz", mode = "cover", source = outside }),
            new ToolContext
            {
                AskPermissionCallback = request =>
                {
                    asked = request;
                    throw new UnauthorizedAccessException("no");
                }
            }));

        Assert.Equal("read", asked?.Permission);
        Assert.Equal(new[] { outside }, asked!.Patterns);
    }

    private sealed class FixedConfig : IConfigService
    {
        private readonly AppConfig _config;

        public FixedConfig(AppConfig config)
        {
            _config = config;
        }

        public AppConfig LoadConfig(string? directory = null) => _config;
        public AppConfig LoadOrCreateConfig(string? directory = null) => _config;
        public void SaveConfig(AppConfig config, string? directory = null) { }
        public string GetConfigPath() => string.Empty;
        public string GetCachedConfigPath() => string.Empty;
    }
}
