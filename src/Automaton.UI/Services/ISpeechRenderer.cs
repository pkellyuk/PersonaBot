using System.Threading;
using System.Threading.Tasks;

namespace Automaton.UI.Services;

/// <summary>
/// Synthesised speech as bytes rather than sound.
///
/// An optional capability on top of <see cref="ITextToSpeechService"/>, in the same
/// shape as <see cref="ICaptureGating"/>: the interface exists because some
/// implementations can do this and some cannot, and the caller degrades rather than
/// requiring it. <c>ITextToSpeechService</c> itself can only reach the local sound card,
/// which is no use when the listener is holding a phone in another room.
/// </summary>
public interface ISpeechRenderer
{
    /// <summary>
    /// Renders <paramref name="text"/> to a WAV file in memory. Returns null when the
    /// engine could not produce audio - the caller is expected to carry on with text.
    /// </summary>
    Task<RenderedSpeech?> RenderAsync(string text, CancellationToken cancellationToken = default);
}

/// <summary>A synthesised utterance: the WAV bytes and the shape of the samples inside.</summary>
public sealed class RenderedSpeech
{
    public required byte[] Wav { get; init; }
    public required int SampleRate { get; init; }
    public required int Channels { get; init; }
    public required int BitsPerSample { get; init; }
}
