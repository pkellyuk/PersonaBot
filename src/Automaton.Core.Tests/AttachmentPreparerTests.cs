using System;
using System.IO;
using Automaton.Core.Models;
using Automaton.Core.Services;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Metadata.Profiles.Exif;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;

namespace Automaton.Core.Tests;

/// <summary>
/// How attachments are prepared before they go to a chat - at the desk and, since XPHONEATTACH,
/// from the phone, whose camera stores a portrait photo on its side with an EXIF "rotate me".
/// </summary>
public sealed class AttachmentPreparerTests
{
    [Fact]
    public void A_photo_tagged_to_rotate_comes_out_upright()
    {
        // 200 wide, 100 high, tagged "rotate 90 degrees clockwise to view" (orientation 6), as a
        // phone stores a portrait shot: upright, it is 100 wide and 200 high.
        using var stored = new Image<Rgb24>(200, 100, new Rgb24(200, 30, 30));
        stored.Metadata.ExifProfile = new ExifProfile();
        stored.Metadata.ExifProfile.SetValue(ExifTag.Orientation, (ushort)6);
        using var file = new MemoryStream();
        stored.SaveAsJpeg(file);

        var prepared = AttachmentPreparer.Prepare("portrait.jpg", file.ToArray());

        Assert.Equal(ChatAttachmentKind.Image, prepared.Kind);
        Assert.Null(prepared.Error);
        using var sent = Image.Load(Convert.FromBase64String(prepared.Base64Data!));
        Assert.Equal(100, sent.Width);
        Assert.Equal(200, sent.Height);
    }

    [Fact]
    public void A_text_file_is_inlined()
    {
        var prepared = AttachmentPreparer.Prepare("notes.txt", System.Text.Encoding.UTF8.GetBytes("hello from the phone"));

        Assert.Equal(ChatAttachmentKind.Text, prepared.Kind);
        Assert.Contains("hello from the phone", prepared.TextContent);
    }
}
