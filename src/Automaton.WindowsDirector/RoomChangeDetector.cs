using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Automaton.Core.Services;

namespace Automaton.WindowsDirector;

/// <summary>How one frame differs from the one before it.</summary>
/// <param name="Motion">
/// Mean absolute change per cell, in greyscale levels out of 255, with any overall
/// lightening or darkening removed first.
/// </param>
/// <param name="Brightness">
/// The overall lightening or darkening that was removed, signed. Positive is brighter.
/// </param>
/// <param name="IsFirst">True when there was no previous frame, so nothing was compared.</param>
public readonly record struct RoomChange(double Motion, double Brightness, bool IsFirst);

/// <summary>
/// Decides, locally and almost for free, whether a frame is worth anyone's attention.
///
/// This is the whole reason the room watch does not cost a vision turn every twenty
/// seconds. An empty room produces a frame identical to the last one but for sensor
/// noise, and comparing two small greyscale thumbnails costs microseconds where sending
/// the frame costs an upload and a model call. Almost every frame dies here.
///
/// The two scores are separate on purpose:
///
/// <list type="bullet">
/// <item><b>Motion</b> is measured after subtracting the mean change across the whole
/// picture. A webcam re-balancing its exposure shifts every cell by roughly the same
/// amount, and without that subtraction it reads as the entire room moving at once.</item>
/// <item><b>Brightness</b> is that mean change on its own, because a light going on or a
/// curtain being drawn is genuinely news even though nothing in the room moved.</item>
/// </list>
///
/// Deliberately free of any graphics device or camera, so
/// <c>Automaton.WindowsDirectorCheck</c> can feed it constructed images and assert what
/// it says about them.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class RoomChangeDetector
{
    /// <summary>
    /// The thumbnail the comparison runs on.
    ///
    /// Small on purpose, and not only for speed: at this size a single pixel covers a
    /// couple of centimetres of room, so sensor noise averages away while a hand moving
    /// through the shot still lights up several cells. Comparing full frames would be
    /// measuring the noise.
    /// </summary>
    public const int ThumbnailWidth = 64;
    public const int ThumbnailHeight = 48;

    private byte[]? _baseline;

    /// <summary>True once a frame has been seen, so the next one has something to compare with.</summary>
    public bool HasBaseline => _baseline != null;

    /// <summary>
    /// Compares a frame with the last one accepted, and makes it the new baseline.
    ///
    /// The baseline moves every time, including for frames that did not trip anything.
    /// Holding it still until something tripped would let a room change by a hair a
    /// minute for an hour without ever being noticed - each step below the threshold, the
    /// total nowhere near it.
    /// </summary>
    /// <param name="encodedFrame">The frame as the camera produced it.</param>
    public RoomChange Compare(byte[] encodedFrame)
    {
        AutomatonDebug.Log($"RoomChangeDetector.Compare: Entry - {encodedFrame?.Length ?? -1} byte(s)");

        if (encodedFrame == null || encodedFrame.Length == 0)
        {
            AutomatonDebug.LogError("RoomChangeDetector.Compare: Exit - the frame carries no bytes");
            return new RoomChange(0d, 0d, IsFirst: false);
        }

        byte[] thumbnail;
        try
        {
            thumbnail = Reduce(encodedFrame);
        }
        catch (Exception ex)
        {
            // An undecodable frame is not a changed room. Reporting no change drops it,
            // which is the right outcome: there is nothing in it for a model to look at.
            AutomatonDebug.LogError($"RoomChangeDetector.Compare: Exit - {ex.GetType().Name}: {ex.Message}");
            return new RoomChange(0d, 0d, IsFirst: false);
        }

        var previous = _baseline;
        _baseline = thumbnail;

        if (previous == null)
        {
            AutomatonDebug.LogInfo("RoomChangeDetector.Compare: Exit - first frame, nothing to compare with");
            return new RoomChange(0d, 0d, IsFirst: true);
        }

        if (previous.Length != thumbnail.Length)
        {
            // The camera changed resolution under us. Treat it as a first frame rather
            // than comparing arrays of different lengths and reporting nonsense.
            AutomatonDebug.LogWarning(
                $"RoomChangeDetector.Compare: Exit - the thumbnail size changed from {previous.Length} to {thumbnail.Length}");
            return new RoomChange(0d, 0d, IsFirst: true);
        }

        var change = Measure(previous, thumbnail);

        AutomatonDebug.LogInfo(
            $"RoomChangeDetector.Compare: Exit - motion={change.Motion:F2}, brightness={change.Brightness:F2}");
        return change;
    }

    /// <summary>Forgets the baseline, so the next frame is treated as the first.</summary>
    public void Forget()
    {
        AutomatonDebug.LogInfo($"RoomChangeDetector.Forget: had a baseline={HasBaseline}");
        _baseline = null;
    }

    /// <summary>
    /// True when a change is big enough to be worth sending.
    ///
    /// Either score on its own is enough. They measure different things and a room can
    /// change in one without changing in the other - someone walking past a closed
    /// curtain moves a lot and lightens nothing; a lamp switched on lightens everything
    /// and moves nothing.
    /// </summary>
    public static bool IsWorthSending(RoomChange change, int threshold)
    {
        if (change.IsFirst)
        {
            // The first frame is always worth sending: it is what the host builds its
            // whole idea of the room from.
            return true;
        }

        if (threshold <= 0)
        {
            AutomatonDebug.LogWarning($"RoomChangeDetector.IsWorthSending: a threshold of {threshold} is not usable");
            return false;
        }

        return change.Motion >= threshold || Math.Abs(change.Brightness) >= threshold;
    }

    /// <summary>Compares two thumbnails of the same size. Pure, and the part worth testing.</summary>
    private static RoomChange Measure(byte[] previous, byte[] current)
    {
        if (previous == null || current == null || previous.Length == 0 || previous.Length != current.Length)
        {
            AutomatonDebug.LogError("RoomChangeDetector.Measure: the thumbnails are missing or mismatched");
            return new RoomChange(0d, 0d, IsFirst: false);
        }

        // The mean signed change is what the whole picture did together: exposure drift,
        // a light, a cloud. Removing it from every cell leaves what moved independently.
        var signedTotal = 0L;
        for (var index = 0; index < current.Length; index++)
        {
            signedTotal += current[index] - previous[index];
        }

        var brightness = (double)signedTotal / current.Length;

        var motionTotal = 0d;
        for (var index = 0; index < current.Length; index++)
        {
            motionTotal += Math.Abs(current[index] - previous[index] - brightness);
        }

        return new RoomChange(motionTotal / current.Length, brightness, IsFirst: false);
    }

    /// <summary>Decodes a frame and reduces it to a small greyscale thumbnail.</summary>
    private static byte[] Reduce(byte[] encodedFrame)
    {
        using var stream = new MemoryStream(encodedFrame, writable: false);
        using var source = Image.FromStream(stream);
        using var small = new Bitmap(ThumbnailWidth, ThumbnailHeight, PixelFormat.Format24bppRgb);

        using (var graphics = Graphics.FromImage(small))
        {
            // Bilinear rather than bicubic: this is a measuring instrument, not a
            // picture, and bicubic's overshoot around edges would invent movement at
            // every high-contrast boundary in the room.
            graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
            graphics.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
            graphics.DrawImage(source, 0, 0, ThumbnailWidth, ThumbnailHeight);
        }

        return ToGreyscale(small);
    }

    /// <summary>Reads the bitmap's rows and flattens them to one luminance byte per pixel.</summary>
    private static byte[] ToGreyscale(Bitmap bitmap)
    {
        ArgumentNullException.ThrowIfNull(bitmap);

        var rectangle = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
        var data = bitmap.LockBits(rectangle, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            var grey = new byte[bitmap.Width * bitmap.Height];
            var row = new byte[Math.Abs(data.Stride)];

            for (var y = 0; y < bitmap.Height; y++)
            {
                Marshal.Copy(data.Scan0 + y * data.Stride, row, 0, row.Length);

                for (var x = 0; x < bitmap.Width; x++)
                {
                    // 24bpp RGB is stored blue first. Rec. 601 luma, which is what
                    // "how bright does this look" means to an eye.
                    var blue = row[x * 3];
                    var green = row[x * 3 + 1];
                    var red = row[x * 3 + 2];
                    grey[y * bitmap.Width + x] = (byte)((red * 299 + green * 587 + blue * 114) / 1000);
                }
            }

            return grey;
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
    }
}
