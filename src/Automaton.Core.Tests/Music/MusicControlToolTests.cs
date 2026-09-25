using System.Diagnostics;
using System.Text.Json;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Music;
using Automaton.Core.Services;
using Automaton.Tools.Tools;
using Xunit;

namespace Automaton.Core.Tests.Music;

/// <summary>music_control: the library, playback requests, settings and the server state file (MUSIC.md §4a).</summary>
public sealed class MusicControlToolTests : IDisposable
{
    private readonly TempFolder _songs = new();
    private readonly TempFolder _state = new();
    private readonly AppConfig _config;
    private readonly RecordingConfigService _configService;
    private readonly MusicControlTool _tool;

    public MusicControlToolTests()
    {
        _config = new AppConfig
        {
            Music = new MusicConfig
            {
                Enabled = true,
                OutputFolder = _songs.Path,
                // Nothing listens here, so status reports "not running" without a real server.
                ServerUrl = "http://127.0.0.1:9"
            }
        };
        _configService = new RecordingConfigService(_config);
        _tool = new MusicControlTool(_configService, new MusicServerLauncher(_state.Path));
    }

    public void Dispose()
    {
        _songs.Dispose();
        _state.Dispose();
    }

    private string AddSong(string file, string title, string prompt, int minutesAgo, string lyrics = "[Verse] x")
    {
        var path = Path.Combine(_songs.Path, file);
        File.WriteAllText(path, "fLaC");
        MusicLibrary.WriteSidecar(path, new MusicSongInfo
        {
            Title = title,
            Prompt = prompt,
            Lyrics = lyrics,
            DurationSeconds = 150,
            CreatedAt = DateTimeOffset.Now.AddMinutes(-minutesAgo)
        });
        return path;
    }

    private Task<ToolResult> Run(string json) => _tool.ExecuteAsync(json, new ToolContext { SessionId = "chat" });

    [Fact]
    public async Task ListSongs_NumbersThemNewestFirst_AndSearches()
    {
        AddSong("a.flac", "Rainy Day", "lofi, piano", 30);
        AddSong("b.flac", "Night Drive", "synthwave, female vocals", 10);
        AddSong("c.flac", "Sunrise", "ambient, pads", 20, lyrics: "");

        var all = await Run("{\"action\":\"list_songs\"}");
        Assert.Contains("1. \"Night Drive\"", all.Output);
        Assert.Contains("2. \"Sunrise\" (2:30, instrumental", all.Output);
        Assert.Contains("3. \"Rainy Day\"", all.Output);

        var found = await Run("{\"action\":\"list_songs\",\"query\":\"piano\"}");
        Assert.Contains("1 of 3", found.Output);
        Assert.Contains("3. \"Rainy Day\"", found.Output);
        Assert.DoesNotContain("Night Drive", found.Output);
    }

    [Fact]
    public async Task Play_ResolvesTheSong_AndAsksTheDesktopToPlayIt()
    {
        AddSong("a.flac", "Rainy Day", "lofi", 30);
        var newest = AddSong("b.flac", "Night Drive", "synthwave", 10);

        var result = await Run("{\"action\":\"play\",\"song\":\"latest\"}");

        Assert.True(MusicToolOutput.TryReadPlayback(result.Metadata, out var action, out var path, out var id));
        Assert.Equal(MusicToolOutput.PlaybackPlay, action);
        Assert.Equal(newest, path);
        Assert.NotEmpty(id);
        Assert.Equal(new[] { newest }, MusicToolOutput.ReadSongPaths(result.Output));
    }

    [Theory]
    [InlineData("2", "a.flac")]
    [InlineData("rainy", "a.flac")]
    [InlineData("b.flac", "b.flac")]
    [InlineData("Night Drive", "b.flac")]
    public async Task Play_FindsSongsByNumberWordsFileOrTitle(string reference, string expected)
    {
        AddSong("a.flac", "Rainy Day", "lofi", 30);
        AddSong("b.flac", "Night Drive", "synthwave", 10);

        var result = await Run(JsonSerializer.Serialize(new { action = "play", song = reference }));

        MusicToolOutput.TryReadPlayback(result.Metadata, out _, out var path, out _);
        Assert.Equal(expected, Path.GetFileName(path));
    }

    [Fact]
    public async Task AnAmbiguousSong_ListsTheChoices()
    {
        AddSong("a.flac", "Drive One", "synthwave", 30);
        AddSong("b.flac", "Drive Two", "synthwave", 10);

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => Run("{\"action\":\"play\",\"song\":\"drive\"}"));

        Assert.Contains("matches 2 songs", ex.Message);
        Assert.Contains("1. \"Drive Two\"", ex.Message);
        Assert.Contains("2. \"Drive One\"", ex.Message);
    }

    [Fact]
    public async Task StopPlayback_AsksTheDesktopToStop()
    {
        var result = await Run("{\"action\":\"stop_playback\"}");

        Assert.True(MusicToolOutput.TryReadPlayback(result.Metadata, out var action, out _, out _));
        Assert.Equal(MusicToolOutput.PlaybackStop, action);
    }

    [Fact]
    public void PlaybackRequests_SurviveTheTripAsJson()
    {
        // A headless host's result reaches the desktop serialised; metadata values arrive as JsonElement.
        var original = new ToolResult
        {
            Metadata = new Dictionary<string, object>
            {
                [MusicToolOutput.PlaybackKey] = MusicToolOutput.PlaybackPlay,
                [MusicToolOutput.PlaybackPathKey] = @"C:\m\a.flac",
                [MusicToolOutput.PlaybackIdKey] = "abc"
            }
        };
        var back = JsonSerializer.Deserialize<ToolResult>(JsonSerializer.Serialize(original))!;

        Assert.True(MusicToolOutput.TryReadPlayback(back.Metadata, out var action, out var path, out var id));
        Assert.Equal(("play", @"C:\m\a.flac", "abc"), (action, path, id));
    }

    [Fact]
    public async Task DeleteSong_AsksPermission_ThenRemovesTheFiles()
    {
        var path = AddSong("a.flac", "Rainy Day", "lofi", 30);
        PermissionRequest? asked = null;
        var context = new ToolContext
        {
            AskPermissionCallback = request =>
            {
                asked = request;
                return Task.CompletedTask;
            }
        };

        var result = await _tool.ExecuteAsync("{\"action\":\"delete_song\",\"song\":\"1\"}", context);

        Assert.Equal("music_delete", asked?.Permission);
        Assert.Equal(new[] { path }, asked!.Patterns);
        Assert.False(File.Exists(path));
        Assert.False(File.Exists(MusicLibrary.SidecarPathFor(path)));
        Assert.Contains("Deleted \"Rainy Day\"", result.Output);
    }

    [Fact]
    public async Task DeleteSong_Refused_KeepsTheFile()
    {
        var path = AddSong("a.flac", "Rainy Day", "lofi", 30);
        var context = new ToolContext
        {
            AskPermissionCallback = _ => throw new UnauthorizedAccessException("denied")
        };

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            _tool.ExecuteAsync("{\"action\":\"delete_song\",\"song\":\"latest\"}", context));

        Assert.True(File.Exists(path));
    }

    [Fact]
    public async Task Configure_SavesOnlyWhatWasGiven()
    {
        var result = await Run("{\"action\":\"configure\",\"audioFormat\":\"MP3\",\"gpu\":\"1\",\"autoStart\":true}");

        Assert.Equal("mp3", _config.Music.AudioFormat);
        Assert.Equal("1", _config.Music.Gpu);
        Assert.True(_config.Music.AutoStart);
        Assert.False(_config.Music.LoadModelsAtStart);
        Assert.Equal(1, _configService.Saves);
        Assert.Contains("ffmpeg", result.Output);
    }

    [Fact]
    public async Task Configure_RejectsAnUnknownFormat()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Run("{\"action\":\"configure\",\"audioFormat\":\"ogg\"}"));
        Assert.Equal(0, _configService.Saves);
    }

    [Fact]
    public async Task Status_ReportsANotRunningServer_AndTheLibrary()
    {
        AddSong("a.flac", "Rainy Day", "lofi", 30);

        var result = await Run("{\"action\":\"status\"}");

        Assert.Contains("not running", result.Output);
        Assert.Contains("Songs: 1", result.Output);
        Assert.Contains("format flac", result.Output);
        Assert.Equal(false, result.Metadata["running"]);
    }

    [Fact]
    public async Task StopServer_WithNothingStarted_SaysSo()
    {
        var result = await Run("{\"action\":\"stop_server\"}");

        Assert.Contains("not running", result.Output);
    }

    [Fact]
    public async Task TurnedOff_EveryActionRefuses()
    {
        _config.Music.Enabled = false;

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Run("{\"action\":\"list_songs\"}"));
        Assert.Contains("turned off", ex.Message);
    }

    [Fact]
    public async Task AnUnknownAction_NamesTheRealOnes()
    {
        var ex = await Assert.ThrowsAsync<ArgumentException>(() => Run("{\"action\":\"dance\"}"));
        Assert.Contains("start_server", ex.Message);
    }

    [Fact]
    public void StateFile_OfADeadOrForeignProcess_IsNotOurs()
    {
        var launcher = new MusicServerLauncher(_state.Path);
        Directory.CreateDirectory(_state.Path);

        // This test process is alive, but not started at the recorded time: a reused pid.
        using var self = Process.GetCurrentProcess();
        File.WriteAllText(launcher.StateFile, JsonSerializer.Serialize(new DetachedServerState
        {
            ProcessId = self.Id,
            StartedAtUtc = self.StartTime.ToUniversalTime().AddHours(-3),
            Port = 8001,
            StartedBy = "chat"
        }));

        Assert.Null(launcher.ReadLiveState());
        Assert.False(launcher.Stop());
        Assert.False(File.Exists(launcher.StateFile));
    }

    [Fact]
    public void StateFile_OfALiveProcess_IsFound()
    {
        var launcher = new MusicServerLauncher(_state.Path);
        Directory.CreateDirectory(_state.Path);
        using var self = Process.GetCurrentProcess();
        File.WriteAllText(launcher.StateFile, JsonSerializer.Serialize(new DetachedServerState
        {
            ProcessId = self.Id,
            StartedAtUtc = self.StartTime.ToUniversalTime(),
            Port = 8001,
            StartedBy = "chat"
        }));

        var state = launcher.ReadLiveState();

        Assert.NotNull(state);
        Assert.Equal("chat", state!.StartedBy);
    }

    [Fact]
    public void TheCommandLine_RedirectsIntoTheLog_AndQuotesPaths()
    {
        var plan = new MusicServerLaunchPlan
        {
            PythonPath = @"C:\Program Files\ace\.venv\Scripts\python.exe",
            Arguments = ["-u", @"C:\Program Files\ace\acestep\api_server.py", "--host", "127.0.0.1", "--port", "8001"],
            Environment = new Dictionary<string, string> { ["CUDA_VISIBLE_DEVICES"] = "0,1", ["ACESTEP_NO_INIT"] = "true" }
        };

        var line = MusicServerLauncher.BuildCommandLine(plan, @"C:\Users\p\.automaton\music-server\server.log");

        Assert.Equal(
            "/d /s /c \"set \"ACESTEP_NO_INIT=true\"&& set \"CUDA_VISIBLE_DEVICES=0,1\"&& \"C:\\Program Files\\ace\\.venv\\Scripts\\python.exe\" -u \"C:\\Program Files\\ace\\acestep\\api_server.py\" --host 127.0.0.1 --port 8001 > C:\\Users\\p\\.automaton\\music-server\\server.log 2>&1\"",
            line);
    }

    [Fact]
    public void ReadLogTail_HonoursAClear()
    {
        var launcher = new MusicServerLauncher(_state.Path);
        Directory.CreateDirectory(_state.Path);
        File.WriteAllText(launcher.LogFile, "old line\n");
        var cleared = launcher.LogLength();
        File.AppendAllText(launcher.LogFile, "new line\n");

        Assert.Equal("new line\n", launcher.ReadLogTail(1000, cleared));
        Assert.Equal("old line\nnew line\n", launcher.ReadLogTail(1000));
    }

    private sealed class RecordingConfigService : IConfigService
    {
        private readonly AppConfig _config;

        public RecordingConfigService(AppConfig config)
        {
            _config = config;
        }

        public int Saves { get; private set; }

        public AppConfig LoadConfig(string? directory = null) => _config;
        public AppConfig LoadOrCreateConfig(string? directory = null) => _config;
        public void SaveConfig(AppConfig config, string? directory = null) => Saves++;
        public string GetConfigPath() => string.Empty;
        public string GetCachedConfigPath() => string.Empty;
    }
}
