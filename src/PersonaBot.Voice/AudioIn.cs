using System.Runtime.InteropServices;
using PortAudioSharp;

namespace PersonaBot.Voice;

/// <summary>
/// Records mono float samples at <see cref="SampleRate"/> from the default microphone through PortAudio, handing
/// each block to <see cref="Samples"/> on PortAudio's thread.
/// </summary>
public sealed class AudioIn : IDisposable
{
    public const int SampleRate = 16000;

    private readonly Action<string> _log;
    private readonly PortAudioSharp.Stream.Callback _callback;
    private PortAudioSharp.Stream? _stream;

    public AudioIn(Action<string> log)
    {
        ArgumentNullException.ThrowIfNull(log);
        _log = log;
        _callback = Record;
    }

    /// <summary>A block of samples has been recorded (called on PortAudio's thread; keep it quick).</summary>
    public event Action<float[]>? Samples;

    /// <summary>Whether there's a microphone to listen with.</summary>
    public static bool HasMicrophone => PortAudio.DefaultInputDevice != PortAudio.NoDevice;

    /// <summary>Opens the default microphone and starts recording.</summary>
    public void Start()
    {
        _log("AudioIn.Start enter");
        Stop();
        var device = PortAudio.DefaultInputDevice;
        if (device == PortAudio.NoDevice) throw new IOException("There's no microphone to listen with.");
        var info = PortAudio.GetDeviceInfo(device);
        var parameters = new StreamParameters
        {
            device = device,
            channelCount = 1,
            sampleFormat = SampleFormat.Float32,
            suggestedLatency = info.defaultLowInputLatency,
            hostApiSpecificStreamInfo = IntPtr.Zero
        };
        _stream = new PortAudioSharp.Stream(inParams: parameters, outParams: null, sampleRate: SampleRate, framesPerBuffer: 480,
            streamFlags: StreamFlags.ClipOff, callback: _callback, userData: IntPtr.Zero);
        _stream.Start();
        _log($"AudioIn.Start exit: recording from device {device} ({info.name}) at {SampleRate} Hz");
    }

    /// <summary>Stops recording and closes the microphone.</summary>
    public void Stop()
    {
        if (_stream == null) return;
        _log("AudioIn.Stop");
        try
        {
            _stream.Stop();
        }
        catch (PortAudioException ex)
        {
            _log("AudioIn.Stop: stop failed: " + ex.Message);
        }
        _stream.Dispose();
        _stream = null;
    }

    private StreamCallbackResult Record(IntPtr input, IntPtr output, uint frameCount, ref StreamCallbackTimeInfo timeInfo, StreamCallbackFlags statusFlags, IntPtr userData)
    {
        if (input == IntPtr.Zero || frameCount == 0) return StreamCallbackResult.Continue;
        var block = new float[frameCount];
        Marshal.Copy(input, block, 0, (int)frameCount);
        Samples?.Invoke(block);
        return StreamCallbackResult.Continue;
    }

    public void Dispose() => Stop();
}
