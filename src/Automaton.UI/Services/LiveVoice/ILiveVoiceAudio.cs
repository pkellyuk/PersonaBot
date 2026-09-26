using Automaton.Core.Voice;

namespace Automaton.UI.Services.LiveVoice;

/// <summary>
/// Where a live conversation's sound comes from and goes to (LIVEVOICE.md §10i): this PC's own
/// microphone and speakers (<see cref="DuplexAudio"/>), or a phone streaming over the Director
/// socket (<see cref="RemoteLiveVoiceAudio"/>). <see cref="LiveVoiceSession"/> and
/// <see cref="SpeechOutput"/> only ever see this.
/// </summary>
public interface ILiveVoiceAudio : IDisposable
{
    /// <summary>Microphone audio at 16 kHz mono, in frames of any length. Only valid during the call.</summary>
    event Action<float[]>? FrameCaptured;

    /// <summary>The capture failed or the device (or the phone) went away.</summary>
    event Action<Exception>? Failed;

    /// <summary>The echo cancellation actually running.</summary>
    EchoCancellationMode Mode { get; }

    /// <summary>What to call the microphone in the status line.</summary>
    string MicrophoneName { get; }

    /// <summary>What to call the speakers in the status line.</summary>
    string SpeakersName { get; }

    /// <summary>The rate of the playback timeline that <see cref="Play"/> and <see cref="PlayedSamples"/> count in.</summary>
    int PlaybackRate { get; }

    /// <summary>Whether anything queued is still being played.</summary>
    bool IsPlaying { get; }

    /// <summary>Samples of the playback timeline played so far.</summary>
    long PlayedSamples { get; }

    void Start();

    void Stop();

    /// <summary>
    /// Queues audio to play. Returns where it starts and how long it is on the playback timeline,
    /// so a caller can tell from <see cref="PlayedSamples"/> how much of it has been heard.
    /// </summary>
    (long StartSample, long Samples) Play(float[] samples, int sampleRate, int channels = 1);

    /// <summary>Stops whatever is playing at once and drops everything queued (barge-in).</summary>
    void FlushPlayback();
}
