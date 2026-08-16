using System.Text;

namespace Automaton.Core.Voice;

public static class VoiceActivationDefaults
{
    public const string WakePhrase = "Hello Tal";

    /// <summary>
    /// Produces the phrase recognizers and matchers share: words are lower-noise,
    /// punctuation-free, and separated by one space. Empty input restores the default.
    /// </summary>
    public static string NormalizeWakePhrase(string? value)
    {
        var normalized = WakePhraseMatcher.NormalizePhrase(value);
        return string.IsNullOrWhiteSpace(normalized) ? WakePhrase : normalized;
    }
}

public enum VoiceActivationState
{
    Stopped,
    ListeningForWakePhrase,
    WakePhraseDetected,
    CapturingRequest,
    Unavailable,
    Error
}

public sealed record WakePhraseDetection(string Phrase, string Transcript, string Remainder);

/// <summary>
/// UI-framework-neutral wake activation contract. Android implements this today; a
/// future MonoGame Windows client can adapt its chosen local recognizer to the same
/// state and event semantics without referencing Android or a UI toolkit.
/// </summary>
public interface IVoiceActivationService : IDisposable
{
    bool IsRunning { get; }
    VoiceActivationState State { get; }
    string WakePhrase { get; }
    event Action<VoiceActivationState, string?>? StateChanged;
    event Action<WakePhraseDetection>? Activated;
    void ConfigureWakePhrase(string wakePhrase);
    void Start();
    void Stop();
}

public static class WakePhraseMatcher
{
    public static string NormalizePhrase(string? value) => string.Join(' ', Tokenize(value));

    public static bool TryMatch(string? transcript, string wakePhrase, out WakePhraseDetection? detection)
    {
        detection = null;
        var transcriptTokens = Tokenize(transcript);
        var phraseTokens = Tokenize(wakePhrase);
        if (transcriptTokens.Count == 0 || phraseTokens.Count == 0 || transcriptTokens.Count < phraseTokens.Count)
        {
            return false;
        }

        for (var start = 0; start <= transcriptTokens.Count - phraseTokens.Count; start++)
        {
            var matches = true;
            for (var offset = 0; offset < phraseTokens.Count; offset++)
            {
                if (!string.Equals(transcriptTokens[start + offset], phraseTokens[offset], StringComparison.OrdinalIgnoreCase))
                {
                    matches = false;
                    break;
                }
            }

            if (!matches)
            {
                continue;
            }

            var remainder = string.Join(' ', transcriptTokens.Skip(start + phraseTokens.Count));
            detection = new WakePhraseDetection(wakePhrase, transcript?.Trim() ?? string.Empty, remainder);
            return true;
        }

        return false;
    }

    private static List<string> Tokenize(string? value)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        foreach (var character in value ?? string.Empty)
        {
            if (char.IsLetterOrDigit(character) || character == '\'')
            {
                current.Append(character);
                continue;
            }

            Flush();
        }

        Flush();
        return tokens;

        void Flush()
        {
            if (current.Length == 0)
            {
                return;
            }

            tokens.Add(current.ToString());
            current.Clear();
        }
    }
}

public sealed class VoiceUtteranceEndpointOptions
{
    public int SpeechRmsThreshold { get; init; } = 650;
    public int WaitForSpeechMs { get; init; } = 5000;
    public int SilenceAfterSpeechMs { get; init; } = 1200;
    public int MaximumUtteranceMs { get; init; } = 30000;
}

public enum VoiceUtteranceEndReason
{
    NoSpeech,
    SilenceAfterSpeech,
    MaximumDuration
}

/// <summary>Platform-neutral PCM16 endpoint detector used after a wake phrase.</summary>
public sealed class VoiceUtteranceEndpointDetector
{
    private readonly VoiceUtteranceEndpointOptions _options;
    private long _totalSamples;
    private long _silentSamplesAfterSpeech;
    private bool _heardSpeech;

    public VoiceUtteranceEndpointDetector(VoiceUtteranceEndpointOptions? options = null)
    {
        _options = options ?? new VoiceUtteranceEndpointOptions();
    }

    public VoiceUtteranceEndReason? ObservePcm16(byte[] buffer, int count, int sampleRate)
    {
        if (buffer == null || count <= 1 || sampleRate <= 0)
        {
            return null;
        }

        long squares = 0;
        var samples = count / 2;
        for (var index = 0; index + 1 < count; index += 2)
        {
            var sample = (short)(buffer[index] | buffer[index + 1] << 8);
            squares += (long)sample * sample;
        }

        _totalSamples += samples;
        var rms = (int)Math.Sqrt(squares / Math.Max(1, samples));
        if (rms >= _options.SpeechRmsThreshold)
        {
            _heardSpeech = true;
            _silentSamplesAfterSpeech = 0;
        }
        else if (_heardSpeech)
        {
            _silentSamplesAfterSpeech += samples;
        }

        var totalMs = SamplesToMilliseconds(_totalSamples, sampleRate);
        if (!_heardSpeech && totalMs >= _options.WaitForSpeechMs)
        {
            return VoiceUtteranceEndReason.NoSpeech;
        }

        if (_heardSpeech && SamplesToMilliseconds(_silentSamplesAfterSpeech, sampleRate) >= _options.SilenceAfterSpeechMs)
        {
            return VoiceUtteranceEndReason.SilenceAfterSpeech;
        }

        return totalMs >= _options.MaximumUtteranceMs
            ? VoiceUtteranceEndReason.MaximumDuration
            : null;
    }

    private static long SamplesToMilliseconds(long samples, int sampleRate) => samples * 1000 / sampleRate;
}
