using Automaton.Core.Services.ComputerUse;
using SkiaSharp;

namespace PersonaBot.Android.Proot;

/// <summary>
/// cu_find's text reader on Android: Tesseract inside the guest, reading word boxes from its TSV
/// output. It runs in the Linux userland, so the phone's own OCR services are never involved.
/// </summary>
public sealed class TesseractRecognizer : ITextRecognizer
{
    private readonly ProotHost _host;
    private readonly ProotControl _shell;

    public TesseractRecognizer(ProotHost host, ProotControl shell)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _shell = shell ?? throw new ArgumentNullException(nameof(shell));
    }

    public int MaxImageDimension => 4096;

    public IReadOnlyList<OcrTextLine> Recognize(SKBitmap image)
    {
        ArgumentNullException.ThrowIfNull(image);
        PersonaBotLog.Info($"TesseractRecognizer.Recognize enter: {image.Width}x{image.Height}");
        var name = "/tmp/personabot-ocr-" + Guid.NewGuid().ToString("N") + ".png";
        var path = _host.HostPath(name);
        File.WriteAllBytes(path, SkiaImages.EncodePng(image));
        try
        {
            var (code, output) = _shell.RunAsync($"tesseract {name} stdout --psm 11 tsv 2>/dev/null", TimeSpan.FromSeconds(60)).GetAwaiter().GetResult();
            if (code != 0)
            {
                throw new IOException("Tesseract could not read the screen: " + output);
            }
            var lines = TesseractTsv.Parse(output);
            PersonaBotLog.Info($"TesseractRecognizer.Recognize exit: {lines.Count} line(s)");
            return lines;
        }
        finally
        {
            File.Delete(path);
        }
    }
}
