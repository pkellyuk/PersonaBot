using System.Net;
using System.Text.Json.Nodes;
using Automaton.Core.Music;
using Xunit;

namespace Automaton.Core.Tests.Music;

/// <summary>The ACE-Step HTTP client against the API's documented shapes (MUSIC.md §1, §3).</summary>
public sealed class AceStepClientTests
{
    private static readonly Uri Base = new("http://127.0.0.1:8001/");

    [Fact]
    public async Task Submit_MapsTheRequestToTheApiFields()
    {
        var server = new FakeAceStepServer();
        using var client = new AceStepClient(Base, "sk-test", server);

        var taskId = await client.SubmitAsync(new MusicRequest
        {
            Prompt = "  synthwave, female vocals ",
            Lyrics = "[Verse]\nNeon rain",
            DurationSeconds = 900,
            Bpm = 500,
            Key = "C Major",
            TimeSignature = "6/8",
            VocalLanguage = "EN",
            Seed = 42,
            Variations = 9,
            Thinking = true,
            InferenceSteps = 8,
            AudioFormat = "MP3"
        }, CancellationToken.None);

        Assert.Equal("task-1", taskId);
        var sent = Assert.Single(server.Submissions);
        Assert.Equal("synthwave, female vocals", sent.Str("prompt"));
        Assert.Equal("[Verse]\nNeon rain", sent.Str("lyrics"));
        Assert.Equal("mp3", sent.Str("audio_format"));
        Assert.Equal(600, sent["audio_duration"]!.GetValue<double>());
        Assert.Equal(300, sent["bpm"]!.GetValue<int>());
        Assert.Equal("6", sent.Str("time_signature"));
        Assert.Equal("en", sent.Str("vocal_language"));
        Assert.Equal(MusicRequest.MaxVariations, sent["batch_size"]!.GetValue<int>());
        Assert.False(sent["use_random_seed"]!.GetValue<bool>());
        Assert.Equal(42, sent["seed"]!.GetValue<long>());
        Assert.True(sent["thinking"]!.GetValue<bool>());
        Assert.Contains("Bearer sk-test", server.AuthorizationHeaders);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("[instrumental]")]
    [InlineData("[Inst]")]
    public void EmptyOrTaggedLyrics_AreSentAsAnInstrumental(string lyrics)
    {
        var payload = AceStepClient.BuildReleasePayload(new MusicRequest { Prompt = "ambient", Lyrics = lyrics });

        Assert.Equal("[Instrumental]", payload.Str("lyrics"));
        Assert.Equal("unknown", payload.Str("vocal_language"));
        Assert.Equal("flac", payload.Str("audio_format"));
        Assert.True(payload["use_random_seed"]!.GetValue<bool>());
        Assert.False(payload.ContainsKey("audio_duration"));
    }

    [Theory]
    [InlineData("4/4", "4")]
    [InlineData("3/4", "3")]
    [InlineData("6/8", "6")]
    [InlineData("2", "2")]
    [InlineData("5/4", "")]
    [InlineData("", "")]
    public void TimeSignature_IsSentAsTheNumerator(string given, string expected)
    {
        Assert.Equal(expected, AceStepClient.NormaliseTimeSignature(given));
    }

    [Fact]
    public async Task Query_Running_ReportsProgressAndStage()
    {
        var server = new FakeAceStepServer();
        server.QueryOverrides.Enqueue(id => FakeAceStepServer.Running(id, 0.45, "DiT diffusion"));
        using var client = new AceStepClient(Base, null, server);

        var status = await client.QueryAsync("task-9", CancellationToken.None);

        Assert.Equal(MusicJobState.Running, status.State);
        Assert.Equal(0.45, status.Progress);
        Assert.Equal("DiT diffusion", status.Stage);
    }

    [Fact]
    public async Task Query_Succeeded_ReturnsFilesAndMetas()
    {
        var server = new FakeAceStepServer();
        server.QueryOverrides.Enqueue(id => FakeAceStepServer.Succeeded(id, 2));
        using var client = new AceStepClient(Base, null, server);

        var status = await client.QueryAsync("task-3", CancellationToken.None);

        Assert.Equal(MusicJobState.Succeeded, status.State);
        Assert.Equal(2, status.Files.Count);
        Assert.StartsWith("/v1/audio?path=", status.Files[0]);
        Assert.Equal(120, status.Metas.Bpm);
        Assert.Equal(123.0, status.Metas.DurationSeconds);
        Assert.Equal("C Major", status.Metas.Key);
        Assert.Equal("4", status.Metas.TimeSignature);
    }

    [Fact]
    public async Task Query_Failed_CarriesTheServersError()
    {
        var server = new FakeAceStepServer();
        server.QueryOverrides.Enqueue(id => FakeAceStepServer.Failed(id, "CUDA out of memory"));
        using var client = new AceStepClient(Base, null, server);

        var status = await client.QueryAsync("task-1", CancellationToken.None);

        Assert.Equal(MusicJobState.Failed, status.State);
        Assert.Equal("CUDA out of memory", status.Error);
    }

    [Fact]
    public async Task Query_AnIdTheServerDoesNotKnow_IsLost()
    {
        // The real server answers "status 0, result []" for ever about a job it forgot.
        var server = new FakeAceStepServer();
        server.QueryOverrides.Enqueue(FakeAceStepServer.Lost);
        using var client = new AceStepClient(Base, null, server);

        var status = await client.QueryAsync("task-gone", CancellationToken.None);

        Assert.Equal(MusicJobState.Lost, status.State);
    }

    [Fact]
    public async Task AnEnvelopeError_IsARefusal()
    {
        var server = new FakeAceStepServer();
        server.QueryOverrides.Enqueue(_ => FakeAceStepServer.Json(new JsonObject { ["data"] = null, ["code"] = 400, ["error"] = "bad task id list" }));
        using var client = new AceStepClient(Base, null, server);

        var ex = await Assert.ThrowsAsync<MusicServerException>(() => client.QueryAsync("x", CancellationToken.None));
        Assert.Contains("bad task id list", ex.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    [InlineData(HttpStatusCode.BadGateway, true)]
    [InlineData(HttpStatusCode.BadRequest, false)]
    [InlineData(HttpStatusCode.Unauthorized, false)]
    public async Task GatewayErrors_AreConnectionProblems_OthersAreRefusals(HttpStatusCode code, bool connectionProblem)
    {
        var server = new FakeAceStepServer();
        server.QueryOverrides.Enqueue(_ => new HttpResponseMessage(code) { Content = new StringContent("nope") });
        using var client = new AceStepClient(Base, null, server);

        var ex = await Record.ExceptionAsync(() => client.QueryAsync("x", CancellationToken.None));

        Assert.NotNull(ex);
        Assert.Equal(connectionProblem, ex is HttpRequestException);
        Assert.Equal(!connectionProblem, ex is MusicServerException);
    }

    [Fact]
    public async Task Health_IsNullWhenNothingAnswers()
    {
        var server = new FakeAceStepServer { Healthy = false };
        using var client = new AceStepClient(Base, null, server);

        Assert.Null(await client.GetHealthAsync(CancellationToken.None));
    }

    [Fact]
    public void FileUrls_StayUnderAProxyPrefix()
    {
        using var client = new AceStepClient(new Uri("https://relay.example/ace/"));

        var uri = client.ResolveFileUri("/v1/audio?path=%2Ftmp%2Fa.mp3");

        Assert.Equal("https://relay.example/ace/v1/audio?path=%2Ftmp%2Fa.mp3", uri.AbsoluteUri);
    }
}
