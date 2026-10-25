using System;
using System.Collections.Concurrent;
using System.Threading;
using Android.Media;
using Automaton.Core.Services;

namespace AndroidHelper;

/// <summary>
/// Plays the VPS's sound on the phone - the Computer screen's speaker button (XVPSAUDIO). Tenths of
/// a second of 16-bit PCM arrive over Wi-Fi; a streaming AudioTrack plays them from its own thread
/// (never the UI's: a blocking write there froze the app once). It starts with about a third of a
/// second in hand to ride out the network's jitter, and a backlog over a second is dropped rather
/// than heard late. Silence is never sent, so a gap simply plays as silence.
/// </summary>
public sealed class VpsSoundPlayer : IDisposable
{
    /// <summary>Chunks held before playing starts: about 0.3 s at a tenth of a second each.</summary>
    private const int Prefill = 3;

    /// <summary>More than this many waiting (a second) and the oldest go.</summary>
    private const int MaxQueued = 10;

    private readonly int _sampleRate;
    private readonly int _channels;
    private readonly BlockingCollection<byte[]> _queue = new(new ConcurrentQueue<byte[]>());
    private readonly CancellationTokenSource _stop = new();
    private readonly Thread _thread;
    private AudioTrack? _track;
    private long _dropped;

    public VpsSoundPlayer(int sampleRate, int channels)
    {
        AutomatonDebug.LogInfo($"VpsSoundPlayer: Constructor entry - {sampleRate} Hz, {channels} channel(s)");
        _sampleRate = sampleRate > 0 ? sampleRate : 24000;
        _channels = channels is 1 or 2 ? channels : 1;
        _thread = new Thread(Run) { IsBackground = true, Name = "VPS sound" };
        _thread.Start();
        AutomatonDebug.LogInfo("VpsSoundPlayer: Constructor exit");
    }

    /// <summary>Queues a chunk to play. Safe from any thread; never blocks.</summary>
    public void Add(byte[] pcm)
    {
        if (pcm == null || pcm.Length == 0 || _stop.IsCancellationRequested)
        {
            return;
        }

        while (_queue.Count >= MaxQueued && _queue.TryTake(out _))
        {
            var dropped = Interlocked.Increment(ref _dropped);
            if (dropped == 1 || dropped % 50 == 0)
            {
                AutomatonDebug.LogInfo($"VpsSoundPlayer.Add: over a second behind; dropped {dropped} chunk(s) so far to stay live");
            }
        }

        _queue.TryAdd(pcm);
    }

    public void Dispose()
    {
        AutomatonDebug.LogInfo("VpsSoundPlayer.Dispose: stopping");
        _stop.Cancel();
        _queue.CompleteAdding();
    }

    private void Run()
    {
        AutomatonDebug.LogInfo("VpsSoundPlayer.Run: Entry");
        try
        {
            var mask = _channels == 2 ? ChannelOut.Stereo : ChannelOut.Mono;
            var minimum = AudioTrack.GetMinBufferSize(_sampleRate, mask, Encoding.Pcm16bit);
            var size = Math.Max(minimum, _sampleRate * _channels * 2 / 2);
            _track = new AudioTrack.Builder()
                .SetAudioAttributes(new AudioAttributes.Builder()
                    .SetUsage(AudioUsageKind.Media)!
                    .SetContentType(AudioContentType.Music)!
                    .Build()!)!
                .SetAudioFormat(new AudioFormat.Builder()
                    .SetSampleRate(_sampleRate)!
                    .SetEncoding(Encoding.Pcm16bit)!
                    .SetChannelMask(mask)!
                    .Build()!)!
                .SetBufferSizeInBytes(size)!
                .SetTransferMode(AudioTrackMode.Stream)!
                .Build();

            // A third of a second in hand before the first sound, against the network's jitter.
            while (!_stop.IsCancellationRequested && _queue.Count < Prefill)
            {
                Thread.Sleep(20);
            }

            _track.Play();
            AutomatonDebug.LogInfo($"VpsSoundPlayer.Run: playing ({size} byte track buffer)");
            foreach (var pcm in _queue.GetConsumingEnumerable(_stop.Token))
            {
                // Blocking: the track paces this thread to real time.
                _track.Write(pcm, 0, pcm.Length);
            }
        }
        catch (OperationCanceledException)
        {
            // Stopped.
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"VpsSoundPlayer.Run: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            try
            {
                _track?.Stop();
                _track?.Release();
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogWarning($"VpsSoundPlayer.Run: releasing the track: {ex.Message}");
            }

            _track = null;
            AutomatonDebug.LogInfo($"VpsSoundPlayer.Run: Exit - {Interlocked.Read(ref _dropped)} chunk(s) dropped");
        }
    }
}
