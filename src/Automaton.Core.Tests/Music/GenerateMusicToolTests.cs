using Automaton.AI.Interfaces;
using Automaton.AI.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Music;
using Automaton.Core.Services;
using Automaton.Core.Streaming;
using Automaton.Tools.Models;
using Automaton.Tools.Tools;
using Xunit;

namespace Automaton.Core.Tests.Music;

/// <summary>The generate_music tool, its gating, and the tool_progress channel (MUSIC.md §4).</summary>
public sealed class GenerateMusicToolTests
{
    [Fact]
    public void BuildRequest_ClampsWhatTheModelAsksFor()
    {
        var request = GenerateMusicTool.BuildRequest(
            new GenerateMusicToolParameters
            {
                Prompt = " lo-fi ",
                DurationSeconds = 5,
                Bpm = 999,
                Variations = 12,
                Seed = -3
            },
            new MusicConfig { Thinking = false, InferenceSteps = 0, Model = "acestep-v15-turbo" },
            new ToolContext { SessionId = "s1", ProjectName = "Automaton" });

        Assert.Equal("lo-fi", request.Prompt);
        Assert.Equal(MusicRequest.MinDurationSeconds, request.DurationSeconds);
        Assert.Equal(300, request.Bpm);
        Assert.Equal(MusicRequest.MaxVariations, request.Variations);
        Assert.Null(request.Seed);
        Assert.False(request.Thinking);
        Assert.Equal(MusicConfig.DefaultInferenceSteps, request.InferenceSteps);
        Assert.Equal("acestep-v15-turbo", request.Model);
        Assert.Equal("Automaton (s1)", request.SourceChat);
    }

    [Fact]
    public void DescribeResult_SummarisesForTheModel_AndEndsWithSongLines()
    {
        var songs = new[]
        {
            new MusicSong
            {
                FilePath = @"C:\m\a.mp3",
                HasSidecar = true,
                Info = new MusicSongInfo { Title = "Night Shift", DurationSeconds = 123, Bpm = 120, Key = "C Major", TimeSignature = "4", Lyrics = "[Verse] x" }
            },
            new MusicSong
            {
                FilePath = @"C:\m\b.mp3",
                HasSidecar = true,
                Info = new MusicSongInfo { Title = "Night Shift", Lyrics = "" }
            }
        };

        var text = GenerateMusicTool.DescribeResult(
            new MusicGenerationResult { Songs = songs, Elapsed = TimeSpan.FromSeconds(95), Resubmissions = 1 },
            @"C:\m");

        Assert.StartsWith("Made 2 songs in 1:35.", text);
        Assert.Contains("2:03, 120 BPM, C Major, 4/4, with vocals", text);
        Assert.Contains("instrumental", text);
        Assert.Contains("restarted", text);
        Assert.Equal(new[] { @"C:\m\a.mp3", @"C:\m\b.mp3" }, MusicToolOutput.ReadSongPaths(text));
    }

    [Fact]
    public async Task TurnedOff_TheToolRefuses()
    {
        var tool = new GenerateMusicTool(new StubConfigService(new AppConfig()));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            tool.ExecuteAsync("{\"prompt\":\"jazz\"}", new ToolContext()));

        Assert.Contains("Music is turned off", ex.Message);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task TheToolIsOffered_OnlyWhenMusicIsOn(bool enabled, bool offered)
    {
        var registry = new ToolRegistry();
        await registry.RegisterAsync(new GenerateMusicTool(new StubConfigService(new AppConfig())));
        await registry.RegisterAsync(new MusicControlTool(new StubConfigService(new AppConfig())));
        await registry.RegisterAsync(new ProgressTool());
        var appConfig = new AppConfig { Music = new MusicConfig { Enabled = enabled } };
        var processor = new ConversationTurnProcessor(new NoProvider(), registry, new LlmConfig { Model = "m", MaxTokens = 1024 }, appConfig);

        var schemas = await processor.BuildRequestToolSchemasAsync(new ToolContext(), null);

        Assert.Equal(offered, schemas.ContainsKey(MusicToolOutput.ToolId));
        Assert.Equal(offered, schemas.ContainsKey(MusicToolOutput.ControlToolId));
        Assert.True(schemas.ContainsKey("progress_probe"));
    }

    [Fact]
    public async Task TheToolIsOffered_WhenMusicIsTurnedOnAfterTheProcessStarted()
    {
        // A chat host takes its AppConfig once, at startup. Turning Music (or Offer to chats on the
        // Images page) on later must still reach its next turn, so the gate reads the live config.
        var registry = new ToolRegistry();
        await registry.RegisterAsync(new GenerateMusicTool(new StubConfigService(new AppConfig())));
        var startup = new AppConfig { Music = new MusicConfig { Enabled = false } };
        var live = new StubConfigService(new AppConfig { Music = new MusicConfig { Enabled = true } });
        var processor = new ConversationTurnProcessor(new NoProvider(), registry, new LlmConfig { Model = "m", MaxTokens = 1024 }, startup, live);

        var schemas = await processor.BuildRequestToolSchemasAsync(new ToolContext(), null);

        Assert.True(schemas.ContainsKey(MusicToolOutput.ToolId));
    }

    [Fact]
    public async Task ToolProgress_ReachesTheHook_AndIsClearedAfterwards()
    {
        var registry = new ToolRegistry();
        var probe = new ProgressTool();
        await registry.RegisterAsync(probe);
        var provider = new OneToolCallProvider("progress_probe");
        var processor = new ConversationTurnProcessor(provider, registry, new LlmConfig { Model = "m", MaxTokens = 1024 }, new AppConfig());
        var reported = new List<(string Tool, string Text)>();
        var context = new ToolContext
        {
            SessionId = "chat",
            Messages = new List<Message>
            {
                new() { Id = "s", Role = "system", Content = "sys" },
                new() { Id = "u", Role = "user", Content = "go" }
            }
        };

        await processor.ProcessAsync(context, new ConversationTurnProcessorHooks
        {
            OnToolProgress = (call, text) => reported.Add((call.Tool, text))
        });

        Assert.Equal(new[] { ("progress_probe", "half way"), ("progress_probe", "done") }, reported);
        Assert.Null(context.ProgressCallback);
    }

    private sealed class ProgressTool : ITool
    {
        public string Id => "progress_probe";
        public string Description => "reports progress";
        public JsonSchema Parameters { get; } = new() { Type = "object" };

        public Task<ToolResult> ExecuteAsync(string args, ToolContext context)
        {
            context.ProgressCallback?.Invoke("half way");
            context.ProgressCallback?.Invoke("done");
            return Task.FromResult(new ToolResult { Title = "ok", Output = "ok" });
        }
    }

    /// <summary>Asks for one tool call, then answers in text.</summary>
    private sealed class OneToolCallProvider : IAIProvider
    {
        private readonly string _tool;
        private int _calls;

        public OneToolCallProvider(string tool)
        {
            _tool = tool;
        }

        public string Id => "one-call";

        public Task<AIResponse> GenerateResponseAsync(
            List<Message> messages,
            Dictionary<string, JsonSchema> tools,
            string model,
            double? temperature = null,
            int? maxTokens = null,
            CancellationToken cancellationToken = default,
            Action<string>? textDeltaCallback = null,
            RawStreamRecorder? rawStreamRecorder = null)
        {
            _calls++;
            if (_calls == 1)
            {
                return Task.FromResult(new AIResponse
                {
                    FinishReason = "tool_calls",
                    ToolCalls = new List<ToolCallRequest> { new() { Id = "c1", Tool = _tool, Arguments = "{}" } }
                });
            }

            return Task.FromResult(new AIResponse { Text = "Finished.", FinishReason = "stop" });
        }
    }

    private sealed class NoProvider : IAIProvider
    {
        public string Id => "none";

        public Task<AIResponse> GenerateResponseAsync(
            List<Message> messages,
            Dictionary<string, JsonSchema> tools,
            string model,
            double? temperature = null,
            int? maxTokens = null,
            CancellationToken cancellationToken = default,
            Action<string>? textDeltaCallback = null,
            RawStreamRecorder? rawStreamRecorder = null) =>
            throw new InvalidOperationException("not used");
    }

    private sealed class StubConfigService : IConfigService
    {
        private readonly AppConfig _config;

        public StubConfigService(AppConfig config)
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
