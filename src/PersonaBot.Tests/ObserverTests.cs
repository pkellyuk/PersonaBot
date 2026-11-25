using PersonaBot;
using SkiaSharp;
using Xunit;

/// <summary>
/// Helpful mode's observer: when it's worth a remark, where the person is, what the bot remembers of a place, what the
/// AI is asked, and reading its answer; and a real look around the pointer (OCR on this PC).
/// </summary>
[Collection(SessionCollection.Name)]
public sealed class ObserverTests
{
    private static ObserverLook Look(string text, string? place, byte grey = 100) => new(text, place, Enumerable.Repeat(grey, 1000).ToArray());

    [Fact]
    public void ItLooksEveryFiveToThirtySeconds()
    {
        var random = new Random(7);
        var waits = Enumerable.Range(0, 500).Select(_ => Observer.NextWait(random).TotalSeconds).ToList();
        Assert.Equal(5, waits.Min());
        Assert.Equal(30, waits.Max());
    }

    [Fact]
    public void ANewPlaceIsWorthARemark()
    {
        var tyres = Look("Halfords Michelin Pilot Sport 5 tyres from £120 fitted", "halfords.com");
        Assert.True(Observer.WorthARemark(null, tyres));
        Assert.True(Observer.WorthARemark(Look("BBC News: the headlines this morning in full", "bbc.co.uk"), tyres));
    }

    [Fact]
    public void TheSamePlaceIsOnlyWorthARemarkWhenItsContentChanges()
    {
        var before = Look("Halfords Michelin Pilot Sport 5 tyres from £120 fitted", "halfords.com", 100);
        // A blinking cursor, a little scroll: the same words, much the same picture.
        Assert.False(Observer.WorthARemark(before, Look("Halfords Michelin Pilot Sport 5 tyres from £120 fitted today", "halfords.com", 104)));
        // A new page on the same site: a new picture and new words.
        Assert.True(Observer.WorthARemark(before, Look("Checkout basket delivery address postcode payment summary order total", "halfords.com", 200)));
        // Too little to go on.
        Assert.False(Observer.WorthARemark(null, Look("OK", null)));
    }

    [Theory]
    [InlineData("Firefox\nhttps://www.halfords.com/tyres/car-tyres", "", "halfords.com")]
    [InlineData("New Tab — Mozilla Firefox\nwww.bbc.co.uk/news", "", "bbc.co.uk")]
    [InlineData("Files", "see docs.python.org for more", "docs.python.org")]
    [InlineData("Inbox (3) - Thunderbird", "From: Operator", "Inbox (3) - Thunderbird")]
    [InlineData("", "", null)]
    public void ThePlaceIsTheSiteOrTheWindowTitle(string topBar, string near, string? place) => Assert.Equal(place, Observer.Place(topBar, near));

    [Theory]
    [InlineData("halfords.com", "halfords")]
    [InlineData("halfords.co.uk", "halfords")]
    [InlineData("shop.halfords.com", "halfords")]
    [InlineData("Inbox (3) - Thunderbird", "Inbox")]
    public void APlaceIsRememberedByItsName(string place, string keyword) => Assert.Equal(keyword, Observer.Keyword(place));

    [Theory]
    [InlineData("Car Tyres | Halfords UK — Mozilla Firefox", "Halfords UK")]
    [InlineData("Untitled 1 - LibreOffice Calc", "LibreOffice Calc")]
    [InlineData("Five EU countries plan return hubs - BBC News - Mozilla Firefox", "BBC News")]
    [InlineData("Terminal", "Terminal")]
    [InlineData("  ", null)]
    [InlineData(null, null)]
    public void AWindowTitleNamesTheSite(string? title, string? site) => Assert.Equal(site, Observer.SiteFromTitle(title));

    [Theory]
    // The address bar was misread; the exact title shows whose site it is.
    [InlineData("exarnpleboaks.co.uk", "New releases | Example Books — Mozilla Firefox", "Example Books")]
    // A read the title bears out is kept.
    [InlineData("examplebooks.co.uk", "New releases | Example Books — Mozilla Firefox", "examplebooks.co.uk")]
    [InlineData("halfords.com", "Car Tyres | Halfords UK — Mozilla Firefox", "halfords.com")]
    // No title: what was read stands; no address read: the title's site.
    [InlineData("halfords.com", null, "halfords.com")]
    [InlineData(null, "Untitled 1 - LibreOffice Calc", "LibreOffice Calc")]
    [InlineData("Inbox (3) - Thunderbird", "Inbox (3) - Mozilla Thunderbird", "Mozilla Thunderbird")]
    public void AMisreadAddressGivesWayToTheExactTitle(string? read, string? title, string? place) => Assert.Equal(place, Observer.ResolvePlace(read, title));

    [Theory]
    [InlineData("No thanks", true)]
    [InlineData("No thanks, I'm nearly done", true)]
    [InlineData("Not now, thanks", true)]
    [InlineData("Just browsing", true)]
    [InlineData("I'm fine", true)]
    [InlineData("Maybe later", true)]
    [InlineData("Yes, carry on", false)]
    [InlineData("Show me the cheapest", false)]
    [InlineData("Notes from last time", false)]
    [InlineData("I'll close the tab", false)]
    public void ANoJustTakesTheRemarkDown(string option, bool dismissive) => Assert.Equal(dismissive, Observer.IsDismissive(option));

    [Theory]
    [InlineData("toppstiles", "tooostiles", 2)]
    [InlineData("halfords", "halfords", 0)]
    [InlineData("bbc", "bbcc", 1)]
    [InlineData("", "abc", 3)]
    public void NamesAreComparedLetterByLetter(string a, string b, int distance) => Assert.Equal(distance, ObserverMemory.Distance(a, b));

    [Fact]
    public void AMisreadNameStillFindsWhatsRemembered()
    {
        var memory = new ObserverMemory();
        var name = "qx" + Guid.NewGuid().ToString("N")[..8];
        var now = new DateTime(2031, 6, 10, 15, 0, 0);
        memory.Remember(name + ".co.uk", "Choosing floor tiles", now.AddDays(-1));
        // OCR swapped one letter (and dropped another) next time.
        var misread = name[..4] + "o" + name[5..^1] + ".co.uk";
        Assert.Equal(name, memory.KeywordFor(misread));
        Assert.Contains(memory.Recall(misread, now), m => m.Contains("Choosing floor tiles"));
    }

    [Fact]
    public void TheAiIsToldNotToJudgeSpellingNorTakeTheBotsWorkForThePersons()
    {
        var look = Look("Rent 120 Food 250 Total 430", "LibreOffice Calc") with { Title = "Untitled 1 - LibreOffice Calc" };
        var messages = Observer.Prompt("Admin Helper", look, [], new DateTime(2031, 6, 10, 23, 47, 0),
            ["Late one — want a hand with the news?"], ["23:46 a bot said: Pie chart made."]);
        Assert.Contains("never comment on how an address or name is spelt", messages[0].Content);
        Assert.Contains("never say the person did it", messages[0].Content);
        Assert.Contains("Not now button is always there", messages[0].Content);
        Assert.Contains("The window's exact title: Untitled 1 - LibreOffice Calc", messages[1].Content);
        Assert.Contains("- Late one — want a hand with the news?", messages[1].Content);
        Assert.Contains("- 23:46 a bot said: Pie chart made.", messages[1].Content);
    }

    [Fact]
    public void TheBotRemembersPlacesAndPastChatsAboutThem()
    {
        var memory = new ObserverMemory();
        var site = "zz" + Guid.NewGuid().ToString("N")[..8] + ".com";
        var now = new DateTime(2031, 6, 10, 15, 0, 0);
        Assert.Empty(memory.Recall(site, now));
        memory.Remember(site, "Comparing Michelin Pilot Sport 5 tyres, 225/45 R17", now.AddDays(-3));
        memory.Remember(site, "Booking a fitting slot", now.AddHours(-2));
        var recalled = memory.Recall(site, now);
        Assert.Equal("Earlier today: Booking a fitting slot", recalled[0]);
        Assert.Equal("3 days ago: Comparing Michelin Pilot Sport 5 tyres, 225/45 R17", recalled[1]);
        // A past chat that mentions the site is remembered too.
        var keyword = Observer.Keyword(site);
        var chats = new ChatStore("observer-test-" + keyword);
        var chat = chats.Create();
        chats.Save(chat.Id, new SessionState { Transcript = [new TranscriptEntry("You", $"Help me find tyres on {keyword} for my Golf", null, DateTimeOffset.Now)] });
        Assert.Contains(memory.Recall(site, DateTime.Now), m => m.Contains("in a chat") && m.Contains("tyres on " + keyword));
    }

    [Theory]
    [InlineData(0, "Earlier today")]
    [InlineData(1, "Yesterday")]
    [InlineData(5, "5 days ago")]
    [InlineData(40, "On 1 May")]
    public void MemoriesSayWhen(int daysAgo, string said) => Assert.Equal(said, ObserverMemory.Ago(new DateTime(2031, 6, 10, 9, 0, 0).AddDays(-daysAgo), new DateTime(2031, 6, 10, 15, 0, 0)));

    [Fact]
    public void TheAiIsToldWhereTheyAreWhatsRememberedAndHowToAnswer()
    {
        var messages = Observer.Prompt("Admin Helper", Look("Michelin Pilot Sport 5", "halfords.com"), ["3 days ago: Comparing Michelin tyres"], new DateTime(2031, 6, 10, 15, 0, 0));
        Assert.Contains("You are Admin Helper", messages[0].Content);
        Assert.Contains("JSON", messages[0].Content);
        Assert.Contains("Never mention passwords", messages[0].Content);
        Assert.Contains("halfords.com", messages[1].Content);
        Assert.Contains("- 3 days ago: Comparing Michelin tyres", messages[1].Content);
        Assert.Contains("Michelin Pilot Sport 5", messages[1].Content);
        Assert.Contains("first time here", Observer.Prompt("Admin Helper", Look("x", null), [], DateTime.Now)[1].Content);
    }

    [Fact]
    public void TheAnswerIsReadEvenWrappedInProse()
    {
        var reply = Observer.Parse("""Sure! ```json {"say": "Oh, you're back at Halfords!", "question": "Carry on with the Michelins?", "options": ["Yes please", "Show me cheaper", "Yes please", "A", "B"], "remember": "Looking at tyres"} ```""")!;
        Assert.Equal("Oh, you're back at Halfords!", reply.Say);
        Assert.Equal("Carry on with the Michelins?", reply.Question);
        Assert.Equal(["Yes please", "Show me cheaper", "A"], reply.Options);
        Assert.Equal("Looking at tyres", reply.Remember);
        Assert.Null(Observer.Parse("""{"say": null, "options": [], "remember": "An empty desktop"}""")!.Say);
        Assert.Null(Observer.Parse("I don't know"));
        Assert.Null(Observer.Parse("{ not json }"));
    }

    [Fact]
    public void ItReadsTheAddressBarAndTheTextAroundThePointer()
    {
        if (!OperatingSystem.IsWindows()) return;
        // A 1280 × 800 "browser": an address bar at the top, a product far below, and the pointer near the product.
        using var frame = new SKBitmap(1280, 800);
        using (var canvas = new SKCanvas(frame))
        {
            canvas.Clear(SKColors.White);
            using var font = new SKFont(SKTypeface.FromFamilyName("Arial"), 22);
            using var paint = new SKPaint { Color = SKColors.Black, IsAntialias = true };
            canvas.DrawText("https://www.halfords.com/tyres/michelin", 40, 60, font, paint);
            canvas.DrawText("Michelin Pilot Sport 5 tyre 225/45 R17", 600, 600, font, paint);
            canvas.DrawText("Fitted price 120 pounds", 600, 640, font, paint);
        }
        using var png = frame.Encode(SKEncodedImageFormat.Png, 100);
        var look = ObserverEyes.Look(png.ToArray(), 700, 620)!;
        Assert.Equal("halfords.com", look.Place);
        Assert.True(look.Text.Contains("Pilot Sport", StringComparison.OrdinalIgnoreCase), "Read: " + look.Text.Replace('\n', '|'));
        Assert.Equal(ObserverEyes.ThumbnailWidth * ObserverEyes.ThumbnailHeight, look.Thumbnail.Length);

        var corner = ObserverEyes.Look(png.ToArray(), 0, 0)!;
        var display = ObserverEyes.Look(png.ToArray(), 0, 0, wholeDisplay: true)!;
        Assert.DoesNotContain("Pilot Sport", corner.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Pilot Sport", display.Text, StringComparison.OrdinalIgnoreCase);
    }
}
