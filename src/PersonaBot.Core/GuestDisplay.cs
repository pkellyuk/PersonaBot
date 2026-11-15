namespace PersonaBot;

/// <summary>A BGRA, opaque desktop image. Pixels remain valid until the stream advances again.</summary>
public sealed record GuestDisplayFrame(int Width, int Height, ReadOnlyMemory<byte> Pixels);

/// <summary>Optional live display, independent of PNG screenshots used by tools and attachments.</summary>
public interface IGuestDisplayStream
{
    /// <summary>
    /// A full image followed by changed images. Awaiting the consumer bounds memory and provides
    /// backpressure; idle desktops wait for changes. Cancellation closes this viewer's connection.
    /// </summary>
    IAsyncEnumerable<GuestDisplayFrame> StreamDisplayAsync(CancellationToken token);
}
