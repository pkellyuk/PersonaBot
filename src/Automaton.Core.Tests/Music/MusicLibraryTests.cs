using Automaton.Core.Models;
using Automaton.Core.Music;
using Xunit;

namespace Automaton.Core.Tests.Music;

public sealed class MusicLibraryTests : IDisposable
{
    private readonly TempFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    private string WriteSong(string name, MusicSongInfo? info = null)
    {
        var path = Path.Combine(_folder.Path, name);
        File.WriteAllText(path, "ID3");
        if (info != null)
        {
            MusicLibrary.WriteSidecar(path, info);
        }

        return path;
    }

    [Fact]
    public void List_ReadsSidecars_AndBareFiles_NewestFirst()
    {
        WriteSong("old.mp3", new MusicSongInfo { Title = "Old", CreatedAt = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero) });
        WriteSong("new.mp3", new MusicSongInfo { Title = "New", Prompt = "jazz", CreatedAt = new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero) });
        var bare = WriteSong("dropped-in.wav");
        File.SetLastWriteTimeUtc(bare, new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        File.WriteAllText(Path.Combine(_folder.Path, "notes.txt"), "not a song");

        var songs = new MusicLibrary(_folder.Path).List();

        Assert.Equal(new[] { "New", "Old", "dropped-in" }, songs.Select(s => s.DisplayTitle));
        Assert.False(songs[2].HasSidecar);
        Assert.Equal("jazz", songs[0].Info.Prompt);
    }

    [Fact]
    public void AMissingFolder_IsAnEmptyLibrary()
    {
        Assert.Empty(new MusicLibrary(Path.Combine(_folder.Path, "nope")).List());
    }

    [Fact]
    public void Delete_RemovesTheSongAndItsSidecar()
    {
        var path = WriteSong("a.mp3", new MusicSongInfo { Title = "A" });
        var library = new MusicLibrary(_folder.Path);

        Assert.True(library.Delete(path));

        Assert.False(File.Exists(path));
        Assert.False(File.Exists(MusicLibrary.SidecarPathFor(path)));
    }

    [Fact]
    public void Delete_RefusesAFileOutsideTheFolder()
    {
        using var other = new TempFolder();
        var outside = Path.Combine(other.Path, "keep.mp3");
        File.WriteAllText(outside, "ID3");

        Assert.False(new MusicLibrary(_folder.Path).Delete(outside));
        Assert.True(File.Exists(outside));
    }

    [Theory]
    [InlineData("..\\secret.mp3")]
    [InlineData("sub/a.mp3")]
    [InlineData("C:\\Windows\\win.ini")]
    [InlineData("a.txt")]
    [InlineData("")]
    public void FindByName_TakesOnlyABareSongName(string name)
    {
        WriteSong("a.mp3");
        Assert.Null(new MusicLibrary(_folder.Path).FindByName(name));
    }

    [Fact]
    public void FindByName_FindsASong()
    {
        var path = WriteSong("a.mp3");
        Assert.Equal(path, new MusicLibrary(_folder.Path).FindByName("a.mp3"));
    }

    [Theory]
    [InlineData("Night Shift!", "night-shift")]
    [InlineData("  Café  au lait ", "cafe-au-lait")]
    [InlineData("???", "song")]
    [InlineData(null, "song")]
    public void Slug_IsReadableAndSafe(string? text, string expected)
    {
        Assert.Equal(expected, MusicLibrary.Slug(text));
    }

    [Fact]
    public void NewSongPath_NeverReusesAName()
    {
        var library = new MusicLibrary(_folder.Path);
        var when = new DateTimeOffset(2026, 9, 25, 18, 0, 0, TimeSpan.Zero);

        var first = library.NewSongPath("Tune", when, 0);
        File.WriteAllText(first, "x");
        var second = library.NewSongPath("Tune", when, 0);

        Assert.NotEqual(first, second);
        Assert.EndsWith("-tune-2.flac", second);
        Assert.EndsWith("-tune-v3.mp3", library.NewSongPath("Tune", when, 3, ".mp3"));
    }

    [Fact]
    public void ToolOutput_SongLines_RoundTrip()
    {
        var output = "Made 2 songs in 1:02.\n- A: 2:03\n" +
                     MusicToolOutput.SongLine(@"C:\music\a.mp3") + "\r\n" +
                     MusicToolOutput.SongLine(@"C:\music\b.mp3") + "\n" +
                     MusicToolOutput.SongLine(@"C:\music\a.mp3");

        Assert.Equal(new[] { @"C:\music\a.mp3", @"C:\music\b.mp3" }, MusicToolOutput.ReadSongPaths(output));
        Assert.Empty(MusicToolOutput.ReadSongPaths("no songs here"));
        Assert.True(MusicToolOutput.IsMusicTool("generate_music"));
        Assert.False(MusicToolOutput.IsMusicTool("shell"));
    }

    [Fact]
    public void Config_DefaultsWhenTheSectionIsMissing()
    {
        var config = System.Text.Json.JsonSerializer.Deserialize<AppConfig>("{\"defaultProvider\":\"x\"}")!;

        Assert.NotNull(config.Music);
        Assert.False(config.Music.Enabled);
        Assert.Equal(MusicConfig.DefaultServerUrl, config.Music.ServerUrl);
        Assert.True(config.Music.Thinking);
        Assert.Equal(8, config.Music.InferenceSteps);
        Assert.Equal("flac", config.Music.ResolveAudioFormat());
        Assert.EndsWith(Path.Combine(".automaton", "music"), config.Music.ResolveOutputFolder());
    }

    [Fact]
    public void Config_RoundTrips()
    {
        var config = new AppConfig
        {
            Music = new MusicConfig { Enabled = true, Gpu = "1", AutoStart = true, ServerUrl = "http://localhost:9001", OutputFolder = @"D:\Songs" }
        };

        var json = System.Text.Json.JsonSerializer.Serialize(config);
        var back = System.Text.Json.JsonSerializer.Deserialize<AppConfig>(json)!;

        Assert.Contains("\"music\":", json);
        Assert.True(back.Music.Enabled);
        Assert.Equal("1", back.Music.Gpu);
        Assert.True(back.Music.AutoStart);
        Assert.Equal(9001, back.Music.ResolveServerUri().Port);
        Assert.Equal(@"D:\Songs", back.Music.ResolveOutputFolder());
    }

    [Theory]
    [InlineData("MP3", "mp3")]
    [InlineData("wav", "wav")]
    [InlineData("opus", "flac")]
    [InlineData("", "flac")]
    public void Config_AudioFormat_IsOneOfTheOffered(string given, string expected)
    {
        Assert.Equal(expected, new MusicConfig { AudioFormat = given }.ResolveAudioFormat());
    }

    [Fact]
    public void Config_AMalformedAddress_FallsBackToTheDefault()
    {
        var music = new MusicConfig { ServerUrl = "not a url" };
        Assert.Equal(new Uri(MusicConfig.DefaultServerUrl + "/"), music.ResolveServerUri());
    }
}
