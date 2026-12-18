using Automaton.Core.Services.ComputerUse;
using Automaton.Core.Interfaces;
using PersonaBot;
using SkiaSharp;
using Xunit;

public class LocalDesktopPlannerTests
{
    [Theory]
    [InlineData("Find maps in Firefox", true, "Find maps in Firefox")]
    [InlineData("web: find maps", true, "web: find maps")]
    [InlineData(" DEMO:  Find maps in Firefox ", true, "Find maps in Firefox")]
    [InlineData("Open a demo: page", true, "Open a demo: page")]
    [InlineData("Chat: explain this", false, "explain this")]
    [InlineData("demo: ", false, "")]
    [InlineData("chat:", false, "")]
    [InlineData("hello?", false, "hello?")]
    [InlineData("what price did you find?", false, "what price did you find?")]
    [InlineData("can you find the price of the iphone duo in £ on apple.com", true, "can you find the price of the iphone duo in £ on apple.com")]
    public void RoutesLocalText(string input, bool desktop, string message) =>
        Assert.Equal((desktop, message), GuestTools.LocalDesktopMessage(input));

    [Fact]
    public void ProductSearchChecksDomainAndCurrency()
    {
        const string goal = "can you find the price of the iphone duo in £ on apple.com";
        Assert.True(GuestTools.IsWebResearch(goal));
        Assert.False(GuestTools.IsWebResearch("what price did you find?"));
        Assert.Equal("apple.com", GuestTools.RequestedSite(goal));
        Assert.True(GuestTools.OnSite("https://www.apple.com/uk/", "apple.com"));
        Assert.False(GuestTools.OnSite("https://notapple.com/", "apple.com"));
        Assert.False(GuestTools.RetailResult(goal, "Buy iPhone Duo 2TB Night Sky"));
        Assert.False(GuestTools.RetailResult(goal, "Buy iPhone Duo - Business"));
        Assert.True(GuestTools.RetailResult(goal, "Buy iPhone Duo - Apple (UK)"));
        Assert.True(GuestTools.RetailResult(goal + " 2 TB", "Buy iPhone Duo 2TB Night Sky"));
        Assert.True(GuestTools.PriceSupported("GBP 1234", "From £1,234.00", true));
        Assert.False(GuestTools.PriceSupported("GBP 1234", "From $1,234.00", true));
        Assert.False(GuestTools.PriceSupported("GBP 1234", "From £1,234.00/mo", true));
        var price = GuestTools.StartingPrice("price of the Blue Widget", [("Buy Blue Widget",110,300),("From El,234",115,480)]);
        Assert.Equal("Blue Widget starts at £1,234.", price);
        Assert.True(GuestTools.PriceSupported(price!, "From £1,234", true));
        Assert.Null(GuestTools.StartingPrice("price of the Blue Widget", [("Blue Widget",110,300),("From £1,234",520,480)]));
    }

    [Theory]
    [InlineData("(DOWN)", false)]
    [InlineData("CLICK 210,380", false)]
    [InlineData("street grid", true)]
    public void MapDescriptionRejectsCommands(string text, bool expected) =>
        Assert.Equal(expected, WebProgress.DescribesMap(text));

    [Fact]
    public void AlternateSearchUsesEncodedQueriesAndIsNotAnArticle()
    {
        Assert.Equal("https://duckduckgo.com/?q=City%20map&iax=images&ia=images",
            GuestTools.SearchAddress("City map", images: true, duckDuckGo: true));
        Assert.Null(GuestTools.SourceAddress("https://duckduckgo.com/?q=city"));
        Assert.Throws<InvalidDataException>(() => GuestTools.SearchAddress("a&b", duckDuckGo: true));
        Assert.False(WebProgress.RelevantLink("city map guide", "Railway timetable guide"));
        Assert.True(WebProgress.RelevantLink("city map guide", "City centre streets"));
    }

    [Theory]
    [InlineData("https://www.google.com/sorry/index?continue=...", true)]
    [InlineData("Our systems have detected unusual traffic from your computer network", true)]
    [InlineData("I’m not a robot", true)]
    [InlineData("System Shock map - Google Search", false)]
    public void RecognizesSearchChallenges(string text, bool expected) =>
        Assert.Equal(expected, WebProgress.SearchChallenge(text));

    [Fact]
    public void MapQueryNeedsRelevantTerms()
    {
        Assert.True(WebProgress.WrongVersion("find pack V2", "Pack V2 found on level 5 (V3)"));
        Assert.False(WebProgress.WrongVersion("find pack V2", "Pack V2 found on level 5"));
        Assert.Equal("Space Quest Rocket Pack V3 Upper Deck map", WebProgress.MapQuery(
            "Space Quest", "Space Quest jump V3", "Space Quest Guide: equipment. Rocket Pack V3 on the Upper Deck"));
        Assert.Equal("city route map", WebProgress.MapQuery("irrelevant text", "city route", "directions"));
        Assert.Equal("city route east map", WebProgress.MapQuery("city route east", "city route", "east"));
        Assert.Equal("Space Quest Rocket Pack V3 Upper Deck map", WebProgress.MapQuery(
            "Thinking Process", "Space Quest jump guide", "Space Quest Guide: equipment. Rocket Pack V3 on the Upper Deck"));
    }

    private sealed class MenuReader(bool visit) : ITextRecognizer
    {
        public int MaxImageDimension => 4096;
        public IReadOnlyList<OcrTextLine> Recognize(SKBitmap frame) =>
            [Line(visit ? "Visit" : "Share",900,620),Line("Open Image in New Tab",650,415)];
        private static OcrTextLine Line(string text, int x, int y) =>
            new() { Text = text, Words = [new OcrTextWord { Text = text,
                Bounds = new System.Drawing.RectangleF(x,y,60,20) }] };
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ImageViewerChecksAddressAndDimensionsWithoutVisitingPublisher(bool visit)
    {
        using var screen = new SKBitmap(1000,1000);
        using var png = screen.Encode(SKEncodedImageFormat.Png,100);
        var frame = new ToolAttachment { ContentType = "image/png", Content = Convert.ToBase64String(png.ToArray()) };
        int clicks = 0;
        Task<ToolAttachment> Action(string name, object args)
        {
            if (name == "click_at") clicks++;
            return Task.FromResult(frame);
        }
        int reads = 0;
        Task<string> Read(string script) => Task.FromResult(script.Contains("xclip")
            ? ++reads == 1 ? "https://www.google.com/search" : "https://example.com/details.png\nExit code: 0"
            : clicks == 2 ? "details.png (PNG Image, 1350 × 1900 pixels)" : "Images - Google Search");
        var result = await FirefoxImages.TryOpenAsync(frame, new MenuReader(visit), Action, Read,
            _ => throw new InvalidOperationException("Unexpected publisher navigation"), null, null, default);
        Assert.NotNull(result);
        Assert.Equal((1350,1900), (result.Width,result.Height));
        Assert.Equal("https://example.com/details.png",result.Url);
    }

    [Theory]
    [InlineData("layout.jpg (JPEG Image, 1120 × 1432 pixels) — Scaled (45%) — Mozilla Firefox", 1120, 1432)]
    [InlineData("layout.png (PNG Image, 1600 x 900 pixels) — Mozilla Firefox", 1600, 900)]
    [InlineData("layout.webp (WebP Image, 320 × 216 pixels)", 0, 0)]
    [InlineData("Floor plan 2048 × 2048 — Google Search", 0, 0)]
    [InlineData("Problem loading page — Mozilla Firefox", 0, 0)]
    public void FirefoxReportsNativeSizeOnlyForLargeImageDocuments(string title, int width, int height)
    {
        Assert.Equal((width, height), FirefoxImages.Size(title) ?? (0, 0));
    }

    [Fact]
    public void ASpinnerOverAnEmptyPanelIsNotAPaintedPreview()
    {
        using var frame = new SKBitmap(1280, 800);
        frame.Erase(SKColors.White);
        using var canvas = new SKCanvas(frame);
        using var paint = new SKPaint { Color = SKColors.Red };
        canvas.DrawCircle(1040, 365, 18, paint);
        Assert.False(WebProgress.PreviewPainted(frame));
    }

    [Fact]
    public void NavigationHistorySurvivesOcrNoiseAndCoordinateJitter()
    {
        var p = new WebProgress();
        Assert.True(p.NewQuery("Map of area"));
        Assert.False(p.NewQuery("area, map OF"));
        p.Open("An illustrated guide to the whole island");
        Assert.True(p.Visited("An illustrated guide to the whole island..."));
        Assert.True(p.NewClick("page A", 222, 330));
        Assert.False(p.NewClick("page A", 230, 334));
        Assert.True(p.NewClick("page B", 230, 334));
        Assert.True(p.SelectTile(110,570));
        Assert.False(p.SelectTile(118,621));
        p.GridScrolled();
        Assert.True(p.SelectTile(118,621));
        Assert.False(p.Stalled("waiting"));
        Assert.False(p.Stalled("waiting"));
        Assert.True(p.Stalled("waiting"));
        Assert.False(p.Stalled("loaded"));
    }

    [Fact]
    public void ReadinessRequiresRelevantContentOrAnExplicitFailure()
    {
        Assert.False(WebProgress.Ready(true, false, false, 3, "previous tab"));
        Assert.False(WebProgress.Ready(false, true, false, 2, new string('x', 200)));
        Assert.False(WebProgress.Ready(false, false, false, 0, "ADVERTISEMENT"));
        Assert.True(WebProgress.Ready(false, false, false, 0, new string('x', 120)));
        Assert.True(WebProgress.Ready(true, true, false, 1, "one useful link"));
        Assert.True(WebProgress.NetworkError("Server Not Found"));
        Assert.True(WebProgress.NetworkError("Network Protocol Error"));
    }

    [Theory]
    [InlineData("Research in Firefox", true)]
    [InlineData("web: compare two articles", true)]
    [InlineData("Calculate 36 times 7", false)]
    public void SelectsVisualResearch(string goal, bool web) =>
        Assert.Equal(web, GuestTools.IsWebResearch(goal));

    [Theory]
    [InlineData("https://www.google.com/search?q=guide")]
    [InlineData("https://consent.google.co.uk/")]
    [InlineData("file:///home/local")]
    [InlineData("https://user:secret@example.com/")]
    [InlineData("https://localhost/")]
    public void RejectsNonSources(string url) => Assert.Null(GuestTools.SourceAddress(url));

    [Fact]
    public void OnlySearchTextCanReachAddressBar()
    {
        Assert.Throws<InvalidDataException>(() => GuestTools.SearchAddress("javascript:alert(1)"));
        Assert.Throws<InvalidDataException>(() => GuestTools.SearchAddress("query\nmore"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnlyPreviewAllowsFullEvenWithDetectedControls(bool controls)
    {
        var grammar = controls ? NumberedTargetDecoder.PlanGrammar.Replace("action ::= ", "action ::= \"PRESS \" [1-9] [0-9]? | ") : null;
        var preview = NumberedTargetDecoder.FrameGrammar(false, grammar);
        var detail = NumberedTargetDecoder.FrameGrammar(true, grammar);
        Assert.Contains("\"FULL\"", preview);
        Assert.DoesNotContain("FULL", detail);
        Assert.Equal(controls, detail.Contains("PRESS"));
        Assert.Contains("\"DONE\"", detail);
    }

    [Theory]
    [InlineData("KEY followed by enter", false)]
    [InlineData("KEY enter", true)]
    [InlineData("SEND a | 0,0;1000,1000 | z", true)]
    [InlineData("SEND a | 1001,2 | z", false)]
    [InlineData("TYPE line\nKEY enter", false)]
    public void ChecksPlanSyntaxBeforeDispatch(string action, bool valid) =>
        Assert.Equal(valid, DesktopHistory.ValidAction(action));

    [Fact]
    public void ReplanningCannotReplaySubmittedLines()
    {
        var history = new DesktopHistory();
        history.Record("SEND blue window | 210,370;730,370 | sample");
        Assert.False(history.Allow("SEND blue | 206,373 | sample", out _));
        Assert.False(history.Allow("TYPE sample", out _));
        Assert.False(history.Allow("KEY enter", out _));
        Assert.True(history.Allow("TYPE next", out _));
        history.Record("TYPE next");
        Assert.True(history.Allow("KEY enter", out _));
        history.Record("KEY enter");
        Assert.False(history.Allow("KEY enter", out _));
        Assert.False(history.Allow("TYPE next", out _));
        Assert.True(new DesktopHistory().Allow("TYPE next", out _));
    }

    [Theory]
    [InlineData("Transcribe the label", true)]
    [InlineData("Read a number", true)]
    [InlineData("Find the printed code", true)]
    [InlineData("Type three words", false)]
    public void DetailIsSelective(string goal, bool expected) =>
        Assert.Equal(expected, DesktopHistory.RequiresDetail(goal));

    [Fact]
    public void TargetNeedsMatchingPixelsInsideTheFocusedWindow()
    {
        using var preview = new SKBitmap(320, 200);
        preview.Erase(SKColors.Blue);
        var desktop = new ScreenRect(0, 0, 1280, 800);
        var active = new ScreenRect(100, 100, 500, 400);
        var p = DesktopHistory.Map("200,300", desktop);
        Assert.True(DesktopHistory.Matches(preview, desktop, active, p, "blue window"));
        Assert.False(DesktopHistory.Matches(preview, desktop, active, p, "green window"));
        Assert.False(DesktopHistory.Matches(preview, desktop, active, new(650, 250), "blue window"));
        Assert.Equal(new ScreenPoint(1279, 799), DesktopHistory.Map("1000,1000", desktop));
        Assert.Throws<ArgumentOutOfRangeException>(() => DesktopHistory.Map("1001,0", desktop));
    }

    [Fact]
    public void PreviewDiscoveryNeedsOneNearbyRegionAndAVisibleCenter()
    {
        using var image = new SKBitmap(320,200);
        using var canvas = new SKCanvas(image);
        using var paint = new SKPaint { Color = SKColors.Green };
        var bounds = new ScreenRect(0,0,1280,800);
        canvas.Clear(SKColors.White);
        canvas.DrawRect(110,55,80,70,paint);
        var near = new ScreenPoint(600,200);
        var far = new ScreenPoint(120,300);
        var point = DesktopHistory.Discover(image,bounds,"green window",[near,far]);
        Assert.InRange(point!.Value.X,580,620);
        Assert.InRange(point.Value.Y,340,380);
        Assert.Null(DesktopHistory.Discover(image,bounds,"white window",[far]));
        Assert.Null(DesktopHistory.Discover(image,bounds,"green window",[far]));
        canvas.DrawRect(5,50,75,75,paint);
        Assert.Null(DesktopHistory.Discover(image,bounds,"green window",[near,far]));
    }
}
