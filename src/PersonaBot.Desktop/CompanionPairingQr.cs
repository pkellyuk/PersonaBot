using ZXing;
using ZXing.Common;
using ZXing.QrCode;

namespace PersonaBot;

internal static class CompanionPairingQr
{
    private const string Prefix = "PersonaBot:";

    public static BitMatrix Encode(string code, int size) =>
        new QRCodeWriter().encode(Prefix + code, BarcodeFormat.QR_CODE, size, size);

    public static string? Decode(byte[] luma, int width, int height)
    {
        if (width <= 0 || height <= 0 || (long)width * height > luma.Length) return null;
        var source = new PlanarYUVLuminanceSource(luma, width, height, 0, 0, width, height, false);
        ZXing.Result? result;
        try { result = new QRCodeReader().decode(new BinaryBitmap(new HybridBinarizer(source))); }
        catch (ReaderException) { return null; }
        if (result?.Text is not { Length: <= 150 } payload || !payload.StartsWith(Prefix, StringComparison.Ordinal))
            return null;
        var code = payload[Prefix.Length..];
        try { ScreenPreviewProtocol.ParseCode(code); return code; }
        catch (System.FormatException) { return null; }
    }
}
