using Automaton.Core.Models;
using Automaton.Core.Services;
using SkiaSharp;
using Xunit;

namespace Automaton.Core.Tests;

public sealed class AttachmentPreparerTests
{
    private static byte[] Fixture(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Attachments", "Fixtures", name));

    [Theory]
    [InlineData(1, 80, 40, "red")]
    [InlineData(2, 80, 40, "green")]
    [InlineData(3, 80, 40, "yellow")]
    [InlineData(4, 80, 40, "blue")]
    [InlineData(5, 40, 80, "red")]
    [InlineData(6, 40, 80, "blue")]
    [InlineData(7, 40, 80, "yellow")]
    [InlineData(8, 40, 80, "green")]
    public void Phone_photo_orientation_is_applied_to_dimensions_and_pixels(int origin, int width, int height, string topLeft)
    {
        var prepared = AttachmentPreparer.Prepare("portrait.jpg", Fixture($"orientation-{origin}.jpg"));
        Assert.Null(prepared.Error); Assert.Equal(ChatAttachmentKind.Image, prepared.Kind);
        using var image = SKBitmap.Decode(Convert.FromBase64String(prepared.Base64Data!));
        Assert.Equal(width, image.Width); Assert.Equal(height, image.Height);
        var expected = topLeft switch { "red" => SKColors.Red, "green" => new SKColor(0, 128, 0), "blue" => SKColors.Blue, _ => SKColors.Yellow };
        var pixel = image.GetPixel(5, 5);
        Assert.InRange(Math.Abs(pixel.Red - expected.Red), 0, 15);
        Assert.InRange(Math.Abs(pixel.Green - expected.Green), 0, 15);
        Assert.InRange(Math.Abs(pixel.Blue - expected.Blue), 0, 15);
    }

    [Theory]
    [InlineData("quadrants.png", "image/png")]
    [InlineData("quadrants.bmp", "image/jpeg")]
    [InlineData("quadrants.gif", "image/jpeg")]
    [InlineData("quadrants.webp", "image/jpeg")]
    [InlineData("quadrants.tiff", "image/jpeg")]
    [InlineData("multipage.tiff", "image/jpeg")]
    [InlineData("animated.gif", "image/jpeg")]
    public void Supported_formats_produce_readable_bounded_static_images(string file, string mediaType)
    {
        var bytes = Fixture(file); AttachmentImageCodec.ValidateHeaders(bytes);
        var prepared = AttachmentPreparer.Prepare(file, bytes);
        Assert.Null(prepared.Error); Assert.Equal(mediaType, prepared.MediaType); Assert.Equal(bytes.Length, prepared.ByteSize);
        using var image = SKBitmap.Decode(Convert.FromBase64String(prepared.Base64Data!));
        Assert.Equal(80, image.Width); Assert.Equal(40, image.Height);
        Assert.InRange(image.GetPixel(5, 5).Red, (byte)240, (byte)255);
    }

    [Fact]
    public void Png_transparency_is_preserved()
    {
        var prepared = AttachmentPreparer.Prepare("alpha.png", Fixture("alpha.png"));
        using var image = SKBitmap.Decode(Convert.FromBase64String(prepared.Base64Data!));
        Assert.InRange(image.GetPixel(1, 1).Alpha, (byte)89, (byte)91);
    }

    [Theory]
    [InlineData("too-many-frames.gif")]
    [InlineData("too-many-pages.tiff")]
    public void Long_animations_and_many_page_tiffs_send_their_first_frame(string file)
    {
        // Only the first frame is ever decoded, so the frames after it cost nothing and are no
        // reason to refuse the attachment.
        var bytes = Fixture(file);
        AttachmentImageCodec.ValidateHeaders(bytes);
        var prepared = AttachmentPreparer.Prepare(file, bytes);
        Assert.Null(prepared.Error);
        Assert.Equal("image/jpeg", prepared.MediaType);
        using var image = SKBitmap.Decode(Convert.FromBase64String(prepared.Base64Data!));
        Assert.NotNull(image);
    }

    [Fact]
    public void A_photo_over_the_pixel_budget_is_decoded_smaller_and_keeps_its_content()
    {
        // 9600x7200 is 69 megapixels: over the budget, as a 108 or 200 megapixel phone photo is.
        using var original = new SKBitmap(9600, 7200, SKColorType.Rgba8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(original))
        {
            canvas.Clear(SKColors.Blue);
            using var red = new SKPaint { Color = SKColors.Red };
            canvas.DrawRect(0, 0, 4800, 3600, red);
        }

        using var encoded = original.Encode(SKEncodedImageFormat.Jpeg, 80);
        var bytes = encoded.ToArray();
        AttachmentImageCodec.ValidateHeaders(bytes);

        var prepared = AttachmentPreparer.Prepare("huge-photo.jpg", bytes);

        Assert.Null(prepared.Error);
        using var image = SKBitmap.Decode(Convert.FromBase64String(prepared.Base64Data!));
        Assert.Equal(AttachmentPreparer.MaxImageEdge, Math.Max(image.Width, image.Height));
        Assert.Equal(4d / 3, (double)image.Width / image.Height, 2);
        Assert.InRange(image.GetPixel(10, 10).Red, (byte)200, (byte)255);
        Assert.InRange(image.GetPixel(image.Width - 10, image.Height - 10).Blue, (byte)200, (byte)255);
    }

    [Fact]
    public void An_image_over_the_pixel_budget_that_cannot_be_decoded_smaller_is_refused()
    {
        // PNG has no reduced-size decode, so a 69 megapixel one would need all of its pixels.
        using var original = new SKBitmap(9600, 7200, SKColorType.Rgba8888, SKAlphaType.Premul);
        original.Erase(SKColors.Green);
        using var encoded = original.Encode(SKEncodedImageFormat.Png, 100);
        var bytes = encoded.ToArray();

        Assert.Contains("decoded-frame budget", Assert.Throws<ArgumentException>(() => AttachmentImageCodec.ValidateHeaders(bytes)).Message);
        Assert.NotNull(AttachmentPreparer.Prepare("huge.png", bytes).Error);
    }

    [Theory]
    [InlineData(1, 80, 40)]
    [InlineData(2, 80, 40)]
    [InlineData(3, 80, 40)]
    [InlineData(4, 80, 40)]
    [InlineData(5, 40, 80)]
    [InlineData(6, 40, 80)]
    [InlineData(7, 40, 80)]
    [InlineData(8, 40, 80)]
    public void Tiff_orientation_matches_the_phone_photo_orientation(int origin, int width, int height)
    {
        var prepared = AttachmentPreparer.Prepare("scan.tiff", Fixture($"tiff-orientation-{origin}.tiff"));
        Assert.Null(prepared.Error);
        using var image = SKBitmap.Decode(Convert.FromBase64String(prepared.Base64Data!));
        Assert.Equal(width, image.Width); Assert.Equal(height, image.Height);
        var jpg = AttachmentPreparer.Prepare("photo.jpg", Fixture($"orientation-{origin}.jpg"));
        using var expected = SKBitmap.Decode(Convert.FromBase64String(jpg.Base64Data!));
        var actualPixel = image.GetPixel(5, 5); var expectedPixel = expected.GetPixel(5, 5);
        Assert.InRange(Math.Abs(actualPixel.Red - expectedPixel.Red), 0, 15);
        Assert.InRange(Math.Abs(actualPixel.Green - expectedPixel.Green), 0, 15);
        Assert.InRange(Math.Abs(actualPixel.Blue - expectedPixel.Blue), 0, 15);
    }

    [Fact]
    public void Large_noisy_images_fit_the_wire_budget_without_upscaling()
    {
        using var original = new SKBitmap(2000, 1700); var random = new Random(17);
        var colours = new SKColor[original.Width * original.Height];
        for (var i = 0; i < colours.Length; i++) colours[i] = new SKColor((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256));
        original.Pixels = colours;
        using var encoded = original.Encode(SKEncodedImageFormat.Png, 100);
        var prepared = AttachmentPreparer.Prepare("noise.png", encoded.ToArray());
        Assert.Null(prepared.Error); var sent = Convert.FromBase64String(prepared.Base64Data!);
        Assert.InRange(sent.Length, 1, 260 * 1024);
        using var image = SKBitmap.Decode(sent); Assert.True(Math.Max(image.Width, image.Height) <= AttachmentPreparer.MaxImageEdge);
    }

    [Fact]
    public void Corrupt_images_report_an_attachment_error_and_nonimages_remain_text_or_staged()
    {
        Assert.NotNull(AttachmentPreparer.Prepare("broken.png", [137, 80, 78, 71]).Error);
        var bytes = System.Text.Encoding.UTF8.GetBytes("hello from the phone"); AttachmentImageCodec.ValidateHeaders(bytes);
        Assert.Equal("hello from the phone", AttachmentPreparer.Prepare("notes.txt", bytes).TextContent);
        Assert.Equal(ChatAttachmentKind.Staged, AttachmentPreparer.Prepare("file.pdf", [1, 2, 3]).Kind);
    }
}
