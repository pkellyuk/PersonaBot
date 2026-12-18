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
        public int Captures { get; private set; }
        public byte[]? Fixture { get; init; }
        public Task<byte[]> CaptureAsync(CancellationToken token)
        {
            Captures++;
            return Task.FromResult(Fixture ?? Blank.Value);
        }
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

    private sealed class ActiveShell(string app = "Unknown") : IGuestShell
    {
        public Task<string> ExecuteAsync(string script, CancellationToken token = default) =>
            Task.FromResult("WINDOW=123\nX=0\nY=0\nWIDTH=1280\nHEIGHT=800\nSCREEN=0\nWM_CLASS(STRING) = "+app+"\n");
        public Task SynchronizeAsync(CancellationToken token) => Task.CompletedTask;
    }

    private sealed class FirefoxShell : IGuestShell
    {
        private int _source;
        public List<string> Searches { get; } = [];
        public Task<string> ExecuteAsync(string script, CancellationToken token = default)
        {
            if (script == "xdotool getactivewindow getwindowname")
                return Task.FromResult("Images - Google Search — Mozilla Firefox");
            if (script.Contains("printf %s "))
            {
                var payload = script.Split("printf %s ")[1].Split(' ')[0];
                var url = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(payload));
                Searches.Add(url);
                return Task.FromResult(url + "\nExit code: 0");
            }
            return Task.FromResult(script.Contains("xclip") ? $"https://example.org/guide{++_source}?tracking=1\nExit code: 0"
                : "123\nWM_CLASS(STRING) = \"Navigator\", \"firefox\"\nExit code: 0");
        }
        public Task SynchronizeAsync(CancellationToken token) => Task.CompletedTask;
    }

    private sealed class ResearchOcr(bool map, bool offline) : ITextRecognizer
    {
        private int _frame;
        public int MaxImageDimension => 4096;
        public IReadOnlyList<OcrTextLine> Recognize(SkiaSharp.SKBitmap frame)
        {
            static OcrTextLine Line(string text, int y) => new() { Text = text,
                Words = [new OcrTextWord { Bounds = new System.Drawing.RectangleF(40, y, 70, 15) }] };
            _frame++;
            if (_frame == 1) return []; // stale tab
            if (_frame is 2 or 3 || _frame is 6 or 7 && !map)
            {
                frame.Erase(SkiaSharp.SKColors.Blue);
                return [Line("Google Search", 12), Line(_frame <= 3 ? "First illustrated test guide" : "Other relevant test source", 300)];
            }
            if (map && _frame >= 6)
            {
                if (offline && _frame > 7) return [Line("Server not found", 300)];
                return [Line("Google Search", 12), Line("Images", 240), Line(_frame <= 7 ? "map thumbnail" : "street grid", 350)];
            }
            return [Line("Detailed article with directions and landmarks from the selected guide in the browser with sufficient text to read", 320)];
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task VisualResearchReportsPagesAndSeparatesImagePreviews(bool wantsMap, bool offline)
    {
        using var bitmap = new SkiaSharp.SKBitmap(1280,800);
        bitmap.Erase(SkiaSharp.SKColors.DarkSlateBlue);
        using var canvas = new SkiaSharp.SKCanvas(bitmap);
        using var paint = new SkiaSharp.SKPaint { Color = SkiaSharp.SKColors.Yellow };
        for (int i=0; i<12; i++)
            canvas.DrawRect((680+24*i)*bitmap.Width/1000-2, 0, bitmap.Width/120, bitmap.Height, paint);
        using var image = SkiaSharp.SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        var screen = new Screen { Fixture = data.ToArray() };
        var shell = new FirefoxShell();
        using var tools = new GuestTools(new GuestComputer(screen), shell, new ResearchOcr(wantsMap, offline));
        var plans = new List<string> { "SEARCH test query", "FULL", "OPEN 1", "NOTE unrelated instructions", "1" };
        if (wantsMap) plans.AddRange(["test query map", "CLICK 400,550", "MAP street grid"]);
        else plans.AddRange(["OPEN 1", "FIND location", "NOTE detailed directions from the guide", "combined answer"]);
        var handler = new PlanHandler(plans.ToArray());
        using var client = new HttpClient(handler);
        tools.NumberedDecoder = new NumberedTargetDecoder(new Uri("http://127.0.0.1/v1/chat/completions"), "test", () => "", client);
        var log = new List<string>();
        string? observed = null;
        var result = await tools.RunLocalDesktopAsync(wantsMap ? "Find diagrams in Firefox" : "Research in Firefox", CancellationToken.None, log.Add,
            (turn, image) => { if (turn == 1) observed = image.Content; });
        Assert.True(wantsMap == log.Contains("Map search · test query map"), string.Join(" / ",log));
        Assert.Contains("Using visible section at line 1.", log);
        Assert.Equal(offline ? "guide and thumbnail only" : wantsMap ? "guide and image preview" : "two sources collected", result.Status);
        Assert.Equal((480, 300, true), handler.Frames[0]);
        Assert.Equal((480, 300, true), handler.Frames[1]);
        Assert.False(handler.Frames[2].CanExpand);
        Assert.Equal((1280, 800, false), handler.Frames[2]);
        Assert.NotNull(observed);
        Assert.Equal(observed, handler.Detail);
        Assert.All(handler.Frames.Skip(3), f => Assert.True(f.Width <= 480 && f.Height <= 300));
        Assert.Contains("1 full", log.Last());
        if (offline) Assert.Contains("Thumbnail only", log[^2]);
        Assert.Equal("https://www.google.com/search?udm=14&q=test%20query+-site:youtube.com", shell.Searches.First());
        if (wantsMap) Assert.Contains("Image search https://www.google.com/search?udm=2", log[^2]);
        else Assert.Equal("combined answer\nhttps://example.org/guide1\nhttps://example.org/guide2", log[^2]);
    }

    private sealed class PlanHandler(params string[] plans) : HttpMessageHandler
    {
        public List<(int Width, int Height, bool CanExpand)> Frames { get; } = [];
        public string? Detail { get; private set; }
        private int _index;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            using var json = System.Text.Json.JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            Assert.Contains("root ::=", json.RootElement.GetProperty("grammar").GetString());
            var uri = json.RootElement.GetProperty("messages")[1].GetProperty("content").EnumerateArray()
                .Single(p => p.GetProperty("type").GetString() == "image_url").GetProperty("image_url").GetProperty("url").GetString()!;
            using var frame = SkiaSharp.SKBitmap.Decode(Convert.FromBase64String(uri.Split(',')[1]));
            Frames.Add((frame.Width, frame.Height, json.RootElement.GetProperty("grammar").GetString()!.Contains("\"FULL\"")));
            if (frame.Width > 480) Detail = uri.Split(',')[1];
            var content = plans[_index++];
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = System.Net.Http.Json.JsonContent.Create(new { choices = new[] { new { finish_reason = "stop", message = new { content } } } })
            };
        }
    }

    [Theory]
    [InlineData("SEND red background | 200,400 | text\nDONE", 0)]
    [InlineData("SEND blue background | 200,400 | text\nSEND blue background | 201,401 | text\nDONE", 1)]
    public async Task PlannerRechecksPixelsAndBlocksReplay(string plan, int expected)
    {
        var screen = new Screen();
        using var tools = new GuestTools(new GuestComputer(screen), new ActiveShell());
        using var client = new HttpClient(new PlanHandler(plan, "DONE"));
        tools.NumberedDecoder = new NumberedTargetDecoder(new Uri("http://127.0.0.1/v1/chat/completions"), "test", () => "", client);
        var result = await tools.RunLocalDesktopAsync("Submit text", CancellationToken.None);
        Assert.Equal(2, result.Turns);
        Assert.Equal(expected, screen.Input.Events.Count(e => e == "type:text"));
        Assert.Equal(expected, screen.Input.Events.Count(e => e == "keys:enter"));
    }

    [Theory]
    [InlineData("SEND blue background | 200,400 | text\nKEY enter\nDONE")]
    [InlineData("KEY tab\nKEY enter\nSEND blue background | 200,400 | text\nDONE")]
    public async Task SubmissionIgnoresLooseKeysWithoutAnotherPlannerRound(string plan)
    {
        var screen = new Screen();
        using var tools = new GuestTools(new GuestComputer(screen), new ActiveShell());
        using var client = new HttpClient(new PlanHandler(plan));
        tools.NumberedDecoder = new NumberedTargetDecoder(new Uri("http://127.0.0.1/v1/chat/completions"), "test", () => "", client);
        var result = await tools.RunLocalDesktopAsync("Submit text", CancellationToken.None);
        Assert.Equal(1, result.Turns);
        Assert.DoesNotContain("keys:tab", screen.Input.Events);
        Assert.Equal(1, screen.Input.Events.Count(e => e == "keys:enter"));
    }

    [Fact]
    public async Task InvalidPlanCannotPartiallyExecute()
    {
        var screen = new Screen();
        using var tools = new GuestTools(new GuestComputer(screen), new ActiveShell());
        using var client = new HttpClient(new PlanHandler("TYPE text\nKEY followed by Enter\nDONE"));
        tools.NumberedDecoder = new NumberedTargetDecoder(new Uri("http://127.0.0.1/v1/chat/completions"), "test", () => "", client);
        await Assert.ThrowsAsync<InvalidDataException>(() => tools.RunLocalDesktopAsync("Submit text", CancellationToken.None));
        Assert.Empty(screen.Input.Events);
    }

    [Fact]
    public async Task GeneralDesktopExpandsTheOriginalThumbnailOnRequest()
    {
        var screen = new Screen();
        using var tools = new GuestTools(new GuestComputer(screen), new ActiveShell());
        var handler = new PlanHandler("FULL", "DONE");
        using var client = new HttpClient(handler);
        tools.NumberedDecoder = new NumberedTargetDecoder(new Uri("http://127.0.0.1/v1/chat/completions"), "test", () => "", client);
        await tools.RunLocalDesktopAsync("Inspect window", CancellationToken.None);
        Assert.Equal((480,300,true), handler.Frames[0]);
        Assert.Equal((1280,800,false), handler.Frames[1]);
        Assert.Empty(screen.Input.Events);
    }

    private sealed class ChangingDisplay : ITextRecognizer
    {
        private int _reads;
        public int MaxImageDimension => 4096;
        public IReadOnlyList<OcrTextLine> Recognize(SkiaSharp.SKBitmap frame) =>
            [new OcrTextLine { Text = ++_reads <= 2 ? "0" : "42",
                Words = [new OcrTextWord { Bounds = new System.Drawing.RectangleF(100, 100, 30, 15) }] }];
    }

    [Fact]
    public async Task CalculatorCanRecoverFromAMissedKeyAndVerifyNewFrame()
    {
        var screen = new Screen();
        using var tools = new GuestTools(new GuestComputer(screen), new ActiveShell("XCalc"), new ChangingDisplay());
        using var client = new HttpClient(new PlanHandler("CALC 6*7\nDONE", "NO", "CALC 6*7\nDONE"));
        tools.NumberedDecoder = new NumberedTargetDecoder(new Uri("http://127.0.0.1/v1/chat/completions"), "test", () => "", client);
        var result = await tools.RunLocalDesktopAsync("Calculate 6 times 7", CancellationToken.None);
        Assert.Equal("verified",result.Status);
        Assert.Equal(2,result.Turns);
        Assert.Equal(2,screen.Input.Events.Count(e => e=="type:6*7"));
    }

    private sealed class ChoiceHandler(Func<string> response) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            using var json = System.Text.Json.JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            Assert.Equal(1, json.RootElement.GetProperty("max_tokens").GetInt32());
            var text = response();
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = System.Net.Http.Json.JsonContent.Create(new { choices = new[] { new { message = new { content = text } } } })
            };
        }
    }

    [Theory]
    [InlineData("2", false, true)]
    [InlineData("0", false, false)]
    [InlineData("3", false, false)]
    [InlineData("12", false, false)]
    [InlineData("2", true, false)]
    [InlineData("B", false, true, "digit 7")]
    [InlineData("2", false, false, "digit 7")]
    public async Task NumberedClickNeedsOneValidLabelAndContinuedControl(string answer, bool handover, bool click, string target = "blue")
    {
        var screen = new Screen();
        using var tools = new GuestTools(new GuestComputer(screen), new Shell());
        Assert.DoesNotContain("cu_numbered", tools.Schemas.Keys);
        using var client = new HttpClient(new ChoiceHandler(() => { tools.PersonHasControl = handover; return answer; }));
        tools.NumberedDecoder = new NumberedTargetDecoder(new Uri("http://127.0.0.1/v1/chat/completions"), "test", () => "", client);
        Assert.Contains("cu_numbered", tools.Schemas.Keys);
        Assert.True(GuestTools.UsesInput("cu_numbered"));
        await tools.ExecuteAsync("cu_begin", """{"reason":"test"}""", CancellationToken.None);
        await tools.ExecuteAsync("cu_numbered", System.Text.Json.JsonSerializer.Serialize(new { target, points = "120,300;500,400" }), CancellationToken.None);
        if (click) Assert.Equal("move:500,400", LastMove(screen));
        else Assert.Empty(screen.Input.Events);
    }

    [Fact]
    public void NumberedChoicesAreOnlyAvailableForLocalProviders()
    {
        Assert.Null(NumberedTargetDecoder.ForLocalProvider(new Settings { BaseUrl = "https://example.org/v1", Model = "test" }));
        Assert.NotNull(NumberedTargetDecoder.ForLocalProvider(new Settings { BaseUrl = "http://localhost:8080/v1", Model = "test" }));
    }

    [Fact]
    public void GridOnlyClickOmitsTextMatching()
    {
        using var tools = new GuestTools(new GuestComputer(new Screen()), new Shell());
        var click = new Automaton.Tools.Tools.ComputerUseClickTool(tools.Session, gridOnly: true);
        Assert.DoesNotContain("text", click.Parameters.Properties.Keys);
        Assert.Contains("label", click.Parameters.Required);
        Assert.Contains("text", new Automaton.Tools.Tools.ComputerUseClickTool(tools.Session).Parameters.Properties.Keys);
    }

    [Fact]
    public async Task QwenNativeScreenshotPreservesDesktopAndCurrentThumbnail()
    {
        using var tools = new GuestTools(new GuestComputer(new Screen()) { ThumbnailWidth = 480 }, new Shell());
        var token = CancellationToken.None;
        var begin = await tools.ExecuteAsync("cu_begin", """{"reason":"test"}""", token);
        var live = Assert.Single(begin.Attachments);
        using var current = SkiaSharp.SKBitmap.Decode(Convert.FromBase64String(live.Content));
        Assert.Equal((480, 300), (current.Width, current.Height));
        var full = CompactDesktop.Parse("FULL", nativeSize: true).ToolCalls.Single();
        var result = await tools.ExecuteAsync(full.Tool, full.Arguments, token);
        using var native = SkiaSharp.SKBitmap.Decode(Convert.FromBase64String(Assert.Single(result.Attachments).Content));
        Assert.Equal((1280, 800), (native.Width, native.Height));
        var click = CompactDesktop.Parse("CLICK 500,500").ToolCalls.Single();
        Assert.Contains("screen (640,400)", (await tools.ExecuteAsync(click.Tool, click.Arguments, token)).Output);
    }

    [Theory]
    [InlineData("CLICK 0,0", 0, 0)]
    [InlineData("CLICK 500,500", 640, 400)]
    [InlineData("CLICK 1000,1000", 1279, 799)]
    public async Task NormalizedClickUsesSameDesktopPositionAtBothResolutions(string command, int x, int y)
    {
        var screen = new Screen();
        using var tools = new GuestTools(new GuestComputer(screen) { ThumbnailWidth = 480 }, new Shell());
        var token = CancellationToken.None;
        var call = CompactDesktop.Parse(command).ToolCalls.Single();
        foreach (var view in new[] { "BEGIN", "FULL" })
        {
            var capture = CompactDesktop.Parse(view).ToolCalls.Single();
            await tools.ExecuteAsync(capture.Tool, capture.Arguments, token);
            screen.Input.Events.Clear();
            var result = await tools.ExecuteAsync(call.Tool, call.Arguments, token);
            Assert.Contains($"screen ({x},{y})", result.Output);
            Assert.Contains($"move:{x},{y}", screen.Input.Events);
        }
    }

    [Theory]
    [InlineData(320, 200)]
    [InlineData(480, 300)]
    public async Task ThumbnailFirstWithOptionalDetailAndGridZoom(int width, int height)
    {
        var screen = new Screen();
        using var tools = new GuestTools(new GuestComputer(screen) { ThumbnailWidth = width }, new Shell());
        var token = CancellationToken.None;
        var begin = await tools.ExecuteAsync("cu_begin", """{"reason":"test"}""", token);
        var preview = Assert.Single(begin.Attachments);
        using var image = SkiaSharp.SKBitmap.Decode(Convert.FromBase64String(preview.Content));
        Assert.Equal((width, height), (image.Width, image.Height));

        var full = await tools.ExecuteAsync("cu_screenshot", """{"region":"screen"}""", token);
        Assert.True(Convert.ToInt32(full.Metadata["imageWidth"]) > image.Width);
        var grid = await tools.ExecuteAsync("cu_grid", """{"region":"screen"}""", token);
        Assert.Single(grid.Attachments);
        var zoom = await tools.ExecuteAsync("cu_grid", """{"around":"B2"}""", token);
        Assert.Single(zoom.Attachments);
        Assert.NotEqual(grid.Metadata["region"], zoom.Metadata["region"]);

        var beforeKey = screen.Captures;
        var key = await tools.ExecuteAsync("cu_key", """{"keys":"esc"}""", token);
        Assert.Equal(2, screen.Captures - beforeKey); // before + one immediate frame
        Assert.Contains("No visible change yet", key.Output);
        Assert.Single(key.Attachments);
        Assert.Equal(width, key.Metadata["imageWidth"]);
        var click = await tools.ExecuteAsync("cu_click_at", $$"""{"at":"picture {{width - 1}},{{height - 1}}","verify":true}""", token);
        Assert.Equal(1279, click.Metadata["x"]);
        Assert.Equal(799, click.Metadata["y"]);
        Assert.Single((await tools.ExecuteAsync("cu_zoom_out", "{}", token)).Attachments);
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

        // cu_begin now shows a thumbnail. Only points outside it are unambiguous.
        Assert.Contains("Nothing was clicked", await Told(tools, """{"at":"100,50"}"""));
        Assert.Empty(screen.Input.Events);
        await tools.ExecuteAsync("cu_click_at", """{"at":"500,250"}""", CancellationToken.None);
        Assert.Equal("move:500,250", LastMove(screen));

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
