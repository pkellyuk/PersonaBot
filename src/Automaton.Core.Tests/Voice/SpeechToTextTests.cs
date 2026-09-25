using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using Automaton.Core.Services;
using Automaton.Core.Voice;
using Xunit;

namespace Automaton.Core.Tests.Voice;

/// <summary>Phase 4 (LIVEVOICE.md §2.4): the speech-to-text clients, GPU placement and the server plan.</summary>
public sealed class SpeechToTextTests
{
    /// <summary>
    /// A stand-in for NeMo-Speech.cpp's realtime socket: sends session.created, records the session
    /// settings and the audio, streams two partials as audio arrives, and the final after commit.
    /// </summary>
    private sealed class FakeRealtimeServer : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Task _loop;

        public FakeRealtimeServer(string finalText, bool completeBeforeCommit = false)
        {
            Port = FreePort();
            _listener.Prefixes.Add($"http://localhost:{Port}/");
            _listener.Start();
            _loop = Task.Run(() => ServeAsync(finalText, completeBeforeCommit));
        }

        public int Port { get; }
        public JsonObject? Session { get; private set; }
        public int AudioBytes { get; private set; }
        public bool Committed { get; private set; }

        private async Task ServeAsync(string finalText, bool completeBeforeCommit)
        {
            var context = await _listener.GetContextAsync();
            var ws = (await context.AcceptWebSocketAsync(null)).WebSocket;
            await Send(ws, new JsonObject { ["type"] = "session.created" });
            var buffer = new byte[65536];
            var words = finalText.Split(' ');
            var sentPartials = 0;
            while (ws.State == WebSocketState.Open)
            {
                WebSocketReceiveResult result;
                try
                {
                    result = await ws.ReceiveAsync(buffer, CancellationToken.None);
                }
                catch (WebSocketException)
                {
                    break;
                }

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }

                if (result.MessageType == WebSocketMessageType.Binary)
                {
                    AudioBytes += result.Count;
                    if (sentPartials < 2)
                    {
                        await Send(ws, new JsonObject { ["type"] = "conversation.item.input_audio_transcription.delta", ["delta"] = (sentPartials == 0 ? "" : " ") + words[sentPartials] });
                        sentPartials++;
                        if (sentPartials == 2 && completeBeforeCommit)
                        {
                            // The server's own endpointing firing mid-turn.
                            await Send(ws, new JsonObject { ["type"] = "conversation.item.input_audio_transcription.completed", ["transcript"] = words[0] + " " + words[1] });
                        }
                    }

                    continue;
                }

                var message = JsonNode.Parse(Encoding.UTF8.GetString(buffer, 0, result.Count))!.AsObject();
                if (message["type"]!.GetValue<string>() == "session.update")
                {
                    Session = message["session"]!.AsObject();
                }
                else if (message["type"]!.GetValue<string>() == "input_audio_buffer.commit")
                {
                    Committed = true;
                    await Send(ws, new JsonObject { ["type"] = "input_audio_buffer.committed" });
                    var rest = completeBeforeCommit ? string.Join(' ', words.Skip(2)) : finalText;
                    await Send(ws, new JsonObject { ["type"] = "conversation.item.input_audio_transcription.completed", ["transcript"] = rest });
                }
            }
        }

        private static Task Send(WebSocket ws, JsonObject message) =>
            ws.SendAsync(Encoding.UTF8.GetBytes(message.ToJsonString()), WebSocketMessageType.Text, true, CancellationToken.None);

        private static int FreePort()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            return port;
        }

        public async ValueTask DisposeAsync()
        {
            _listener.Stop();
            try
            {
                await _loop.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception)
            {
            }

            _listener.Close();
        }
    }

    private static float[] Tone(int samples) =>
        Enumerable.Range(0, samples).Select(i => (float)Math.Sin(i * 0.05) * 0.3f).ToArray();

    [Fact]
    public async Task Nemotron_StreamsAudio_ShowsPartials_AndReturnsTheFinalAfterCommit()
    {
        await using var server = new FakeRealtimeServer("check the music server");
        await using var stt = new NemoRealtimeSpeechToText(new Uri($"ws://localhost:{server.Port}/"));
        var partials = new List<string>();
        stt.Partial += text => { lock (partials) { partials.Add(text); } };

        await stt.StartTurnAsync(CancellationToken.None);
        for (var i = 0; i < 5; i++)
        {
            stt.PushAudio(Tone(1600));
            await Task.Delay(20);
        }

        var final = await stt.FinishTurnAsync(CancellationToken.None);

        Assert.Equal("check the music server", final);
        Assert.True(server.Committed);
        Assert.Equal(5 * 1600 * 2, server.AudioBytes);
        Assert.Equal(16000, server.Session!["sample_rate"]!.GetValue<int>());
        Assert.True(server.Session!["endpointing_ms"]!.GetValue<int>() >= 60_000, "the server's own endpointing must not end turns");
        lock (partials)
        {
            Assert.Equal(new[] { "check", "check the" }, partials);
        }
    }

    [Fact]
    public async Task Nemotron_AFinalBeforeTheCommit_IsKeptAndJoined()
    {
        await using var server = new FakeRealtimeServer("check the music server", completeBeforeCommit: true);
        await using var stt = new NemoRealtimeSpeechToText(new Uri($"ws://localhost:{server.Port}/"));

        await stt.StartTurnAsync(CancellationToken.None);
        for (var i = 0; i < 4; i++)
        {
            stt.PushAudio(Tone(1600));
            await Task.Delay(20);
        }

        Assert.Equal("check the music server", await stt.FinishTurnAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Whisper_SendsTheTurnAsAWav_AndReadsTheText()
    {
        var handler = new RecordingHandler("{\"text\":\" make it jazzy \"}");
        await using var stt = new WhisperSegmentSpeechToText(new Uri("http://127.0.0.1:8081/"), handler);

        await stt.StartTurnAsync(CancellationToken.None);
        stt.PushAudio(Tone(8000));
        stt.PushAudio(Tone(8000));
        var text = await stt.FinishTurnAsync(CancellationToken.None);

        Assert.Equal("make it jazzy", text);
        Assert.Equal("http://127.0.0.1:8081/inference", handler.Uri!.ToString());
        Assert.Contains("name=file", handler.Body);
        Assert.Contains("RIFF", handler.Body);
        Assert.True(handler.BodyLength > 16000 * 2 + 44, "one second of 16-bit audio, its WAV header and the form");
    }

    [Fact]
    public void AWav_HasTheRightHeader()
    {
        var wav = WhisperSegmentSpeechToText.ToWav(Tone(16000));

        Assert.Equal("RIFF", Encoding.ASCII.GetString(wav, 0, 4));
        Assert.Equal(16000, BitConverter.ToInt32(wav, 24));
        Assert.Equal(16, BitConverter.ToInt16(wav, 34));
        Assert.Equal(32000, BitConverter.ToInt32(wav, 40));
        Assert.Equal(44 + 32000, wav.Length);
    }

    [Fact]
    public void Gpus_AreParsed_AndTheRoomiestCardIsChosen()
    {
        var gpus = GpuPlacement.Parse("0, NVIDIA GeForce RTX 3090, 1586, 24576\n1, NVIDIA GeForce RTX 3060, 2287, 12288\n");

        Assert.Equal(2, gpus.Count);
        Assert.Equal(new GpuInfo(1, "NVIDIA GeForce RTX 3060", 2287, 12288), gpus[1]);
        Assert.Equal("cuda:1", GpuPlacement.Choose("auto", 1800, gpus));
        Assert.Equal("cpu", GpuPlacement.Choose("auto", 4000, gpus));
        Assert.Equal("cuda:0", GpuPlacement.Choose("cuda:0", 4000, gpus));
        Assert.Equal("cpu", GpuPlacement.Choose("auto", 100, []));
    }

    [Fact]
    public void ThePlan_ServesTheModelOnTheChosenCard()
    {
        using var folder = new Music.TempFolder();
        Directory.CreateDirectory(Path.Combine(folder.Path, "bin"));
        File.WriteAllText(Path.Combine(folder.Path, "bin", "nemo-speech.exe"), "");
        var config = new LiveVoiceConfig { SttFolder = folder.Path, SttPort = 8099 };

        var plan = SpeechToTextServer.Plan(config, "cuda:1", out var problem)!;

        Assert.Equal(string.Empty, problem);
        Assert.Equal(new[] { "serve", "--asr-model", "nemotron-en", "--device", "cuda:1", "--host", "127.0.0.1", "--port", "8099", "--no-ui" }, plan.Arguments);
        Assert.Equal("PCI_BUS_ID", plan.Environment["CUDA_DEVICE_ORDER"]);
        Assert.Equal(8099, plan.Port);
    }

    [Fact]
    public void ThePlan_SaysWhereNeMoIsMissing()
    {
        var plan = SpeechToTextServer.Plan(new LiveVoiceConfig { SttFolder = @"C:\nowhere\nemo" }, "cpu", out var problem);

        Assert.Null(plan);
        Assert.Contains(@"C:\nowhere\nemo\bin\nemo-speech.exe", problem);
    }

    [Fact]
    public void SttSettings_Default()
    {
        var config = new LiveVoiceConfig();

        Assert.Equal(("nemotron", 8084, "nemotron-en", "auto"), (config.SttProvider, config.SttPort, config.SttModel, config.SttDevice));
        Assert.False(config.UsesWhisper);
        Assert.EndsWith(Path.Combine("dev", "nemo-speech"), config.ResolveSttFolder());
        Assert.True(new LiveVoiceConfig { SttProvider = "Whisper" }.UsesWhisper);
    }

    [Fact]
    public void DetachedServer_CommandLine_IsSharedWithMusic()
    {
        var plan = new DetachedServerPlan
        {
            Executable = @"C:\nemo speech\bin\nemo-speech.exe",
            Arguments = ["serve", "--port", "8084"],
            Environment = new Dictionary<string, string> { ["CUDA_DEVICE_ORDER"] = "PCI_BUS_ID" }
        };

        Assert.Equal(
            "/d /s /c \"set \"CUDA_DEVICE_ORDER=PCI_BUS_ID\"&& \"C:\\nemo speech\\bin\\nemo-speech.exe\" serve --port 8084 > C:\\x\\server.log 2>&1\"",
            DetachedServer.BuildCommandLine(plan, @"C:\x\server.log"));
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly string _response;

        public RecordingHandler(string response)
        {
            _response = response;
        }

        public Uri? Uri { get; private set; }
        public string Body { get; private set; } = string.Empty;
        public int BodyLength { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uri = request.RequestUri;
            var bytes = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
            BodyLength = bytes.Length;
            Body = Encoding.Latin1.GetString(bytes);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(_response, Encoding.UTF8, "application/json") };
        }
    }
}
