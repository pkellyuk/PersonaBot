namespace PersonaBot.Voice;

/// <summary>
/// Finds the spoken part of a turn using Silero when installed, or adaptive loudness otherwise.
/// </summary>
public sealed class Endpointer
{
    private readonly float _silenceSeconds;
    private readonly float _maxSeconds;
    private float _noise = 0.004f;
    private float _quietFor;
    private float _speechFor;
    private readonly ISpeechDetector? _detector;
    private readonly float[] _frame = new float[BargeInDetector.Frame];
    private int _filled;
    private float _firstSpeech;
    private float _lastSpeech;

    public Endpointer(float silenceSeconds, float maxSeconds, float noSpeechSeconds = 8f, ISpeechDetector? detector = null)
    {
        _detector = detector;
        detector?.Reset();
        _silenceSeconds = Math.Clamp(silenceSeconds, 0.3f, 10f);
        _maxSeconds = Math.Clamp(maxSeconds, 1f, 120f);
        NoSpeechSeconds = Math.Clamp(noSpeechSeconds, 1f, _maxSeconds);
    }

    /// <summary>How long it waits for the person to start talking before giving up.</summary>
    public float NoSpeechSeconds { get; }

    /// <summary>Seconds of audio seen so far.</summary>
    public float Elapsed { get; private set; }

    /// <summary>Whether the person has said something (enough loud frames to be more than a click or a cough).</summary>
    public bool HeardSpeech { get; private set; }

    /// <summary>Whether listening should stop now.</summary>
    public bool Done { get; private set; }

    /// <summary>Why it stopped: "pause", "no speech" or "time"; null while listening.</summary>
    public string? Reason { get; private set; }

    /// <summary>The loudness (0–1) to show for the last frame, scaled so normal speech fills most of the meter.</summary>
    public float Level { get; private set; }

    /// <summary>The person is already talking (they talked over the bot): it waits for them to pause, not to start.</summary>
    public void MarkSpeech()
    {
        HeardSpeech = true;
        _speechFor = Math.Max(_speechFor, 0.15f);
    }

    // Live keeps the microphone open across idle timeouts. Preserve detector state and
    // recent audio in case the first word straddles the timeout.
    public void ContinueIfIdle(List<float> samples, int sampleRate)
    {
        if (Reason != "no speech") return;
        var discard = Math.Max(0, samples.Count - sampleRate / 2);
        samples.RemoveRange(0, discard);
        Elapsed = (samples.Count - _filled) / (float)sampleRate;
        Done = false;
        Reason = null;
    }

    // Moonshine can return an empty transcript with seconds of silence before speech.
    // Keep extra context for soft consonants and the detector's onset delay.
    public float[] SpeechSamples(List<float> samples, int sampleRate)
    {
        if (!HeardSpeech) return [];
        var start = Math.Max(0, (int)((_firstSpeech - 0.45f) * sampleRate));
        var end = Math.Min(samples.Count, (int)((_lastSpeech + 0.35f) * sampleRate));
        var result = new float[end - start];
        samples.CopyTo(start, result, 0, result.Length);
        return result;
    }

    /// <summary>Takes mono samples of any block size. The optional detector requires 16 kHz.</summary>
    public void Add(ReadOnlySpan<float> samples, int sampleRate)
    {
        if (samples.Length == 0 || sampleRate <= 0 || Done) return;
        double sum = 0;
        foreach (var s in samples) sum += s * s;
        var rms = (float)Math.Sqrt(sum / samples.Length);
        Level = Math.Clamp(rms * 8f, 0f, 1f);
        if (_detector != null)
        {
            // PortAudio delivers 480 samples, Silero needs 512. Carry the remainder across callbacks.
            while (!samples.IsEmpty && !Done)
            {
                var count = Math.Min(samples.Length, _frame.Length - _filled);
                samples[..count].CopyTo(_frame.AsSpan(_filled));
                samples = samples[count..];
                _filled += count;
                if (_filled != _frame.Length) continue;
                _filled = 0;
                Advance(_detector.IsSpeech(_frame), _frame.Length / (float)sampleRate);
            }
        }
        else
        {
            // Follow quiet frames quickly, loud ones slowly so speech doesn't become "noise".
            _noise = rms < _noise ? _noise * 0.7f + rms * 0.3f : _noise * 0.995f + rms * 0.005f;
            _noise = Math.Clamp(_noise, 0.0005f, 0.05f);
            Advance(rms > Math.Max(0.012f, _noise * 3.5f), samples.Length / (float)sampleRate);
        }
        // Finish buffering the entire callback before an idle rollover.
        if (!HeardSpeech && _speechFor == 0 && Elapsed >= NoSpeechSeconds) Stop("no speech");
    }

    private void Advance(bool speaking, float seconds)
    {
        Elapsed += seconds;
        if (speaking)
        {
            if (_speechFor == 0) _firstSpeech = Elapsed - seconds;
            _lastSpeech = Elapsed;
            _speechFor += seconds;
            _quietFor = 0;
            // Silero already requires sustained speech before reporting an onset.
            if (_detector != null || _speechFor >= 0.15f) HeardSpeech = true;
        }
        else
        {
            _quietFor += seconds;
            if (!HeardSpeech && _quietFor > 0.3f) _speechFor = 0;
        }

        if (HeardSpeech && _quietFor >= _silenceSeconds) Stop("pause");
        else if (Elapsed >= _maxSeconds) Stop("time");
    }

    private void Stop(string reason)
    {
        Done = true;
        Reason = reason;
    }
}
