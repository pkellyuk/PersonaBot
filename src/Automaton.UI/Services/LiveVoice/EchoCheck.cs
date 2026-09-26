using Automaton.Core.Services;
using Automaton.Core.Voice;

namespace Automaton.UI.Services.LiveVoice;

/// <summary>
/// The Echo check in Settings (LIVEVOICE.md §2.1): for each echo mode, measures the quiet room,
/// then plays a test phrase through live voice's own speaker stream and measures what the mic
/// heard. A mode whose echo stays near the room level will not make Automaton interrupt itself.
/// The mic is only measured, never recorded to disk.
/// </summary>
public sealed class EchoCheck
{
    private const string TestPhrase =
        "This is Automaton checking for echo. If you can hear this clearly, the microphone might hear it too.";

    private static readonly TimeSpan RoomSample = TimeSpan.FromMilliseconds(1200);

    public async Task<IReadOnlyList<EchoCheckResult>> RunAsync(LiveVoiceConfig config, Action<string>? progress, CancellationToken cancellationToken)
    {
        if (config == null)
        {
            throw new ArgumentNullException(nameof(config));
        }

        AutomatonDebug.Log("[LIVEVOICE] EchoCheck.RunAsync: Entry");
        progress?.Invoke("Preparing the test phrase…");
        var phrase = await RenderPhraseAsync(cancellationToken).ConfigureAwait(false);
        var results = new List<EchoCheckResult>();
        var modes = new List<EchoCancellationMode> { EchoCancellationMode.Off, EchoCancellationMode.Windows };
        if (WebRtcAudioProcessor.IsAvailable)
        {
            modes.Add(EchoCancellationMode.WebRtc);
        }

        foreach (var mode in modes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Invoke($"Testing {Describe(mode)}…");
            var result = await MeasureAsync(config, mode, config.ResolveWarmUpMs(mode), phrase, cancellationToken).ConfigureAwait(false);
            AutomatonDebug.Log($"[LIVEVOICE] EchoCheck: {result.Describe()}");
            results.Add(result);
        }

        AutomatonDebug.Log("[LIVEVOICE] EchoCheck.RunAsync: Exit");
        return results;
    }

    public static string Describe(EchoCancellationMode mode) => mode switch
    {
        EchoCancellationMode.Off => "no echo cancellation",
        EchoCancellationMode.Windows => "Windows echo cancellation",
        EchoCancellationMode.Device => "the device's own echo cancellation",
        _ => "WebRTC echo cancellation"
    };

    private static async Task<EchoCheckResult> MeasureAsync(LiveVoiceConfig config, EchoCancellationMode mode, int warmUpMs, (float[] Samples, int Rate) phrase, CancellationToken cancellationToken)
    {
        var captured = new List<float>();
        var gate = new object();
        using var audio = new DuplexAudio(mode, warmUpMs, config.MicrophoneId, config.SpeakersId, fallBackFromWindowsAec: false);
        audio.FrameCaptured += frame =>
        {
            lock (gate)
            {
                captured.AddRange(frame);
            }
        };

        try
        {
            audio.Start();
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"[LIVEVOICE] EchoCheck: {mode} could not start - {ex.GetType().Name}: {ex.Message}");
            return new EchoCheckResult
            {
                Mode = mode,
                Ran = false,
                Problem = ex is NotSupportedException ? "this microphone does not support it" : ex.Message
            };
        }

        await Task.Delay(warmUpMs + 100, cancellationToken).ConfigureAwait(false);
        lock (gate)
        {
            captured.Clear();
        }

        await Task.Delay(RoomSample, cancellationToken).ConfigureAwait(false);
        int roomEnd;
        lock (gate)
        {
            roomEnd = captured.Count;
        }

        audio.Play(phrase.Samples, phrase.Rate);
        var phraseLength = TimeSpan.FromSeconds(phrase.Samples.Length / (double)phrase.Rate);
        await Task.Delay(phraseLength + TimeSpan.FromMilliseconds(500), cancellationToken).ConfigureAwait(false);
        audio.Stop();

        float[] all;
        lock (gate)
        {
            all = captured.ToArray();
        }

        var room = all.AsSpan(0, Math.Min(roomEnd, all.Length));
        var during = all.AsSpan(Math.Min(roomEnd, all.Length));
        var window = DuplexAudio.CaptureRate / 10;
        return new EchoCheckResult
        {
            Mode = mode,
            Ran = true,
            RoomDbfs = AudioLevels.LoudestWindowDbfs(room, window),
            DuringPlaybackDbfs = AudioLevels.ToDbfs(AudioLevels.Rms(during)),
            LoudestDbfs = AudioLevels.LoudestWindowDbfs(during, window)
        };
    }

    /// <summary>The test phrase through Windows speech, as floats - no speech server needed.</summary>
    private static async Task<(float[] Samples, int Rate)> RenderPhraseAsync(CancellationToken cancellationToken)
    {
        var renderer = new WindowsTextToSpeechService();
        try
        {
            var speech = await renderer.RenderAsync(TestPhrase, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Windows speech produced no audio for the test phrase.");
            if (speech.BitsPerSample != 16 || speech.Channels != 1)
            {
                throw new InvalidOperationException($"Unexpected test phrase format: {speech.Channels} ch, {speech.BitsPerSample}-bit.");
            }

            var dataStart = FindDataChunk(speech.Wav);
            var samples = new float[(speech.Wav.Length - dataStart) / 2];
            for (var i = 0; i < samples.Length; i++)
            {
                samples[i] = BitConverter.ToInt16(speech.Wav, dataStart + i * 2) / 32768f;
            }

            AutomatonDebug.Log($"[LIVEVOICE] EchoCheck: test phrase {samples.Length / (double)speech.SampleRate:0.0}s at {speech.SampleRate} Hz");
            return (samples, speech.SampleRate);
        }
        finally
        {
            (renderer as IDisposable)?.Dispose();
        }
    }

    private static int FindDataChunk(byte[] wav)
    {
        for (var i = 12; i + 8 <= wav.Length; i++)
        {
            if (wav[i] == 'd' && wav[i + 1] == 'a' && wav[i + 2] == 't' && wav[i + 3] == 'a')
            {
                return i + 8;
            }
        }

        throw new InvalidOperationException("The test phrase WAV has no data chunk.");
    }
}
