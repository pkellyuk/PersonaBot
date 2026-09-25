using Automaton.Core.Music;
using Xunit;

namespace Automaton.Core.Tests.Music;

/// <summary>
/// Making a song end to end against the fake server: saved files and sidecars, a job the server
/// forgot is sent again, dropped connections are retried until Stop, and a server that is not
/// running fails at once (MUSIC.md §3).
/// </summary>
public sealed class MusicGenerationServiceTests : IDisposable
{
    private readonly TempFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    private MusicGenerationService Service(FakeAceStepServer server, out AceStepClient client)
    {
        client = new AceStepClient(new Uri("http://127.0.0.1:8001/"), null, server);
        return new MusicGenerationService(client, new MusicLibrary(_folder.Path), () => new DateTimeOffset(2026, 9, 25, 18, 15, 2, TimeSpan.Zero))
        {
            PollInterval = TimeSpan.Zero,
            RetryDelay = _ => TimeSpan.Zero,
            StartupGrace = TimeSpan.Zero
        };
    }

    private static MusicRequest Request(string lyrics = "[Verse]\nla la") => new()
    {
        Title = "Night Shift",
        Prompt = "synthwave, female vocals",
        Lyrics = lyrics,
        SourceChat = "chat-7"
    };

    [Fact]
    public async Task ASong_IsSavedWithItsSidecar_AndProgressIsReported()
    {
        var server = new FakeAceStepServer { RunningPolls = 2 };
        var progress = new List<MusicProgress>();
        var service = Service(server, out var client);
        using var _ = client;

        var result = await service.GenerateAsync(Request(), progress.Add, CancellationToken.None);

        var song = Assert.Single(result.Songs);
        Assert.True(File.Exists(song.FilePath));
        Assert.EndsWith("-night-shift.mp3", song.FilePath);
        Assert.True(File.Exists(MusicLibrary.SidecarPathFor(song.FilePath)));

        var reloaded = MusicLibrary.Load(song.FilePath);
        Assert.True(reloaded.HasSidecar);
        Assert.Equal("Night Shift", reloaded.Info.Title);
        Assert.Equal("synthwave, female vocals", reloaded.Info.Prompt);
        Assert.Equal(120, reloaded.Info.Bpm);
        Assert.Equal("C Major", reloaded.Info.Key);
        Assert.Equal(123.0, reloaded.Info.DurationSeconds);
        Assert.Equal("chat-7", reloaded.Info.SourceChat);
        Assert.False(reloaded.Info.IsInstrumental);

        Assert.Contains(progress, p => p.Text.StartsWith("Making the song 45% - DiT diffusion", StringComparison.Ordinal) && p.Fraction == 0.45);
        Assert.Contains(progress, p => p.Text.StartsWith("Saving the song", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Variations_AreEachSaved()
    {
        var server = new FakeAceStepServer { FilesPerTask = 3 };
        var service = Service(server, out var client);
        using var _ = client;

        var result = await service.GenerateAsync(Request(), null, CancellationToken.None);

        Assert.Equal(3, result.Songs.Count);
        Assert.EndsWith("-night-shift-v2.mp3", result.Songs[1].FilePath);
        Assert.Equal(new[] { 1, 2, 3 }, result.Songs.Select(s => s.Info.Variation));
        Assert.Equal(3, server.Downloads.Count);
    }

    [Fact]
    public async Task AJobTheServerForgot_IsSentAgain()
    {
        var server = new FakeAceStepServer();
        server.QueryOverrides.Enqueue(FakeAceStepServer.Lost);
        var service = Service(server, out var client);
        using var _ = client;

        var result = await service.GenerateAsync(Request(), null, CancellationToken.None);

        Assert.Equal(2, server.Submissions.Count);
        Assert.Equal(1, result.Resubmissions);
        Assert.Single(result.Songs);
    }

    [Fact]
    public async Task DroppedConnections_AreRetriedPastAnyCount()
    {
        var server = new FakeAceStepServer { QueryConnectionFailures = 30 };
        var progress = new List<MusicProgress>();
        var service = Service(server, out var client);
        using var _ = client;

        var result = await service.GenerateAsync(Request(), progress.Add, CancellationToken.None);

        Assert.Single(result.Songs);
        Assert.Single(server.Submissions);
        Assert.Contains(progress, p => p.Text.StartsWith("Lost the music server", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Stop_EndsTheWait()
    {
        var server = new FakeAceStepServer { QueryConnectionFailures = int.MaxValue };
        using var stop = new CancellationTokenSource();
        var service = Service(server, out var client);
        using var _ = client;

        var generating = service.GenerateAsync(Request(), p =>
        {
            if (p.Text.Contains("attempt 5", StringComparison.Ordinal))
            {
                stop.Cancel();
            }
        }, stop.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => generating);
        Assert.Empty(Directory.GetFiles(_folder.Path));
    }

    [Fact]
    public async Task AServerThatIsNotRunning_FailsAtOnceWithDirections()
    {
        var server = new FakeAceStepServer { Healthy = false };
        var service = Service(server, out var client);
        using var _ = client;

        var ex = await Assert.ThrowsAsync<MusicServerException>(() => service.GenerateAsync(Request(), null, CancellationToken.None));

        Assert.Contains("isn't running", ex.Message);
        Assert.Contains("Music page", ex.Message);
        Assert.Empty(server.Submissions);
    }

    [Fact]
    public async Task AFailedJob_SurfacesTheServersError()
    {
        var server = new FakeAceStepServer { FailWithError = "CUDA out of memory" };
        var service = Service(server, out var client);
        using var _ = client;

        var ex = await Assert.ThrowsAsync<MusicServerException>(() => service.GenerateAsync(Request(), null, CancellationToken.None));

        Assert.Contains("CUDA out of memory", ex.Message);
        Assert.Single(server.Submissions);
    }

    [Fact]
    public async Task AFinishedSongThatVanished_IsMadeAgain()
    {
        var server = new FakeAceStepServer();
        server.DownloadOverrides.Enqueue(() => new HttpResponseMessage(System.Net.HttpStatusCode.NotFound) { Content = new StringContent("gone") });
        var service = Service(server, out var client);
        using var _ = client;

        var result = await service.GenerateAsync(Request(), null, CancellationToken.None);

        Assert.Equal(2, server.Submissions.Count);
        Assert.Equal(1, result.Resubmissions);
        var song = Assert.Single(result.Songs);
        Assert.True(File.Exists(song.FilePath));
        Assert.Single(Directory.GetFiles(_folder.Path, "*.mp3"));
    }

    [Fact]
    public async Task AnMp3ThatCouldNotBeSaved_SaysHowToFixIt()
    {
        // Seen for real: ACE-Step reports success but writes no file when ffmpeg lacks MP3.
        var server = new FakeAceStepServer();
        server.QueryOverrides.Enqueue(id => FakeAceStepServer.QueryAnswer(id, 1, new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject { ["file"] = "", ["status"] = 1 })));
        var service = Service(server, out var client);
        using var _ = client;

        var ex = await Assert.ThrowsAsync<MusicServerException>(() =>
            service.GenerateAsync(new MusicRequest { Prompt = "x", AudioFormat = "mp3" }, null, CancellationToken.None));

        Assert.Contains("flac", ex.Message);
        Assert.Contains("ffmpeg", ex.Message);
    }

    [Fact]
    public async Task AnInstrumental_IsRecordedAsOne()
    {
        var server = new FakeAceStepServer();
        var service = Service(server, out var client);
        using var _ = client;

        var result = await service.GenerateAsync(Request(lyrics: ""), null, CancellationToken.None);

        Assert.True(result.Songs[0].Info.IsInstrumental);
        Assert.Equal("[Instrumental]", server.Submissions[0].Str("lyrics"));
    }
}
