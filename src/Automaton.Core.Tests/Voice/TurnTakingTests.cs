using System.Diagnostics;
using System.Text.Json;
using Automaton.Core.Voice;
using Xunit;
using Xunit.Abstractions;

namespace Automaton.Core.Tests.Voice;

/// <summary>
/// Phase 3 (LIVEVOICE.md §2.2, §2.3): Silero VAD, Whisper log-mel and Smart Turn against the
/// upstream Python reference (Fixtures/, made by WhisperFeatureExtractor and onnxruntime), and the
/// turn-taking logic on its own and end to end.
/// </summary>
public sealed class TurnTakingTests
{
    private static readonly string Fixtures = Path.Combine(AppContext.BaseDirectory, "Voice", "Fixtures");
    private readonly ITestOutputHelper _output;

    public TurnTakingTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private static float[] ReadWav(string name)
    {
        var bytes = File.ReadAllBytes(Path.Combine(Fixtures, name));
        var data = 12;
        while (!(bytes[data] == 'd' && bytes[data + 1] == 'a' && bytes[data + 2] == 't' && bytes[data + 3] == 'a'))
        {
            data += 8 + BitConverter.ToInt32(bytes, data + 4);
        }

        var length = BitConverter.ToInt32(bytes, data + 4);
        var samples = new float[length / 2];
        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] = BitConverter.ToInt16(bytes, data + 8 + i * 2) / 32768f;
        }

        return samples;
    }

    private static float[] ReadFeatures(string name)
    {
        var bytes = File.ReadAllBytes(Path.Combine(Fixtures, name));
        var values = new float[bytes.Length / 4];
        Buffer.BlockCopy(bytes, 0, values, 0, bytes.Length);
        return values;
    }

    private static JsonElement Reference() =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(Fixtures, "reference.json"))).RootElement;

    [Theory]
    [InlineData("turn-complete.wav", "features-complete.f32")]
    [InlineData("turn-cut.wav", "features-cut.f32")]
    public void LogMel_MatchesWhisperFeatureExtractor(string wav, string features)
    {
        using var turn = new SmartTurnDetector();
        var expected = ReadFeatures(features);

        var stopwatch = Stopwatch.StartNew();
        var actual = turn.Features(ReadWav(wav));
        stopwatch.Stop();

        Assert.Equal(expected.Length, actual.Length);
        var worst = 0.0;
        for (var i = 0; i < expected.Length; i++)
        {
            worst = Math.Max(worst, Math.Abs(expected[i] - actual[i]));
        }

        _output.WriteLine($"{wav}: max |C# - Python| = {worst:0.000000} over {expected.Length} values, {stopwatch.ElapsedMilliseconds} ms");
        Assert.True(worst < 2e-3, $"features differ by up to {worst}");
    }

    [Theory]
    [InlineData("turn-complete.wav", "smartturn_complete")]
    [InlineData("turn-cut.wav", "smartturn_cut")]
    public void SmartTurn_MatchesThePythonReference(string wav, string key)
    {
        using var turn = new SmartTurnDetector();
        var expected = Reference().GetProperty(key).GetSingle();

        var stopwatch = Stopwatch.StartNew();
        var probability = turn.Predict(ReadWav(wav));
        stopwatch.Stop();

        _output.WriteLine($"{wav}: p = {probability:0.0000} (Python {expected:0.0000}), {stopwatch.ElapsedMilliseconds} ms");
        Assert.InRange(probability, expected - 0.02f, expected + 0.02f);
    }

    [Fact]
    public void SmartTurn_IsQuickOnceWarm()
    {
        using var turn = new SmartTurnDetector();
        var audio = ReadWav("turn-complete.wav");
        turn.Predict(audio);

        var times = new List<long>();
        for (var i = 0; i < 5; i++)
        {
            var stopwatch = Stopwatch.StartNew();
            turn.Predict(audio);
            times.Add(stopwatch.ElapsedMilliseconds);
        }

        _output.WriteLine($"Smart Turn warm: {string.Join(", ", times)} ms");
        Assert.True(times.Min() < 150, $"Smart Turn takes {times.Min()} ms at best");
    }

    [Fact]
    public void SmartTurn_HearsAFinishedTurnAndAnUnfinishedOne()
    {
        using var turn = new SmartTurnDetector();

        Assert.True(turn.Predict(ReadWav("turn-complete.wav")) > 0.5f);
        Assert.True(turn.Predict(ReadWav("turn-cut.wav")) < 0.5f);
    }

    [Fact]
    public void Silero_MatchesThePythonReference_ChunkByChunk()
    {
        using var vad = new SileroVad();
        var expected = Reference().GetProperty("silero").EnumerateArray().Select(e => e.GetSingle()).ToArray();
        var audio = ReadWav("turn-complete.wav");

        var worst = 0f;
        for (var i = 0; i < expected.Length; i++)
        {
            var p = vad.Process(audio.AsSpan(i * SileroVad.ChunkSamples, SileroVad.ChunkSamples));
            worst = Math.Max(worst, Math.Abs(p - expected[i]));
        }

        _output.WriteLine($"silero: {expected.Length} chunks, max |C# - Python| = {worst:0.000000}");
        Assert.True(worst < 1e-3, $"Silero differs by up to {worst}");
    }

    [Fact]
    public void SpeechDetector_NeedsSustainedSpeech_AndAHangover()
    {
        var detector = new SpeechDetector();

        // A single loud chunk is a click, not speech.
        Assert.Equal(SpeechEvent.None, detector.Push(0.9f, 32));
        Assert.Equal(SpeechEvent.None, detector.Push(0.1f, 32));
        Assert.False(detector.InSpeech);

        Assert.Equal(SpeechEvent.None, detector.Push(0.9f, 32));
        Assert.Equal(SpeechEvent.None, detector.Push(0.9f, 32));
        Assert.Equal(SpeechEvent.Started, detector.Push(0.9f, 32));

        // Between the two thresholds is neither: it does not end speech.
        for (var i = 0; i < 20; i++)
        {
            Assert.Equal(SpeechEvent.None, detector.Push(0.4f, 32));
        }

        // Silence must last the hangover (200 ms = 7 chunks of 32 ms).
        for (var i = 0; i < 6; i++)
        {
            Assert.Equal(SpeechEvent.None, detector.Push(0.1f, 32));
        }

        Assert.Equal(SpeechEvent.Ended, detector.Push(0.1f, 32));
        Assert.False(detector.InSpeech);
    }

    private static float[] Chunk(float value = 0.1f) => Enumerable.Repeat(value, 512).ToArray();

    /// <summary>The fake turns here are a few chunks long; the short-turn wait has its own test.</summary>
    private static readonly TurnTakerOptions NoShortTurnRule = new() { ShortTurnMs = 0 };

    [Fact]
    public void AShortTurn_IsOnlyJudgedAfterALongerPause()
    {
        // "Hey Automaton," then a breath: Smart Turn would call it finished, so it must wait.
        var asked = 0;
        var taker = new TurnTaker(_ => { asked++; return 0.9f; });
        taker.Push(Chunk(), SpeechEvent.Started, true);
        taker.Push(Chunk(), SpeechEvent.None, true);

        CompletedTurn? turn = null;
        var pauseMs = 0;
        while (turn == null && pauseMs < 2000)
        {
            turn = taker.Push(Chunk(0), pauseMs == 0 ? SpeechEvent.Ended : SpeechEvent.None, false);
            pauseMs += 32;
        }

        Assert.Equal(TurnEndReason.Complete, turn!.Reason);
        Assert.Equal(1, asked);
        Assert.InRange(pauseMs, 400, 432);
    }

    [Fact]
    public void AShortTurn_ThatCarriesOn_IsNotCutOff()
    {
        var asked = 0;
        var taker = new TurnTaker(_ => { asked++; return 0.9f; });
        taker.Push(Chunk(), SpeechEvent.Started, true);
        Assert.Null(taker.Push(Chunk(0), SpeechEvent.Ended, false));
        for (var i = 0; i < 9; i++)
        {
            Assert.Null(taker.Push(Chunk(0), SpeechEvent.None, false));
        }

        // Talking again 320 ms into the pause: never asked, still one turn.
        Assert.Null(taker.Push(Chunk(), SpeechEvent.Started, true));
        Assert.Equal(0, asked);
        Assert.True(taker.InTurn);
    }

    [Fact]
    public void TurnTaker_EndsAtAPause_WhenTheTurnSoundsFinished()
    {
        var asked = 0;
        var taker = new TurnTaker(_ => { asked++; return 0.9f; }, NoShortTurnRule);

        Assert.Null(taker.Push(Chunk(), SpeechEvent.None, false));
        Assert.Null(taker.Push(Chunk(), SpeechEvent.Started, true));
        Assert.Null(taker.Push(Chunk(), SpeechEvent.None, true));
        var turn = taker.Push(Chunk(), SpeechEvent.Ended, false);

        Assert.NotNull(turn);
        Assert.Equal(TurnEndReason.Complete, turn!.Reason);
        Assert.Equal(1, asked);
        Assert.Equal(0.9f, turn.Probability);
        Assert.False(taker.InTurn);
    }

    [Fact]
    public void TurnTaker_WaitsOutAnUnfinishedPause_ThenTimesOut()
    {
        var asked = 0;
        var taker = new TurnTaker(_ => { asked++; return 0.1f; }, new TurnTakerOptions { TimeoutMs = 1500 });
        taker.Push(Chunk(), SpeechEvent.Started, true);
        taker.Push(Chunk(), SpeechEvent.None, true);

        CompletedTurn? turn = null;
        var pauseChunks = 0;
        while (turn == null && pauseChunks < 100)
        {
            turn = taker.Push(Chunk(0), pauseChunks == 0 ? SpeechEvent.Ended : SpeechEvent.None, false);
            pauseChunks++;
        }

        Assert.Equal(TurnEndReason.Timeout, turn!.Reason);
        Assert.Equal(1, asked);
        Assert.InRange(pauseChunks * 32, 1500, 1532);
    }

    [Fact]
    public void TurnTaker_SpeechAfterAPause_ContinuesTheTurn_AndIsAskedAgain()
    {
        var answers = new Queue<float>([0.1f, 0.8f]);
        var taker = new TurnTaker(_ => answers.Dequeue(), NoShortTurnRule);
        taker.Push(Chunk(), SpeechEvent.Started, true);
        Assert.Null(taker.Push(Chunk(), SpeechEvent.Ended, false));
        Assert.Null(taker.Push(Chunk(), SpeechEvent.None, false));

        // "...and then" - speaking again.
        Assert.Null(taker.Push(Chunk(), SpeechEvent.Started, true));
        Assert.Null(taker.Push(Chunk(), SpeechEvent.None, true));
        var turn = taker.Push(Chunk(), SpeechEvent.Ended, false);

        Assert.Equal(TurnEndReason.Complete, turn!.Reason);
        Assert.Empty(answers);
    }

    [Fact]
    public void TurnTaker_KeepsThePreRoll()
    {
        var taker = new TurnTaker(_ => 1f, new TurnTakerOptions { PreRollMs = 64, ShortTurnMs = 0 });
        taker.Push(Chunk(0.01f), SpeechEvent.None, false);
        taker.Push(Chunk(0.02f), SpeechEvent.None, false);
        taker.Push(Chunk(0.03f), SpeechEvent.None, false);
        taker.Push(Chunk(0.04f), SpeechEvent.Started, true);
        var turn = taker.Push(Chunk(0.05f), SpeechEvent.Ended, false)!;

        // 64 ms of pre-roll is two 32 ms chunks: the two before speech, then the rest of the turn.
        Assert.Equal(new[] { 0.03f, 0.04f, 0.05f }, turn.Audio.Where((_, i) => i % 512 == 0));
    }

    [Theory]
    [InlineData("turn-complete.wav", TurnEndReason.Complete, 150, 450)]
    [InlineData("turn-cut.wav", TurnEndReason.Timeout, 1600, 1900)]
    public void TheWholeChain_OnRealSpeech(string wav, TurnEndReason reason, int minAfterSpeechMs, int maxAfterSpeechMs)
    {
        int lastSpeechMs;
        using var vad = new SileroVad();
        using var turnModel = new SmartTurnDetector();
        var detector = new SpeechDetector();
        var taker = new TurnTaker(audio => turnModel.Predict(audio));
        var speech = ReadWav(wav);

        // The clip, then 3 s of quiet room.
        var random = new Random(1);
        var stream = speech.Concat(Enumerable.Range(0, 16000 * 3).Select(_ => (float)((random.NextDouble() - 0.5) * 0.001))).ToArray();
        // The clip ends in trailing silence, so measure from the last chunk Silero calls speech.
        using (var probe = new SileroVad())
        {
            var last = 0;
            for (var start = 0; start + SileroVad.ChunkSamples <= speech.Length; start += SileroVad.ChunkSamples)
            {
                if (probe.Process(speech.AsSpan(start, SileroVad.ChunkSamples)) > 0.5f)
                {
                    last = start + SileroVad.ChunkSamples;
                }
            }

            lastSpeechMs = last * 1000 / 16000;
        }

        CompletedTurn? turn = null;
        var endedAtMs = 0;
        for (var start = 0; start + SileroVad.ChunkSamples <= stream.Length && turn == null; start += SileroVad.ChunkSamples)
        {
            var chunk = stream.AsSpan(start, SileroVad.ChunkSamples);
            var p = vad.Process(chunk);
            var speechEvent = detector.Push(p, 32);
            turn = taker.Push(chunk, speechEvent, detector.InSpeech);
            endedAtMs = (start + SileroVad.ChunkSamples) * 1000 / 16000;
        }

        Assert.NotNull(turn);
        var after = endedAtMs - lastSpeechMs;
        _output.WriteLine($"{wav}: last speech at {lastSpeechMs} ms; ended {turn!.Reason} at {endedAtMs} ms = {after} ms later, p={turn.Probability:0.00}, turn {turn.Audio.Length * 1000 / 16000} ms");
        Assert.Equal(reason, turn.Reason);
        Assert.InRange(after, minAfterSpeechMs, maxAfterSpeechMs);
    }
}
