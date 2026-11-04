using BitMiracle.LibTiff.Classic;
using SkiaSharp;
using Orientation = BitMiracle.LibTiff.Classic.Orientation;

namespace Automaton.Core.Services;

/// <summary>Shared, bounded static-image decoding for desktop, terminal and phone attachments.</summary>
public static class AttachmentImageCodec
{
    public const long MaxDecodedPixels = 64L * 1024 * 1024;
    public const int MaxFrames = 64;

    private static bool IsTiff(byte[] bytes) => bytes.Length >= 4 &&
        ((bytes[0] == 73 && bytes[1] == 73 && bytes[2] == 42 && bytes[3] == 0) ||
         (bytes[0] == 77 && bytes[1] == 77 && bytes[2] == 0 && bytes[3] == 42));

    /// <summary>Checks dimensions before allocating decoded pixels. Non-images are allowed.</summary>
    public static void ValidateHeaders(byte[] bytes)
    {
        if (IsTiff(bytes)) { using var stream = new MemoryStream(bytes, false); using var tiff = OpenTiff(stream); ValidateTiff(tiff); return; }
        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data);
        if (codec != null) Validate(codec.Info.Width, codec.Info.Height, Math.Max(1, codec.FrameCount));
    }

    private static void Validate(int width, int height, int frames)
    {
        if (width <= 0 || height <= 0 || frames > MaxFrames || (long)width * height > MaxDecodedPixels / frames)
            throw new ArgumentException("The image exceeds the 64 megapixel decoded-frame budget or 64-frame limit.");
    }

    internal static SKBitmap Decode(byte[] bytes)
    {
        if (IsTiff(bytes)) return DecodeTiff(bytes);
        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data) ?? throw new ArgumentException("Unsupported or invalid image data.");
        Validate(codec.Info.Width, codec.Info.Height, Math.Max(1, codec.FrameCount));
        using var bitmap = new SKBitmap(new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
        if (codec.GetPixels(bitmap.Info, bitmap.GetPixels()) != SKCodecResult.Success)
            throw new ArgumentException("The image pixels are incomplete or corrupt.");
        return Orient(bitmap, (int)codec.EncodedOrigin);
    }

    private static Tiff OpenTiff(Stream stream) => Tiff.ClientOpen("attachment", "r", stream, new TiffStream())
        ?? throw new ArgumentException("Invalid TIFF image.");

    private static void ValidateTiff(Tiff tiff)
    {
        long pixels = 0; var frames = 0;
        do
        {
            var width = tiff.GetField(TiffTag.IMAGEWIDTH)?[0].ToInt() ?? 0;
            var height = tiff.GetField(TiffTag.IMAGELENGTH)?[0].ToInt() ?? 0;
            Validate(width, height, 1);
            pixels += (long)width * height;
            if (++frames > MaxFrames || pixels > MaxDecodedPixels)
                throw new ArgumentException("The image exceeds the 64 megapixel decoded-frame budget or 64-frame limit.");
        } while (tiff.ReadDirectory());
        if (!tiff.SetDirectory(0)) throw new ArgumentException("Invalid TIFF image directory.");
    }

    private static SKBitmap DecodeTiff(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes, false); using var tiff = OpenTiff(stream);
        ValidateTiff(tiff);
        var width = tiff.GetField(TiffTag.IMAGEWIDTH)[0].ToInt();
        var height = tiff.GetField(TiffTag.IMAGELENGTH)[0].ToInt();
        var origin = tiff.GetFieldDefaulted(TiffTag.ORIENTATION)[0].ToInt();
        // Apply all eight orientations ourselves, including the transposed ones.
        tiff.SetField(TiffTag.ORIENTATION, Orientation.TOPLEFT);
        var raster = new int[checked(width * height)];
        if (!tiff.ReadRGBAImageOriented(width, height, raster, Orientation.TOPLEFT))
            throw new ArgumentException("The TIFF pixels could not be decoded.");
        using var bitmap = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
        // LibTiff returns associated (premultiplied) RGBA. Copy channels directly;
        // SetPixel would multiply translucent colours a second time.
        var rgba = new byte[checked(raster.Length * 4)];
        for (var i = 0; i < raster.Length; i++)
        {
            rgba[i * 4] = (byte)Tiff.GetR(raster[i]); rgba[i * 4 + 1] = (byte)Tiff.GetG(raster[i]);
            rgba[i * 4 + 2] = (byte)Tiff.GetB(raster[i]); rgba[i * 4 + 3] = (byte)Tiff.GetA(raster[i]);
        }
        System.Runtime.InteropServices.Marshal.Copy(rgba, 0, bitmap.GetPixels(), rgba.Length);
        return Orient(bitmap, origin);
    }

    private static SKBitmap Orient(SKBitmap image, int origin)
    {
        var w = image.Width; var h = image.Height;
        var result = new SKBitmap(origin is >= 5 and <= 8 ? h : w, origin is >= 5 and <= 8 ? w : h,
            SKColorType.Rgba8888, SKAlphaType.Premul);
        try
        {
            using var canvas = new SKCanvas(result); canvas.Clear(SKColors.Transparent);
            var matrix = origin switch
            {
                2 => new SKMatrix(-1, 0, w, 0, 1, 0, 0, 0, 1),
                3 => new SKMatrix(-1, 0, w, 0, -1, h, 0, 0, 1),
                4 => new SKMatrix(1, 0, 0, 0, -1, h, 0, 0, 1),
                5 => new SKMatrix(0, 1, 0, 1, 0, 0, 0, 0, 1),
                6 => new SKMatrix(0, -1, h, 1, 0, 0, 0, 0, 1),
                7 => new SKMatrix(0, -1, h, -1, 0, w, 0, 0, 1),
                8 => new SKMatrix(0, 1, 0, -1, 0, w, 0, 0, 1),
                _ => SKMatrix.Identity
            };
            canvas.SetMatrix(matrix); canvas.DrawBitmap(image, 0, 0); return result;
        }
        catch { result.Dispose(); throw; }
    }

    internal static SKBitmap ResizeToFit(SKBitmap image, int maxEdge)
    {
        var scale = Math.Min(1d, (double)maxEdge / Math.Max(image.Width, image.Height));
        var result = new SKBitmap(Math.Max(1, (int)Math.Round(image.Width * scale)), Math.Max(1, (int)Math.Round(image.Height * scale)),
            SKColorType.Rgba8888, SKAlphaType.Premul);
        try
        {
            using var canvas = new SKCanvas(result); canvas.Clear(SKColors.Transparent);
            using var source = SKImage.FromBitmap(image);
            canvas.DrawImage(source, new SKRect(0, 0, result.Width, result.Height),
                new SKSamplingOptions(SKCubicResampler.Mitchell));
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    internal static byte[] Encode(SKBitmap image, bool png, int quality)
    {
        // JPEG has no alpha; a white matte keeps transparent screenshots readable.
        using var flattened = png ? null : new SKBitmap(image.Width, image.Height, SKColorType.Rgba8888, SKAlphaType.Opaque);
        if (flattened != null) { using var canvas = new SKCanvas(flattened); canvas.Clear(SKColors.White); canvas.DrawBitmap(image, 0, 0); }
        using var encoded = (flattened ?? image).Encode(png ? SKEncodedImageFormat.Png : SKEncodedImageFormat.Jpeg, quality)
            ?? throw new ArgumentException("The image could not be encoded.");
        return encoded.ToArray();
    }
}
