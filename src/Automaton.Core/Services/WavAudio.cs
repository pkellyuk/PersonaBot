using System.Text;

namespace Automaton.Core.Services;

/// <summary>
/// The 44-byte RIFF/WAVE header, read and written.
///
/// Both ends of the director audio link need this - the desktop wraps synthesised PCM
/// on the way out and the phone unwraps it on the way in, and vice versa for dictation -
/// so it lives here and is linked into the phone app alongside the protocol.
///
/// Only uncompressed PCM is handled, which is all the link carries.
/// </summary>
public static class WavAudio
{
    private const int HeaderBytes = 44;
    private const int PcmFormatTag = 1;

    /// <summary>The shape of the samples in a WAV file.</summary>
    public sealed class WavFormat
    {
        public int SampleRate { get; init; }
        public int Channels { get; init; }
        public int BitsPerSample { get; init; }

        /// <summary>Byte offset of the first sample within the file.</summary>
        public int DataOffset { get; init; }

        /// <summary>Length of the sample data in bytes.</summary>
        public int DataLength { get; init; }

        public int DurationMs => SampleRate <= 0 || Channels <= 0 || BitsPerSample <= 0
            ? 0
            : (int)(DataLength * 1000L / (SampleRate * Channels * (BitsPerSample / 8)));
    }

    /// <summary>
    /// Wraps raw PCM samples in a WAV container.
    /// </summary>
    public static byte[] WriteWav(byte[] pcm, int sampleRate, int channels, int bitsPerSample)
    {
        AutomatonDebug.Log($"WavAudio.WriteWav: Entry - pcmBytes={pcm?.Length ?? -1}, sampleRate={sampleRate}, channels={channels}, bits={bitsPerSample}");

        if (pcm == null)
        {
            AutomatonDebug.LogError("WavAudio.WriteWav: pcm is null");
            throw new ArgumentNullException(nameof(pcm));
        }

        if (sampleRate <= 0)
        {
            AutomatonDebug.LogError($"WavAudio.WriteWav: sampleRate is {sampleRate}");
            throw new ArgumentOutOfRangeException(nameof(sampleRate));
        }

        if (channels <= 0)
        {
            AutomatonDebug.LogError($"WavAudio.WriteWav: channels is {channels}");
            throw new ArgumentOutOfRangeException(nameof(channels));
        }

        if (bitsPerSample <= 0 || bitsPerSample % 8 != 0)
        {
            AutomatonDebug.LogError($"WavAudio.WriteWav: bitsPerSample is {bitsPerSample}");
            throw new ArgumentOutOfRangeException(nameof(bitsPerSample));
        }

        var blockAlign = channels * (bitsPerSample / 8);
        var byteRate = sampleRate * blockAlign;

        var wav = new byte[HeaderBytes + pcm.Length];
        using (var stream = new MemoryStream(wav))
        using (var writer = new BinaryWriter(stream, Encoding.ASCII))
        {
            writer.Write(Encoding.ASCII.GetBytes("RIFF"));
            writer.Write(36 + pcm.Length);
            writer.Write(Encoding.ASCII.GetBytes("WAVE"));

            writer.Write(Encoding.ASCII.GetBytes("fmt "));
            writer.Write(16);
            writer.Write((short)PcmFormatTag);
            writer.Write((short)channels);
            writer.Write(sampleRate);
            writer.Write(byteRate);
            writer.Write((short)blockAlign);
            writer.Write((short)bitsPerSample);

            writer.Write(Encoding.ASCII.GetBytes("data"));
            writer.Write(pcm.Length);
            writer.Write(pcm);
        }

        AutomatonDebug.Log($"WavAudio.WriteWav: Exiting - totalBytes={wav.Length}");
        return wav;
    }

    /// <summary>
    /// Reads the format out of a WAV file. Walks the chunk list rather than assuming a
    /// 44-byte header, because synthesisers commonly insert a LIST or fact chunk before
    /// the data.
    /// </summary>
    public static bool TryReadFormat(byte[] wav, out WavFormat? format)
    {
        AutomatonDebug.Log($"WavAudio.TryReadFormat: Entry - bytes={wav?.Length ?? -1}");
        format = null;

        if (wav == null || wav.Length < 12)
        {
            AutomatonDebug.LogWarning("WavAudio.TryReadFormat: Exiting - too short to be a WAV");
            return false;
        }

        if (Encoding.ASCII.GetString(wav, 0, 4) != "RIFF" || Encoding.ASCII.GetString(wav, 8, 4) != "WAVE")
        {
            AutomatonDebug.LogWarning("WavAudio.TryReadFormat: Exiting - not a RIFF/WAVE file");
            return false;
        }

        var sampleRate = 0;
        var channels = 0;
        var bits = 0;
        var offset = 12;

        while (offset + 8 <= wav.Length)
        {
            var chunkId = Encoding.ASCII.GetString(wav, offset, 4);
            var chunkSize = BitConverter.ToInt32(wav, offset + 4);
            var chunkBody = offset + 8;

            if (chunkSize < 0 || chunkBody + chunkSize > wav.Length)
            {
                // A truncated final chunk still describes what is there; clamp rather
                // than reject, so a cut-short clip is transcribed instead of dropped.
                chunkSize = wav.Length - chunkBody;
            }

            if (chunkId == "fmt " && chunkSize >= 16)
            {
                channels = BitConverter.ToInt16(wav, chunkBody + 2);
                sampleRate = BitConverter.ToInt32(wav, chunkBody + 4);
                bits = BitConverter.ToInt16(wav, chunkBody + 14);
            }
            else if (chunkId == "data")
            {
                if (sampleRate <= 0 || channels <= 0 || bits <= 0)
                {
                    AutomatonDebug.LogWarning("WavAudio.TryReadFormat: Exiting - data chunk before a usable fmt chunk");
                    return false;
                }

                format = new WavFormat
                {
                    SampleRate = sampleRate,
                    Channels = channels,
                    BitsPerSample = bits,
                    DataOffset = chunkBody,
                    DataLength = chunkSize
                };

                AutomatonDebug.Log($"WavAudio.TryReadFormat: Exiting - {sampleRate}Hz, {channels}ch, {bits}bit, dataBytes={chunkSize}");
                return true;
            }

            // Chunks are word aligned: an odd size is followed by a pad byte.
            offset = chunkBody + chunkSize + (chunkSize % 2);
        }

        AutomatonDebug.LogWarning("WavAudio.TryReadFormat: Exiting - no data chunk found");
        return false;
    }

    /// <summary>
    /// Extracts the raw samples from a WAV file. Returns an empty array when the file
    /// cannot be read.
    /// </summary>
    public static byte[] ReadPcm(byte[] wav, out WavFormat? format)
    {
        if (!TryReadFormat(wav, out format) || format == null)
        {
            return [];
        }

        var pcm = new byte[format.DataLength];
        Buffer.BlockCopy(wav, format.DataOffset, pcm, 0, format.DataLength);
        return pcm;
    }
}
