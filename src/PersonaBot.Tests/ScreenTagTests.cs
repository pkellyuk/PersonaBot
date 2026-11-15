using PersonaBot;
using Xunit;

/// <summary>xidentify: the screen tags a bot reads and the person sees, and the Windows vision helper.</summary>
public sealed class ScreenTagTests
{
    private static readonly ScreenTagResult Sample = new(
    [
        new ScreenTag(1, "ui", "control", 0.9f, 600, 40, 300, 30),
        new ScreenTag(2, "ui", "control", 0.6f, 10, 700, 40, 40),
        new ScreenTag(3, "object", "person", 0.93f, 200, 200, 300, 500),
        new ScreenTag(4, "object", "dog", 0.71f, 700, 500, 120, 90)
    ], 23.6, "UI 2+9 ms, objects 1+12 ms");

    [Fact]
    public void TheBotGetsEachTagWithAClickablePoint()
    {
        var text = ScreenTags.Describe(Sample);
        Assert.StartsWith("4 tags of 4 found in 24 ms.", text);
        Assert.Contains("cu_click_at at=\"cx,cy\"", text);
        Assert.Contains("#3 person 93% box 200,200 300x500 center 350,450", text);
        Assert.Contains("#1 control 90% box 600,40 300x30 center 750,55", text);
        // Objects first, biggest first; then controls top to bottom.
        var lines = text.Split('\n').Skip(1).Select(l => l.Split(' ')[0]).ToArray();
        Assert.Equal(["#3", "#4", "#1", "#2"], lines);
    }

    [Theory]
    [InlineData("person", new[] { 3 })]
    [InlineData("dog, cat", new[] { 4 })]
    [InlineData("control", new[] { 1, 2 })]
    [InlineData("ui", new[] { 1, 2 })]
    [InlineData("", new[] { 1, 2, 3, 4 })]
    [InlineData("giraffe", new int[0])]
    public void FindNarrowsTheTags(string find, int[] ids)
    {
        Assert.Equal(ids, ScreenTags.Filter(Sample.Tags, find).Select(t => t.Id));
        Assert.Contains($"{ids.Length} tag", ScreenTags.Describe(Sample, find));
    }

    [Fact]
    public void TagsAreDrawnAsBoxesOnThePersonsView()
    {
        var marks = ScreenTags.AsMarks(Sample.Tags);
        Assert.All(marks, m => Assert.Equal(ScreenMarkKind.Box, m.Kind));
        Assert.Equal("#3 person", marks[2].Text);
        Assert.Equal("#1", marks[0].Text);
        Assert.Equal([(200d, 200d), (500d, 700d)], marks[2].Points);
    }

    [Fact]
    public async Task TheToolSaysSoWhenThereIsNoModel()
    {
        var tool = new ScreenTagTool(() => null, _ => Task.FromResult(Array.Empty<byte>()), (_, _) => { });
        var result = await tool.ExecuteAsync("{}", new Automaton.Core.Interfaces.ToolContext());
        Assert.Contains("no local vision model", result.Output);
    }

    /// <summary>The helper as the app runs it, when it has been built with its models (skipped otherwise).</summary>
    private static string? HelperFolder()
    {
        var src = AppContext.BaseDirectory;
        while (src != null && !Directory.Exists(Path.Combine(src, "PersonaBot.Desktop"))) src = Path.GetDirectoryName(src);
        if (src == null) return null;
        foreach (var configuration in new[] { "Debug", "Release" })
        {
            var folder = Path.Combine(src, "PersonaBot.Desktop", "bin", configuration, "net10.0-windows", "vision");
            if (File.Exists(Path.Combine(folder, "personabot-vision.exe")) && Directory.Exists(Path.Combine(folder, "models"))) return folder;
        }
        return null;
    }

    private static byte[] Frame(int width, int height, byte shade)
    {
        var pixels = new byte[width * height * 4];
        for (var i = 0; i < pixels.Length; i += 4) { pixels[i] = pixels[i + 1] = pixels[i + 2] = shade; pixels[i + 3] = 255; }
        // A light "button" in the middle.
        for (var y = height / 2 - 20; y < height / 2 + 20; y++)
            for (var x = width / 2 - 80; x < width / 2 + 80; x++)
            {
                var i = (y * width + x) * 4;
                pixels[i] = pixels[i + 1] = pixels[i + 2] = 230;
            }
        return pixels;
    }

    [Fact]
    public async Task TheHelperTagsFramesOfAnySizeAndRecoversFromACancelledOne()
    {
        if (!OperatingSystem.IsWindows() || HelperFolder() is not { } folder) return;
        await using var client = VisionClient.TryCreate(folder)!;
        Assert.NotNull(client);
        var first = await client.TagAsync(Frame(1280, 800, 40), 1280, 800, new ScreenTagRequest(), CancellationToken.None);
        Assert.True(first.Milliseconds > 0);
        // After the first frame it says where it runs: the GPU through DirectML, or the CPU without one.
        Assert.Matches("^(DirectML|CPU) · local vision model$", client.Description);
        Assert.All(first.Tags, t => Assert.True(t.X >= 0 && t.Y >= 0 && t.X + t.Width <= 1280 && t.Y + t.Height <= 800, $"{t} is outside the frame"));
        // Another size, objects only: the shared memory grows and the helper keeps up.
        var second = await client.TagAsync(Frame(1920, 1080, 90), 1920, 1080, new ScreenTagRequest(Ui: false), CancellationToken.None);
        Assert.All(second.Tags, t => Assert.Equal("object", t.Kind));
        // A frame cancelled mid-way leaves the next one working (the helper is started afresh).
        using var cancelled = new CancellationTokenSource(TimeSpan.FromMilliseconds(1));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.TagAsync(Frame(1280, 800, 40), 1280, 800, new ScreenTagRequest(), cancelled.Token));
        var third = await client.TagAsync(Frame(1280, 800, 40), 1280, 800, new ScreenTagRequest(), CancellationToken.None);
        Assert.True(third.Milliseconds > 0);
        await Assert.ThrowsAsync<ArgumentException>(() => client.TagAsync(new byte[16], 1280, 800, new ScreenTagRequest(), CancellationToken.None));
    }
}
