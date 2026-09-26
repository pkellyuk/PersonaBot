using Automaton.Core.Services;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Automaton.UI.Services;

/// <summary>
/// An audio file ready to play: decoded through Windows Media Foundation (wav, mp3, flac, aac...),
/// with a volume control, as NAudio 2's <c>AudioFileReader</c> provided.
///
/// NAudio 3's <c>AudioFileReader</c> cannot decode these formats in a plain net10.0 project - it
/// throws "not supported by the cross-platform build of NAudio" - and this project cannot target
/// -windows because Android references it. <see cref="MediaFoundationReader"/> lives in
/// NAudio.Wasapi, which does target plain net9.0, so it is used directly (LIVEVOICE.md phase 1).
/// </summary>
public sealed class AudioFileSource : IDisposable
{
    private readonly MediaFoundationReader _reader;
    private readonly VolumeSampleProvider _volume;

    public AudioFileSource(string path, float volume = 1f)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("An audio file path is required.", nameof(path));
        }

        _reader = new MediaFoundationReader(path);
        _volume = new VolumeSampleProvider(_reader.ToSampleProvider()) { Volume = volume };
        WaveProvider = new SampleToWaveProvider(_volume);
        AutomatonDebug.Log($"AudioFileSource: opened {Path.GetFileName(path)} as {_reader.WaveFormat}, {_reader.TotalTime.TotalSeconds:0.0}s, volume {volume:0.00}");
    }

    /// <summary>What to hand to a player's <c>Init</c>.</summary>
    public IWaveProvider WaveProvider { get; }

    public TimeSpan TotalTime => _reader.TotalTime;

    /// <summary>
    /// Where playback has got to. Setting it seeks: Media Foundation repositions on its next read,
    /// so it is safe while the player is pulling audio. Clamped to the file.
    /// </summary>
    public TimeSpan CurrentTime
    {
        get => _reader.CurrentTime;
        set
        {
            var target = value < TimeSpan.Zero ? TimeSpan.Zero : value > _reader.TotalTime ? _reader.TotalTime : value;
            _reader.CurrentTime = target;
            AutomatonDebug.Log($"AudioFileSource.CurrentTime: seek to {target.TotalSeconds:0.0}s of {_reader.TotalTime.TotalSeconds:0.0}s");
        }
    }

    public float Volume
    {
        get => _volume.Volume;
        set => _volume.Volume = value;
    }

    /// <summary>The length of an audio file, without keeping it open.</summary>
    public static TimeSpan ReadLength(string path)
    {
        using var reader = new MediaFoundationReader(path);
        return reader.TotalTime;
    }

    public void Dispose()
    {
        _reader.Dispose();
    }
}
