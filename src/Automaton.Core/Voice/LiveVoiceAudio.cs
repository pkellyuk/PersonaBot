using System.Text.Json.Serialization;
using Automaton.Core.Services;

namespace Automaton.Core.Voice;

/// <summary>How live voice keeps Automaton from hearing itself (LIVEVOICE.md §2.1).</summary>
public enum EchoCancellationMode
{
    /// <summary>No processing: a headset, where nothing leaks from the ear cups.</summary>
    Off,

    /// <summary>Windows' communications-mode AEC, referenced to the speakers (tested on the webcam mic).</summary>
    Windows,

    /// <summary>Raw capture through the vendored WebRTC AEC3, fed our own playback as the reference.</summary>
    WebRtc,

    /// <summary>
    /// The capturing device's own, applied before the audio reaches us: a phone recording with
    /// VOICE_COMMUNICATION (LIVEVOICE.md §10i). Nothing to warm up here.
    /// </summary>
    Device
}

/// <summary>Live voice settings, in AppConfig as <c>liveVoice</c>.</summary>
public class LiveVoiceConfig
{
    public const string Speakers = "speakers";
    public const string Headset = "headset";
    public const string Automatic = "auto";

    public static readonly IReadOnlyList<string> AudioSetups = [Speakers, Headset];
    public static readonly IReadOnlyList<string> EchoChoices = [Automatic, "windows", "webrtc", "off"];

    /// <summary>speakers (the webcam mic hears them) or headset.</summary>
    [JsonPropertyName("audioSetup")]
    public string AudioSetup { get; set; } = Speakers;

    /// <summary>auto (follows the audio setup), windows, webrtc or off.</summary>
    [JsonPropertyName("echoCancellation")]
    public string EchoCancellation { get; set; } = Automatic;

    /// <summary>
    /// Audio discarded after the mic opens. Windows' communications processing swallowed speech in
    /// its first ~1-1.5 s in the phase 0 test, so the default covers that.
    /// </summary>
    [JsonPropertyName("warmUpMs")]
    public int WarmUpMs { get; set; } = 1500;

    /// <summary>nemotron (NeMo-Speech.cpp, streaming, with partial text) or whisper (the existing whisper-server).</summary>
    [JsonPropertyName("sttProvider")]
    public string SttProvider { get; set; } = "nemotron";

    /// <summary>The NeMo-Speech.cpp folder (with bin\nemo-speech.exe); empty means %USERPROFILE%\dev\nemo-speech.</summary>
    [JsonPropertyName("sttFolder")]
    public string SttFolder { get; set; } = string.Empty;

    [JsonPropertyName("sttPort")]
    public int SttPort { get; set; } = 8084;

    [JsonPropertyName("sttModel")]
    public string SttModel { get; set; } = "nemotron-en";

    /// <summary>auto (the card with the most free memory, else the CPU), cpu, or cuda:N (nvidia-smi's numbering).</summary>
    [JsonPropertyName("sttDevice")]
    public string SttDevice { get; set; } = "auto";

    /// <summary>whisper-server, for the whisper provider.</summary>
    [JsonPropertyName("whisperServerUrl")]
    public string WhisperServerUrl { get; set; } = "http://127.0.0.1:8081";

    /// <summary>The Kokoro-FastAPI checkout (with its .venv); empty means %USERPROFILE%\dev\Kokoro-FastAPI.</summary>
    [JsonPropertyName("ttsFolder")]
    public string TtsFolder { get; set; } = string.Empty;

    [JsonPropertyName("ttsPort")]
    public int TtsPort { get; set; } = 8085;

    /// <summary>auto, cpu or cuda:N, as for speech-to-text. Kokoro on the CPU took ~580 ms for a short phrase in phase 0.</summary>
    [JsonPropertyName("ttsDevice")]
    public string TtsDevice { get; set; } = "auto";

    /// <summary>A Kokoro voice (af_heart, af_bella, bf_emma, am_michael...).</summary>
    [JsonPropertyName("ttsVoice")]
    public string TtsVoice { get; set; } = "af_heart";

    [JsonPropertyName("ttsSpeed")]
    public double TtsSpeed { get; set; } = 1.0;

    /// <summary>
    /// The Director's voice mode runs on live voice (LIVEVOICE.md §9 phase 7) rather than the
    /// half-duplex Whisper loop. It falls back to that loop if the live servers cannot start.
    /// </summary>
    [JsonPropertyName("directorUsesLiveVoice")]
    public bool DirectorUsesLiveVoice { get; set; } = true;

    /// <summary>
    /// The microphone live voice records from, as a Windows endpoint id; empty means the Windows
    /// default. Chosen on the Director page. A device that has gone away falls back to the default.
    /// </summary>
    [JsonPropertyName("microphoneId")]
    public string MicrophoneId { get; set; } = string.Empty;

    /// <summary>The speakers or headphones live voice plays through, as a Windows endpoint id; empty means the default.</summary>
    [JsonPropertyName("speakersId")]
    public string SpeakersId { get; set; } = string.Empty;

    public string ResolveTtsFolder() =>
        !string.IsNullOrWhiteSpace(TtsFolder)
            ? Environment.ExpandEnvironmentVariables(TtsFolder.Trim())
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "dev", "Kokoro-FastAPI");

    public string ResolveSttFolder() =>
        !string.IsNullOrWhiteSpace(SttFolder)
            ? Environment.ExpandEnvironmentVariables(SttFolder.Trim())
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "dev", "nemo-speech");

    public bool UsesWhisper => string.Equals(SttProvider?.Trim(), "whisper", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The mode to use. Automatic means none for a headset, and otherwise Windows' AEC, or WebRTC
    /// when the caller knows Windows' is unavailable on this mic.
    /// </summary>
    public EchoCancellationMode ResolveEchoCancellation(bool windowsAecAvailable = true)
    {
        var choice = (EchoCancellation ?? Automatic).Trim().ToLowerInvariant();
        var mode = choice switch
        {
            "windows" => EchoCancellationMode.Windows,
            "webrtc" => EchoCancellationMode.WebRtc,
            "off" => EchoCancellationMode.Off,
            _ => string.Equals(AudioSetup, Headset, StringComparison.OrdinalIgnoreCase)
                ? EchoCancellationMode.Off
                : windowsAecAvailable ? EchoCancellationMode.Windows : EchoCancellationMode.WebRtc
        };

        if (mode == EchoCancellationMode.Windows && !windowsAecAvailable)
        {
            AutomatonDebug.LogWarning("LiveVoiceConfig.ResolveEchoCancellation: Windows AEC is not available on this mic; using WebRTC");
            mode = EchoCancellationMode.WebRtc;
        }

        if (mode == EchoCancellationMode.WebRtc && !WebRtcAudioProcessor.IsAvailable)
        {
            AutomatonDebug.LogWarning("LiveVoiceConfig.ResolveEchoCancellation: WebRTC AEC is not available; no echo cancellation");
            mode = EchoCancellationMode.Off;
        }

        return mode;
    }

    public int ResolveWarmUpMs(EchoCancellationMode mode) => mode switch
    {
        EchoCancellationMode.Windows => Math.Clamp(WarmUpMs, 0, 5000),
        EchoCancellationMode.Device => 0,
        _ => Math.Clamp(WarmUpMs, 0, 5000) / 3
    };
}

/// <summary>
/// Gathers audio arriving in packets of any size into fixed frames (10 ms for WebRTC, 32 ms for a
/// VAD...). Not thread-safe: one per stream, fed from that stream's thread.
/// </summary>
public sealed class FrameAccumulator
{
    private readonly float[] _frame;
    private int _filled;

    public FrameAccumulator(int frameSamples)
    {
        if (frameSamples <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(frameSamples));
        }

        _frame = new float[frameSamples];
    }

    public int FrameSamples => _frame.Length;

    /// <summary>Adds samples; <paramref name="onFrame"/> gets each full frame (valid only during the call).</summary>
    public void Add(ReadOnlySpan<float> samples, Action<float[]> onFrame)
    {
        if (onFrame == null)
        {
            throw new ArgumentNullException(nameof(onFrame));
        }

        while (!samples.IsEmpty)
        {
            var take = Math.Min(_frame.Length - _filled, samples.Length);
            samples[..take].CopyTo(_frame.AsSpan(_filled));
            _filled += take;
            samples = samples[take..];
            if (_filled == _frame.Length)
            {
                onFrame(_frame);
                _filled = 0;
            }
        }
    }

    /// <summary>Adds little-endian PCM16, converted to floats in [-1, 1].</summary>
    public void AddPcm16(ReadOnlySpan<byte> pcm, Action<float[]> onFrame)
    {
        Span<float> buffer = stackalloc float[256];
        var samples = pcm.Length / 2;
        var done = 0;
        while (done < samples)
        {
            var count = Math.Min(buffer.Length, samples - done);
            for (var i = 0; i < count; i++)
            {
                var offset = (done + i) * 2;
                buffer[i] = (short)(pcm[offset] | (pcm[offset + 1] << 8)) / 32768f;
            }

            Add(buffer[..count], onFrame);
            done += count;
        }
    }

    public void Reset() => _filled = 0;
}

/// <summary>Level arithmetic for the Echo check and the live voice logs.</summary>
public static class AudioLevels
{
    public const double Silence = -120;

    public static double Rms(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty)
        {
            return 0;
        }

        double sum = 0;
        foreach (var sample in samples)
        {
            sum += sample * (double)sample;
        }

        return Math.Sqrt(sum / samples.Length);
    }

    public static double ToDbfs(double rms) => rms <= 1e-6 ? Silence : Math.Max(Silence, 20 * Math.Log10(rms));

    /// <summary>The loudest <paramref name="windowSamples"/>-long stretch, in dBFS - what a VAD would react to.</summary>
    public static double LoudestWindowDbfs(ReadOnlySpan<float> samples, int windowSamples)
    {
        if (windowSamples <= 0 || samples.Length < windowSamples)
        {
            return ToDbfs(Rms(samples));
        }

        var loudest = 0.0;
        for (var start = 0; start + windowSamples <= samples.Length; start += windowSamples)
        {
            loudest = Math.Max(loudest, Rms(samples.Slice(start, windowSamples)));
        }

        return ToDbfs(loudest);
    }
}

/// <summary>One mode's result from the Echo check.</summary>
public sealed class EchoCheckResult
{
    public EchoCancellationMode Mode { get; init; }
    public bool Ran { get; init; }
    public string Problem { get; init; } = string.Empty;

    /// <summary>The room with nothing playing.</summary>
    public double RoomDbfs { get; init; }

    /// <summary>The mic while the test phrase played: average and loudest 100 ms.</summary>
    public double DuringPlaybackDbfs { get; init; }
    public double LoudestDbfs { get; init; }

    /// <summary>How far the loudest moment during playback rose above the quiet room.</summary>
    public double RiseAboveRoomDb => LoudestDbfs - RoomDbfs;

    /// <summary>
    /// Clean when playback never rose more than 6 dB above the room: the VAD, which triggers well
    /// above the room level, would not take the echo for speech.
    /// </summary>
    public bool IsClean => Ran && RiseAboveRoomDb < 6;

    public string Describe()
    {
        if (!Ran)
        {
            return $"{Mode}: not run - {Problem}";
        }

        var verdict = IsClean ? "clean - it would not hear itself" : RiseAboveRoomDb < 15 ? "some echo gets through" : "it hears itself clearly";
        return $"{Mode}: room {RoomDbfs:0} dBFS, during playback {DuringPlaybackDbfs:0} dBFS (loudest {LoudestDbfs:0}), {RiseAboveRoomDb:+0;-0} dB over the room - {verdict}";
    }
}
