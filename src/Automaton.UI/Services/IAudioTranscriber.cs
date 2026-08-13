using System.Threading.Tasks;

namespace Automaton.UI.Services;

/// <summary>
/// Transcribes a clip that is already in memory, with no capture device involved.
///
/// The third optional capability on a recognition service, alongside
/// <see cref="ICaptureGating"/>: it exists so a caller can ask "can you transcribe this
/// for me?" without knowing which provider is configured, and without the Windows-only
/// Whisper type leaking into code that has to compile everywhere.
///
/// Because nothing here opens the microphone, this can run while someone at the machine
/// is dictating - it does not disturb the live recogniser at all.
/// </summary>
public interface IAudioTranscriber
{
    /// <summary>
    /// Returns the recognised text, or null when transcription failed. An empty string
    /// means it worked and heard nothing.
    /// </summary>
    Task<string?> TranscribeWavAsync(byte[] wavData, string fileName = "audio.wav");

    /// <summary>
    /// Whether transcription would actually work right now.
    ///
    /// Existing is not the same as working: the Whisper implementation is an HTTP
    /// client, and constructing one says nothing about whether whisper-server is
    /// running. A device that answers "yes" to hosting a Director and then cannot hear
    /// anything is worse than one that never offered.
    /// </summary>
    Task<bool> IsAvailableAsync();
}
