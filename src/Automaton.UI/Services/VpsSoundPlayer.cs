using System;
using Automaton.Core.Services;
using NAudio.Wave;

namespace Automaton.UI.Services;

/// <summary>
/// Plays the VPS's sound at the desk - the Computer pane's speaker button (XVPSAUDIO). Tenths of a
/// second of 24 kHz mono PCM go into a buffer that plays silence while empty (the stream sends
/// nothing for a quiet desktop), and a backlog over a second is dropped rather than heard late:
/// this is a live view, not a recording.
/// </summary>
public sealed class VpsSoundPlayer : IDisposable
{
    private static readonly TimeSpan MaxLag = TimeSpan.FromSeconds(1);

    private readonly object _gate = new();
    private readonly BufferedWaveProvider _buffer;
    private WasapiPlayer? _output;
    private bool _disposed;

    public VpsSoundPlayer(int sampleRate, int channels)
    {
        AutomatonDebug.Log($"VpsSoundPlayer: Constructor entry - {sampleRate} Hz, {channels} channel(s)");
        // Three seconds of room: NAudio 3 takes the size when the buffer is made.
        _buffer = new BufferedWaveProvider(new WaveFormat(sampleRate, 16, channels), TimeSpan.FromSeconds(3))
        {
            DiscardOnBufferOverflow = true,
            ReadFully = true
        };

        _output = new WasapiPlayerBuilder().Build();
        _output.Init(_buffer);
        _output.Play();
        AutomatonDebug.Log("VpsSoundPlayer: Constructor exit - playing");
    }

    /// <summary>Queues a chunk of PCM to play next. Safe from any thread.</summary>
    public void Add(byte[] pcm)
    {
        if (pcm == null || pcm.Length == 0)
        {
            return;
        }

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            if (_buffer.BufferedDuration > MaxLag)
            {
                AutomatonDebug.Log($"VpsSoundPlayer.Add: {_buffer.BufferedDuration.TotalMilliseconds:0} ms behind; dropping the backlog to stay live");
                _buffer.ClearBuffer();
            }

            _buffer.AddSamples(pcm, 0, pcm.Length);
        }
    }

    public void Dispose()
    {
        WasapiPlayer? output;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            output = _output;
            _output = null;
        }

        AutomatonDebug.Log("VpsSoundPlayer.Dispose: stopping");
        try
        {
            output?.Stop();
            output?.Dispose();
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"VpsSoundPlayer.Dispose: {ex.Message}");
        }
    }
}
