using Automaton.Core.Services.ComputerUse;
using PersonaBot;
using Xunit;

/// <summary>
/// cu_click_at with pixels: the bot must say whose pixels they are when the picture it was shown is scaled. In the
/// Outlook folder clean-up the bot read points off a 0.8x whole-desktop picture (and 2.4x crops) and passed them as
/// bare pixels, which were taken as screen pixels: its right-clicks landed on the folder above (KPI, Empirica) and
/// opened the wrong Delete dialogs. Other times it passed real screen pixels, so neither reading is safe to assume.
/// </summary>
public sealed class ClickPixelsTests
{
    private sealed class Input : IGuestInput
    {
        public List<string> Events { get; } = [];
        public void MoveTo(ScreenPoint point) => Events.Add($"move:{point.X},{point.Y}");
        public void Button(MouseButton button, bool down) => Events.Add($"{button}:{down}");
        public void Wheel(bool positive, bool horizontal) { }
        public void PressKeys(string keys) => Events.Add("keys:" + keys);
        public void TypeText(string text, Func<bool>? shouldStop) => Events.Add("type:" + text);
    }

    private sealed class Screen : IGuestScreen
    {
        public Input Input { get; } = new();
        public ScreenRect ScreenBounds => new(0, 0, 1280, 800);
        public Task<byte[]> CaptureAsync(CancellationToken token) => Task.FromResult(Blank.Value);
        public IGuestInput CreateInput() => Input;

        private static readonly Lazy<byte[]> Blank = new(() =>
        {
            using var bitmap = new SkiaSharp.SKBitmap(1280, 800);
            bitmap.Erase(SkiaSharp.SKColors.DarkSlateBlue);
            using var image = SkiaSharp.SKImage.FromBitmap(bitmap);
            return image.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100).ToArray();
        });
    }

    private sealed class Shell : IGuestShell
    {
        public Task<string> ExecuteAsync(string script, CancellationToken token = default) => Task.FromResult("Exit code: 0");
        public Task SynchronizeAsync(CancellationToken token) => Task.CompletedTask;
    }

    /// <summary>A zoomed-in screenshot of the top-left of the screen: the picture's pixels aren't screen pixels.</summary>
    private static async Task<(GuestTools Tools, Screen Screen, ScreenRect Region, int Width, int Height)> ZoomedIn()
    {
        var screen = new Screen();
        var tools = new GuestTools(new GuestComputer(screen), new Shell());
        await tools.ExecuteAsync("cu_begin", """{"reason":"test"}""", CancellationToken.None);
        var shot = await tools.ExecuteAsync("cu_screenshot", """{"region":"top-left"}""", CancellationToken.None);
        // "WxH+X+Y", as ScreenRect writes itself.
        var parts = shot.Metadata["region"].ToString()!.Split('x', '+').Select(int.Parse).ToArray();
        var region = new ScreenRect(parts[2], parts[3], parts[0], parts[1]);
        var width = Convert.ToInt32(shot.Metadata["imageWidth"]);
        var height = Convert.ToInt32(shot.Metadata["imageHeight"]);
        Assert.True(width > region.Width * 1.2, $"the crop should be magnified: {width} image pixels for {region.Width} screen pixels");
        return (tools, screen, region, width, height);
    }

    /// <summary>What the bot is told back: the tool's output, or its refusal (which reaches a chat as the tool's result).</summary>
    private static async Task<string> Told(GuestTools tools, string arguments)
    {
        try
        {
            return (await tools.ExecuteAsync("cu_click_at", arguments, CancellationToken.None)).Output;
        }
        catch (ArgumentException ex)
        {
            return ex.Message;
        }
    }

    private static string LastMove(Screen screen) => screen.Input.Events.Last(e => e.StartsWith("move:", StringComparison.Ordinal));

    [Fact]
    public async Task BarePixelsOnAZoomedPictureAreQueriedNotClicked()
    {
        var (tools, screen, _, _, _) = await ZoomedIn();
        using var _d = tools;
        var before = screen.Input.Events.Count(e => e.StartsWith("Left:", StringComparison.Ordinal));

        var told = await Told(tools, """{"at":"300,200"}""");

        Assert.Contains("Nothing was clicked", told);
        Assert.Contains("picture 300,200", told);
        Assert.Contains("screen 300,200", told);
        Assert.Equal(before, screen.Input.Events.Count(e => e.StartsWith("Left:", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task PicturePixelsAreReadThroughThePictureShown()
    {
        var (tools, screen, region, width, height) = await ZoomedIn();
        using var _d = tools;

        await tools.ExecuteAsync("cu_click_at", """{"at":"picture 300,200"}""", CancellationToken.None);

        var x = region.X + (int)Math.Round(300.0 / (width - 1) * (region.Width - 1));
        var y = region.Y + (int)Math.Round(200.0 / (height - 1) * (region.Height - 1));
        Assert.Equal($"move:{x},{y}", LastMove(screen));
    }

    [Fact]
    public async Task ScreenPixelsAreTakenAsTheyAre()
    {
        var (tools, screen, _, _, _) = await ZoomedIn();
        using var _d = tools;

        await tools.ExecuteAsync("cu_click_at", """{"at":"screen 300,200"}""", CancellationToken.None);
        Assert.Equal("move:300,200", LastMove(screen));

        // "x,y screen" works too.
        await tools.ExecuteAsync("cu_click_at", """{"at":"310,210 screen"}""", CancellationToken.None);
        Assert.Equal("move:310,210", LastMove(screen));
    }

    [Fact]
    public async Task FractionsStillMeanThePictureShown()
    {
        var (tools, screen, region, _, _) = await ZoomedIn();
        using var _d = tools;

        await tools.ExecuteAsync("cu_click_at", """{"at":"0.5,0.5"}""", CancellationToken.None);

        Assert.Equal($"move:{region.X + (int)Math.Round(0.5 * (region.Width - 1))},{region.Y + (int)Math.Round(0.5 * (region.Height - 1))}", LastMove(screen));
    }

    [Fact]
    public async Task BarePixelsAreFineWhenTheyCanOnlyMeanOnePlace()
    {
        var screen = new Screen();
        using var tools = new GuestTools(new GuestComputer(screen), new Shell());
        await tools.ExecuteAsync("cu_begin", """{"reason":"test"}""", CancellationToken.None);

        // Nothing shown yet: screen pixels, as before.
        await tools.ExecuteAsync("cu_click_at", """{"at":"100,50"}""", CancellationToken.None);
        Assert.Equal("move:100,50", LastMove(screen));

        // Beyond the zoomed picture's own size: only the screen reading exists.
        var (zoomedTools, zoomedScreen, _, width, height) = await ZoomedIn();
        using var _z = zoomedTools;
        var outside = $"{Math.Min(1279, width + 10)},{Math.Min(799, height + 10)}";
        if (width + 10 < 1280 && height + 10 < 800)
        {
            await zoomedTools.ExecuteAsync("cu_click_at", $$"""{"at":"{{outside}}"}""", CancellationToken.None);
            Assert.Equal($"move:{outside}", LastMove(zoomedScreen));
        }
    }

    [Fact]
    public async Task PixelsWithARegionMustBeThatRegionsPicture()
    {
        var (tools, screen, _, _, _) = await ZoomedIn();
        using var _d = tools;
        var moves = screen.Input.Events.Count;

        var told = await Told(tools, """{"at":"300,200","region":"bottom-right"}""");

        Assert.Contains("Nothing was clicked", told);
        Assert.Equal(moves, screen.Input.Events.Count);
    }
}
