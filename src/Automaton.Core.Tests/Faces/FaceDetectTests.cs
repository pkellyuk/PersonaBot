using Automaton.AI.Interfaces;
using Automaton.AI.Services;
using Automaton.Core.Faces;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Streaming;
using Automaton.Tools.Models;
using Automaton.Tools.Tools;
using Xunit;

namespace Automaton.Core.Tests.Faces;

/// <summary>The face server's launch plan, the face_detect tool's gating, and how detections are reported (FACEUI.md).</summary>
public sealed class FaceDetectTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "automaton-face-tests-" + Guid.NewGuid().ToString("N"));

    public FaceDetectTests()
    {
        Directory.CreateDirectory(_folder);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
            // A leftover temp folder is harmless.
        }
    }

    private FaceDetectConfig ConfigWithFolder(bool withModel = true, bool withPython = true)
    {
        if (withModel)
        {
            File.WriteAllText(Path.Combine(_folder, "yolo26s.pt"), "not a real model");
        }

        var python = Path.Combine(_folder, "python.exe");
        if (withPython)
        {
            File.WriteAllText(python, string.Empty);
        }

        return new FaceDetectConfig
        {
            Folder = _folder,
            PythonPath = python,
            CameraIndex = 2,
            YoloDevice = "cuda:0",
            FaceGpu = -1,
            MatchThreshold = 0.42
        };
    }

    [Fact]
    public void ThePlan_RunsTheShippedScript_WithEverySetting()
    {
        var plan = FaceServerLauncher.Plan(ConfigWithFolder(), out var problem);

        Assert.NotNull(plan);
        Assert.Equal(string.Empty, problem);
        Assert.True(File.Exists(FaceServerLauncher.ScriptPath), $"face_server.py should be copied beside the build: {FaceServerLauncher.ScriptPath}");
        Assert.Equal(Path.Combine(_folder, "python.exe"), plan!.Executable);
        Assert.Equal(_folder, plan.WorkingDirectory);
        Assert.Equal(8095, plan.Port);
        var args = plan.Arguments.ToList();
        Assert.Equal(FaceServerLauncher.ScriptPath, args[1]);
        Assert.Equal("2", args[args.IndexOf("--camera") + 1]);
        Assert.Equal("cuda:0", args[args.IndexOf("--yolo-device") + 1]);
        Assert.Equal("-1", args[args.IndexOf("--face-ctx") + 1]);
        Assert.Equal("0.42", args[args.IndexOf("--threshold") + 1]);
        Assert.Equal(Path.Combine(_folder, "known_people.json"), args[args.IndexOf("--db") + 1]);
        Assert.Equal("utf-8", plan.Environment["PYTHONIOENCODING"]);
    }

    [Fact]
    public void ThePlan_UsesTheDatabaseSetting_WhenThereIsOne()
    {
        var config = ConfigWithFolder();
        config.DatabasePath = Path.Combine(_folder, "elsewhere", "people.json");

        var plan = FaceServerLauncher.Plan(config, out _);

        var args = plan!.Arguments.ToList();
        Assert.Equal(config.DatabasePath, args[args.IndexOf("--db") + 1]);
    }

    [Fact]
    public void ThePlan_SaysWhy_WhenTheYoloModelIsMissing()
    {
        var plan = FaceServerLauncher.Plan(ConfigWithFolder(withModel: false), out var problem);

        Assert.Null(plan);
        Assert.Contains("yolo26s.pt", problem);
    }

    [Fact]
    public void ThePlan_SaysWhy_WhenPythonIsMissing()
    {
        var plan = FaceServerLauncher.Plan(ConfigWithFolder(withPython: false), out var problem);

        Assert.Null(plan);
        Assert.Contains("Python is not at", problem);
    }

    [Fact]
    public void ThePlan_RefusesAServerOnAnotherMachine()
    {
        var config = ConfigWithFolder();
        config.ServerUrl = "http://192.0.2.10:8095";

        var plan = FaceServerLauncher.Plan(config, out var problem);

        Assert.Null(plan);
        Assert.Contains("another machine", problem);
    }

    [Fact]
    public void AMalformedAddress_FallsBackToTheDefault()
    {
        var config = new FaceDetectConfig { ServerUrl = "not a url" };

        Assert.Equal(new Uri(FaceDetectConfig.DefaultServerUrl + "/"), config.ResolveServerUri());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task TheToolIsOffered_OnlyWhenOfferToChatsIsTicked(bool enabled, bool offered)
    {
        var appConfig = new AppConfig { FaceDetect = new FaceDetectConfig { Enabled = enabled } };
        var registry = new ToolRegistry();
        await registry.RegisterAsync(new FaceDetectTool(new StubConfigService(appConfig)));
        var processor = new ConversationTurnProcessor(new NoProvider(), registry, new LlmConfig { Model = "m", MaxTokens = 1024 }, appConfig);

        var schemas = await processor.BuildRequestToolSchemasAsync(new ToolContext(), null);

        Assert.Equal(offered, schemas.ContainsKey(FaceDetectToolInfo.ToolId));
    }

    [Fact]
    public async Task TheTool_RefusesWhenTurnedOff_AndSaysWhereToTurnItOn()
    {
        var tool = new FaceDetectTool(new StubConfigService(new AppConfig { FaceDetect = new FaceDetectConfig { Enabled = false } }));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            tool.ExecuteAsync("{\"action\":\"look\"}", new ToolContext()));

        Assert.Contains("Offer to chats", ex.Message);
    }

    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(true, false, true, false)]
    [InlineData(false, true, false, true)]
    [InlineData(true, true, true, true)]
    public async Task EachToolIsOffered_ByItsOwnTickbox(bool faces, bool camera, bool facesOffered, bool cameraOffered)
    {
        var appConfig = new AppConfig { FaceDetect = new FaceDetectConfig { Enabled = faces, CameraLookEnabled = camera } };
        var registry = new ToolRegistry();
        await registry.RegisterAsync(new FaceDetectTool(new StubConfigService(appConfig)));
        await registry.RegisterAsync(new CameraLookTool(new StubConfigService(appConfig)));
        var processor = new ConversationTurnProcessor(new NoProvider(), registry, new LlmConfig { Model = "m", MaxTokens = 1024 }, appConfig);

        var schemas = await processor.BuildRequestToolSchemasAsync(new ToolContext(), null);

        Assert.Equal(facesOffered, schemas.ContainsKey(FaceDetectToolInfo.ToolId));
        Assert.Equal(cameraOffered, schemas.ContainsKey(FaceDetectToolInfo.CameraToolId));
    }

    [Fact]
    public async Task CameraLook_RefusesWhenTurnedOff_AndSaysWhereToTurnItOn()
    {
        var tool = new CameraLookTool(new StubConfigService(new AppConfig { FaceDetect = new FaceDetectConfig { CameraLookEnabled = false } }));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => tool.ExecuteAsync("{}", new ToolContext()));

        Assert.Contains("Offer camera snapshots to chats", ex.Message);
    }

    [Fact]
    public void TheSnapshotHelper_IsCopiedBesideTheBuild()
    {
        Assert.True(File.Exists(CameraSnapshotService.HelperPath), CameraSnapshotService.HelperPath);
    }

    [Fact]
    public void Detections_AreReported_NamedLargestFirst_WithWhereTheyAre()
    {
        var detections = new FaceServerDetections
        {
            CameraRunning = false,
            PeopleSeen = 2,
            FrameSize = [1280, 720],
            Time = "2026-09-28T10:18:16",
            Faces =
            [
                new FaceServerFace { Box = [100, 300, 160, 380], Width = 60, Known = false, Similarity = 0.12 },
                new FaceServerFace { Box = [600, 300, 820, 560], Width = 220, Known = true, Name = "Operator", Similarity = 0.61 }
            ]
        };

        var text = FaceDetectTool.DescribeDetections(detections);
        var lines = text.Split('\n');

        Assert.Equal("2 people are in view.", lines[0].Trim());
        Assert.StartsWith("- Operator: recognised (similarity 0.61), face 220px wide, in the middle of the picture", lines[1].Trim());
        Assert.StartsWith("- Unknown face (closest registered match 0.12), 60px wide, on the left of the picture", lines[2].Trim());
        Assert.Contains("single frame, camera closed again", text);
    }

    [Fact]
    public void Detections_WithPeopleButNoFaces_SayNobodyCouldBeIdentified()
    {
        var text = FaceDetectTool.DescribeDetections(new FaceServerDetections { PeopleSeen = 1 });

        Assert.Contains("1 person is in view.", text);
        Assert.Contains("No faces are visible, so nobody could be identified.", text);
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
