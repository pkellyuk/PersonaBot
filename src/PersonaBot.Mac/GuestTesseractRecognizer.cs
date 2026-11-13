using Automaton.Core.Services.ComputerUse;
using SkiaSharp;

namespace PersonaBot.Mac;

/// <summary>All image transfer and OCR take place through the guest shell; no shared folders.</summary>
public sealed class GuestTesseractRecognizer : ITextRecognizer
{
    private readonly IGuestShell _shell;

    public GuestTesseractRecognizer(IGuestShell shell)
    {
        _shell = shell ?? throw new ArgumentNullException(nameof(shell));
    }

    public int MaxImageDimension => 4096;

    public IReadOnlyList<OcrTextLine> Recognize(SKBitmap image)
    {
        ArgumentNullException.ThrowIfNull(image);
        MacLog.Write($"GuestTesseractRecognizer.Recognize enter: {image.Width}x{image.Height}");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var name = "/tmp/personabot-ocr-" + Guid.NewGuid().ToString("N");
        var encoded = Convert.ToBase64String(SkiaImages.EncodePng(image));
        try
        {
            RequireSuccess(_shell.ExecuteAsync(": > " + name + ".b64", timeout.Token).GetAwaiter().GetResult());
            foreach (var chunk in encoded.Chunk(16000))
            {
                RequireSuccess(_shell.ExecuteAsync("printf '%s' '" + new string(chunk) + "' >> " + name + ".b64", timeout.Token).GetAwaiter().GetResult());
            }
            var output = _shell.ExecuteAsync($"base64 -d {name}.b64 > {name}.png && tesseract {name}.png stdout --psm 11 tsv 2>/dev/null", timeout.Token).GetAwaiter().GetResult();
            RequireSuccess(output);
            var result = TesseractTsv.Parse(output);
            MacLog.Write($"GuestTesseractRecognizer.Recognize exit: {result.Count} lines");
            return result;
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                _shell.ExecuteAsync($"rm -f {name}.b64 {name}.png", cleanup.Token).GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException)
            {
                MacLog.Write("GuestTesseractRecognizer cleanup unavailable");
            }
        }
    }

    private static void RequireSuccess(string output)
    {
        if (!output.TrimEnd().EndsWith("Exit code: 0", StringComparison.Ordinal))
        {
            throw new IOException("Guest OCR transfer or Tesseract failed.");
        }
    }
}
