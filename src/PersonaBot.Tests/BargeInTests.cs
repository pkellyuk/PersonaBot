using PersonaBot;
using PersonaBot.Voice;
using Xunit;

/// <summary>
/// Barge-in without the models: the FFT, the resampler, the echo canceller finding a delay the timestamps don't know
/// about and taking the echo out, and the decision that the person (not the bot's own echo) is talking. "Speech" here is
/// noise shaped into syllables; the speech detector is faked to say yes to anything above the room's hiss, as Silero
/// does for the bot's own echo, so only the echo logic decides. (personabot-voice --bargetest runs it with real voices.)
/// </summary>
public sealed class BargeInTests
{
    private const int Rate = EchoCanceller.Rate;

    /// <summary>Says "speech" for anything above the hiss, like Silero hearing the bot's own echo.</summary>
    private sealed class LoudIsSpeech : ISpeechDetector
    {
        public bool IsSpeech(float[] frame) => frame.Average(s => s * s) > 1e-6;

        public void Reset() { }
    }

    /// <summary>Speech-like noise: bursts of syllables (about 4 a second) with short gaps.</summary>
    private static float[] Talk(int seed, double seconds, float loudness)
    {
        var random = new Random(seed);
        var samples = new float[(int)(seconds * Rate)];
        double low = 0;
        for (var n = 0; n < samples.Length; n++)
        {
            var syllable = 0.5 + 0.5 * Math.Abs(Math.Sin(2 * Math.PI * 4.1 * n / Rate + seed));
            // A little low-passed, as voices are.
            low = low * 0.6 + (random.NextDouble() - 0.5) * 0.4;
            samples[n] = (float)(low * syllable * loudness * 4);
        }
        return samples;
    }

    [Fact]
    public void TheFftGoesThereAndBack()
    {
        var random = new Random(1);
        var re = Enumerable.Range(0, 1024).Select(_ => random.NextDouble()).ToArray();
        var im = new double[1024];
        var original = re.ToArray();
        Fft.Transform(re, im, inverse: false);
        Fft.Transform(re, im, inverse: true);
        for (var i = 0; i < re.Length; i++) Assert.Equal(original[i], re[i], 9);
        Assert.Throws<ArgumentException>(() => Fft.Transform(new double[100], new double[100], inverse: false));
    }

    [Fact]
    public void KokorosVoiceIsResampledToTheMicrophonesRateWithoutFoldingBack()
    {
        double Level(float[] samples) => Math.Sqrt(samples.Skip(200).Average(s => (double)s * s));
        float[] Tone(double hz) => Enumerable.Range(0, 24000).Select(n => (float)Math.Sin(2 * Math.PI * hz * n / 24000)).ToArray();
        var resampler = new Resampler(24000, 16000);
        // Block by block, as it's played.
        var tone = Tone(1000);
        var output = new List<float>();
        foreach (var block in tone.Chunk(720)) output.AddRange(resampler.Process(block));
        Assert.InRange(output.Count, 15990, 16010);
        Assert.InRange(Level(output.ToArray()), 0.66, 0.75);
        // 10 kHz can't exist at 16 kHz: it must be filtered out, not folded down to 6 kHz.
        Assert.True(Level(new Resampler(24000, 16000).Process(Tone(10000))) < 0.02);
    }

    [Fact]
    public void TheCancellerFindsTheEchoDelayAndTakesTheEchoOut()
    {
        var bot = Talk(5, 6, 0.1f);
        var canceller = new EchoCanceller();
        // The echo arrives 150 ms later than the timestamps say, at half the loudness, with a reflection.
        var delay = (int)(0.150 * Rate);
        double micPower = 0, residualPower = 0;
        var noise = new Random(9);
        var given = 0;
        for (var at = 0; at + 480 <= bot.Length; at += 480)
        {
            var time = 100 + at / (double)Rate;
            // What's playing is handed over 200 ms ahead, as a device works.
            while (given < bot.Length && given < at + (int)(0.2 * Rate))
            {
                var count = Math.Min(480, bot.Length - given);
                canceller.AddReference(bot.AsSpan(given, count), 100 + given / (double)Rate);
                given += count;
            }
            var mic = new float[480];
            for (var j = 0; j < 480; j++)
            {
                var n = at + j;
                var direct = n - delay >= 0 ? bot[n - delay] : 0;
                var reflected = n - delay - 200 >= 0 ? bot[n - delay - 200] : 0;
                mic[j] = 0.5f * direct + 0.2f * reflected + (float)((noise.NextDouble() - 0.5) * 1e-4);
            }
            var residual = canceller.Process(mic, time, adapt: true);
            if (at < 4 * Rate) continue;
            foreach (var s in mic) micPower += s * s;
            foreach (var s in residual) residualPower += s * s;
        }
        Assert.True(canceller.Aligned);
        Assert.InRange(canceller.Delay, delay - 16, delay + 16);
        var erle = 10 * Math.Log10(micPower / residualPower);
        Assert.True(erle > 20, $"only {erle:0.0} dB of echo taken out");
    }

    [Fact]
    public void WithNoEchoNoDelayIsMadeUp()
    {
        // Headphones: nothing of the bot reaches the microphone, only hiss.
        var canceller = new EchoCanceller();
        var bot = Talk(5, 3, 0.1f);
        var noise = new Random(9);
        var given = 0;
        for (var at = 0; at + 480 <= bot.Length - Rate / 2; at += 480)
        {
            while (given < bot.Length && given < at + (int)(0.2 * Rate))
            {
                var count = Math.Min(480, bot.Length - given);
                canceller.AddReference(bot.AsSpan(given, count), 100 + given / (double)Rate);
                given += count;
            }
            var mic = Enumerable.Range(0, 480).Select(_ => (float)((noise.NextDouble() - 0.5) * 1e-3)).ToArray();
            canceller.Process(mic, 100 + at / (double)Rate, adapt: true);
        }
        Assert.False(canceller.Aligned);
    }

    /// <summary>Runs one utterance through the detector; returns when it barged in (seconds), or null.</summary>
    private static double? Utterance(BargeInDetector detector, float[] bot, float echo, float[]? person, double personAt)
    {
        detector.BeginUtterance();
        var delay = (int)(0.1 * Rate);
        var noise = new Random(3);
        var given = 0;
        for (var at = 0; at + 480 <= bot.Length; at += 480)
        {
            while (given < bot.Length && given < at + (int)(0.2 * Rate))
            {
                var count = Math.Min(480, bot.Length - given);
                detector.AddReference(bot.AsSpan(given, count), 100 + given / (double)Rate);
                given += count;
            }
            var mic = new float[480];
            for (var j = 0; j < 480; j++)
            {
                var n = at + j;
                var value = n - delay >= 0 ? echo * bot[n - delay] : 0f;
                var p = n - (int)(personAt * Rate);
                if (person != null && p >= 0 && p < person.Length) value += person[p];
                mic[j] = value + (float)((noise.NextDouble() - 0.5) * 1e-3);
            }
            detector.Process(mic, 100 + at / (double)Rate);
            if (detector.BargedIn) return at / (double)Rate;
        }
        return null;
    }

    [Fact]
    public void TheBotsOwnVoiceNeverInterruptsIt()
    {
        var detector = new BargeInDetector(new EchoCanceller(), new LoudIsSpeech());
        // Speakers, an echo as loud as the voice: the first sentence and the next.
        Assert.Null(Utterance(detector, Talk(5, 8, 0.1f), 1f, null, 0));
        Assert.Null(Utterance(detector, Talk(6, 8, 0.1f), 1f, null, 0));
        Assert.True(detector.Settled);
    }

    [Fact]
    public void AStrongerPlaybackEchoDoesNotInterruptTheNextReply()
    {
        var detector = new BargeInDetector(new EchoCanceller(), new LoudIsSpeech());
        Assert.Null(Utterance(detector, Talk(5, 4, 0.1f), 0.05f, null, 0));
        Assert.Null(Utterance(detector, Talk(6, 3, 0.1f), 0.5f, null, 0));

        var interruptedAt = Utterance(detector, Talk(8, 4, 0.1f), 0.5f, Talk(21, 2, 0.13f), 1.5);
        Assert.NotNull(interruptedAt);
        Assert.InRange(interruptedAt.Value, 1.5, 2.5);
    }

    [Fact]
    public void ThePersonTalkingOverTheBotInterruptsItWithinASecond()
    {
        var detector = new BargeInDetector(new EchoCanceller(), new LoudIsSpeech());
        // One sentence alone to learn the room, then the person talks at 2 s, a little quieter than the echo.
        Assert.Null(Utterance(detector, Talk(5, 8, 0.1f), 0.5f, null, 0));
        var at = Utterance(detector, Talk(6, 8, 0.1f), 0.5f, Talk(21, 3, 0.03f), 2.0);
        Assert.NotNull(at);
        Assert.InRange(at!.Value, 2.0, 3.0);
        Assert.Contains("residual", detector.Reason);
    }

    [Fact]
    public void WithHeadphonesThePersonInterruptsAtOnce()
    {
        var detector = new BargeInDetector(new EchoCanceller(), new LoudIsSpeech());
        // No echo at all; the very first sentence.
        var at = Utterance(detector, Talk(5, 8, 0.1f), 0f, Talk(21, 3, 0.03f), 1.5);
        Assert.NotNull(at);
        Assert.InRange(at!.Value, 1.5, 2.2);
    }

    [Fact]
    public void ThePrerollKeepsTheStartOfWhatTheySaid()
    {
        var detector = new BargeInDetector(new EchoCanceller(), new LoudIsSpeech());
        Assert.NotNull(Utterance(detector, Talk(5, 8, 0.1f), 0f, Talk(21, 3, 0.03f), 1.5));
        var preroll = detector.TakePreroll();
        // Half a second before the decision plus the 13 frames it was made over.
        Assert.InRange(preroll.Length / (double)Rate, 0.8, 1.0);
        Assert.Empty(detector.TakePreroll());
    }

    [Theory]
    [InlineData("Stop", true)]
    [InlineData("stop please.", true)]
    [InlineData("Okay, stop", true)]
    [InlineData("hang on", true)]
    [InlineData("Shh", true)]
    [InlineData("no", true)]
    [InlineData("Stop, show me the cheaper ones", false)]
    [InlineData("No, the other one", false)]
    [InlineData("wait, what's that button?", false)]
    public void OnlyStopJustStopsIt(string words, bool justStop) => Assert.Equal(justStop, SpokenWords.IsJustStop(words));

    [Fact]
    public void TheDetectorIsASingleSmallDownload()
    {
        Assert.EndsWith("silero_vad.onnx", VoiceModels.Detector.Url);
        Assert.Equal(["silero_vad.onnx"], VoiceModels.Detector.Keep);
        Assert.Equal("MIT", VoiceModels.Detector.Licence);
        Assert.EndsWith(Path.Combine("silero-vad", "silero_vad.onnx"), VoiceModels.DetectorFile);
        Assert.True(new VoiceSettings().TalkOver);
    }

    [Fact]
    public void AMutedVolumeIsSentAsNothingNotAsFull()
    {
        // The protocol leaves out defaults: a plain float 0 would be dropped and read back as full volume.
        var muted = System.Text.Json.JsonSerializer.Serialize(new VoiceRequest("volume", Volume: 0f), VoiceJson.Default.VoiceRequest);
        Assert.Contains("\"volume\":0", muted);
        Assert.Equal(0f, System.Text.Json.JsonSerializer.Deserialize(muted, VoiceJson.Default.VoiceRequest)!.Volume);
        Assert.Null(System.Text.Json.JsonSerializer.Deserialize("{\"op\":\"speak\"}", VoiceJson.Default.VoiceRequest)!.Volume);
    }

    [Fact]
    public void ASpeakRequestSaysWhetherItMayBeTalkedOver()
    {
        var line = System.Text.Json.JsonSerializer.Serialize(new VoiceRequest("speak", 4, "Hi", Listen: true), VoiceJson.Default.VoiceRequest);
        Assert.Contains("\"listen\":true", line);
        var barge = System.Text.Json.JsonSerializer.Deserialize("{\"event\":\"barge\",\"id\":4}", VoiceJson.Default.VoiceEvent)!;
        Assert.Equal("barge", barge.Event);
        var ready = System.Text.Json.JsonSerializer.Deserialize("{\"event\":\"ready\",\"speak\":true,\"hear\":true,\"bargeIn\":true}", VoiceJson.Default.VoiceEvent)!;
        Assert.True(ready.BargeIn);
    }
}
