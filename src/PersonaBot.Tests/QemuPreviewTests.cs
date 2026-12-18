using System.IO.MemoryMappedFiles;
using PersonaBot;
using Xunit;

public sealed class QemuPreviewTests
{
    [Fact]
    public void OnlyCompletedFramesCanBeRead()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var preview = QemuPreview.TryCreate();
        Assert.NotNull(preview);
        using var map = MemoryMappedFile.OpenExisting(preview.Name);
        using var writer = map.CreateViewAccessor();
        Assert.Null(preview.Read());
        writer.Write(0, 1);
        writer.Write(4, 0x00123456);
        Assert.Null(preview.Read());
        writer.Write(0, 2);
        using var frame = preview.Read();
        Assert.NotNull(frame);
        Assert.Equal((320, 200), (frame.Width, frame.Height));
        Assert.Equal((byte)0x12, frame.GetPixel(0, 0).Red);
        writer.Write(0, 0);
        Assert.Null(preview.Read());
    }
}
