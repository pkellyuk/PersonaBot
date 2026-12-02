using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PersonaBot;

internal static class ChatAlertChime
{
    private const int SampleRate = 24000;
    private const int SamplesPerNote = SampleRate * 160 / 1000;

    internal static Task PlayAsync(double volume) => Task.Run(async () =>
    {
        try
        {
            var wave = MakeWave(volume);
            if (OperatingSystem.IsWindows())
            {
                const uint memoryWithoutFallback = 0x0004 | 0x0002;
                if (!PlaySound(wave, IntPtr.Zero, memoryWithoutFallback))
                    Trace.TraceWarning("The chat alert chime could not be played.");
            }
            else if (OperatingSystem.IsMacOS())
            {
                var path = Path.Combine(Path.GetTempPath(), $"personabot-chime-{Guid.NewGuid():N}.wav");
                try
                {
                    await File.WriteAllBytesAsync(path, wave);
                    var start = new ProcessStartInfo("/usr/bin/afplay") { UseShellExecute = false };
                    start.ArgumentList.Add(path);
                    using var player = Process.Start(start);
                    if (player != null) await player.WaitForExitAsync();
                }
                finally { File.Delete(path); }
            }
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"The chat alert chime could not be played: {ex.Message}");
        }
    });

    private static byte[] MakeWave(double volume)
    {
        double[] notes = [523.25, 659.25, 783.99];
        var dataLength = notes.Length * SamplesPerNote * sizeof(short);
        using var stream = new MemoryStream();
        using var wave = new BinaryWriter(stream);
        wave.Write("RIFF"u8);
        wave.Write(36 + dataLength);
        wave.Write("WAVEfmt "u8);
        wave.Write(16);
        wave.Write((short)1); // PCM
        wave.Write((short)1); // mono
        wave.Write(SampleRate);
        wave.Write(SampleRate * sizeof(short));
        wave.Write((short)sizeof(short));
        wave.Write((short)16);
        wave.Write("data"u8);
        wave.Write(dataLength);
        foreach (var note in notes)
        {
            for (var i = 0; i < SamplesPerNote; i++)
            {
                var envelope = Math.Min(1, i / (SampleRate * 0.012)) * Math.Pow(1 - i / (double)SamplesPerNote, 2);
                var phase = 2 * Math.PI * note * i / SampleRate;
                wave.Write((short)(short.MaxValue * 0.26 * volume * envelope * (Math.Sin(phase) + 0.15 * Math.Sin(phase * 2))));
            }
        }
        return stream.ToArray();
    }

    [DllImport("winmm.dll", EntryPoint = "PlaySoundW", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PlaySound(byte[] sound, IntPtr module, uint flags);
}
