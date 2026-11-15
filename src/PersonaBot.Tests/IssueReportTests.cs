using System.Text.RegularExpressions;
using Automaton.Core.Services.ComputerUse;
using PersonaBot;
using SkiaSharp;
using Xunit;

/// <summary>
/// The issue report (RECORDINGS.md §7): one chat's request, its screenshots and recordings as numbered
/// findings, the bot's last word and its steps, as a self-contained HTML page, Markdown with images, and text.
/// </summary>
[Collection(SessionCollection.Name)]
public sealed class IssueReportTests
{
    private static byte[] Frame(int width, int height, SKColor colour)
    {
        using var bitmap = new SKBitmap(SkiaImages.Info(width, height));
        bitmap.Erase(colour);
        return SkiaImages.EncodeJpeg(bitmap, 80);
    }

    [Fact]
    public void AChatBecomesAReportWithEachFindingAndItsEvidence()
    {
        var store = new RecordingStore();
        var persona = "test-" + Guid.NewGuid().ToString("N");
        var parent = Path.Combine(Path.GetTempPath(), "pb-report-" + Guid.NewGuid().ToString("N"));
        var shot = store.AddScreenshot(Frame(1920, 1080, SKColors.Red), "Pay <button> stays disabled", "Website Tester", persona, "chat-1");
        var video = store.StartVideo("Reproducing the double charge", "Website Tester", persona, "chat-1");
        for (var i = 0; i < 80; i++) video.AddFrame(Frame(1920, 1080, SKColors.Blue));
        var recording = video.Stop("Two orders appear after one click.");
        var otherChat = store.AddScreenshot(Frame(64, 36, SKColors.Green), "From another chat", "Website Tester", persona, "chat-2");
        var start = DateTimeOffset.Now.AddMinutes(-5);
        var transcript = new List<TranscriptEntry>
        {
            new("You", "Please test the checkout.\n\nRecord any issues.", null, start),
            new("PersonaBot", "Opening the shop in Firefox.", null, start.AddSeconds(5)),
            new("Tool", "cu_click_at", null, start.AddSeconds(6)),
            new("Result", "Clicked", null, start.AddSeconds(7)),
            new("Thinking", "private reasoning", null, start.AddSeconds(8)),
            new("Error", "Something failed", null, start.AddSeconds(9)),
            new("PersonaBot", "Found 2 issues: the Pay button and a double charge.", null, start.AddSeconds(10)),
            new("PersonaBot", "Paused after 300 model turns. Review progress…", null, start.AddSeconds(11))
        };
        try
        {
            var input = new IssueReportInput("Website Tester", "Checkout: race conditions?", "Ubuntu 24.04", transcript,
                store.List(persona).Where(r => r.ChatId == "chat-1").ToList(), DateTimeOffset.Now);
            var files = IssueReport.Write(input, parent);

            Assert.Equal(2, files.Findings);
            Assert.StartsWith("PersonaBot report - Website Tester - ", Path.GetFileName(files.Folder));
            var html = File.ReadAllText(files.Html);
            // Who and what was asked; findings in order, with why and what they show; reasons are escaped.
            Assert.Contains("Checkout: race conditions?", html);
            Assert.Contains("Ubuntu 24.04", html);
            Assert.Contains("<p>Please test the checkout.</p><p>Record any issues.</p>", html);
            Assert.Contains("Pay &lt;button&gt; stays disabled", html);
            Assert.DoesNotContain("Pay <button>", html);
            Assert.True(html.IndexOf("Pay &lt;button&gt;", StringComparison.Ordinal) < html.IndexOf("Reproducing the double charge", StringComparison.Ordinal));
            Assert.Contains("Two orders appear after one click.", html);
            Assert.DoesNotContain("From another chat", html);
            // The last word is the bot's, not PersonaBot's pause note; steps leave out tools and thinking.
            Assert.Contains("Found 2 issues: the Pay button and a double charge.</p></div>", html);
            Assert.DoesNotContain("private reasoning", html);
            Assert.Contains("Something failed", html);
            Assert.Contains("1 actions on the desktop", html);
            // Self-contained: the images are embedded and the recording plays from sampled, smaller frames.
            Assert.DoesNotContain("src=\"images/", html);
            var player = Regex.Match(html, "data-times=\"([0-9,]+)\"");
            Assert.True(player.Success);
            Assert.Equal(IssueReport.MaxPlayerFrames, player.Groups[1].Value.Split(',').Length);
            Assert.Contains($"{IssueReport.MaxPlayerFrames} of 80 frames", html);
            var embedded = Regex.Matches(html, "src=\"data:image/jpeg;base64,([^\"]+)\"").Select(m => Convert.FromBase64String(m.Groups[1].Value)).ToList();
            Assert.Equal(1 + IssueReport.MaxPlayerFrames, embedded.Count);
            using (var first = SkiaImages.Decode(embedded[0])) Assert.Equal(1920, first.Width);
            using (var played = SkiaImages.Decode(embedded[1])) Assert.Equal(IssueReport.PlayerWidth, played.Width);

            // Markdown: the same findings, with the screenshot and key frames from the recording as files.
            var md = File.ReadAllText(files.Markdown);
            Assert.Contains("### 1. Pay \\<button\\> stays disabled", md);
            Assert.Contains("### 2. Reproducing the double charge", md);
            Assert.Contains("![Finding 1](images/01-screenshot.jpg)", md);
            var images = Directory.GetFiles(Path.Combine(files.Folder, "images")).Select(Path.GetFileName).Order().ToList();
            Assert.Equal(1 + IssueReport.KeyFrames, images.Count);
            Assert.All(images, name => Assert.Contains($"]({"images/" + name})", md));
            Assert.Contains("Thinking: private reasoning", File.ReadAllText(files.Transcript));
        }
        finally
        {
            foreach (var r in new[] { shot, recording, otherChat }) store.Delete(r.Id);
            if (Directory.Exists(parent)) Directory.Delete(parent, recursive: true);
        }
    }

    [Fact]
    public void AChatWithoutEvidenceStillReportsAndExportsDontOverwrite()
    {
        var parent = Path.Combine(Path.GetTempPath(), "pb-report-" + Guid.NewGuid().ToString("N"));
        var input = new IssueReportInput("Coder: \"A/B\"", "Build", null, [new("You", "Build it", null, DateTimeOffset.Now)], [], DateTimeOffset.Now);
        try
        {
            var first = IssueReport.Write(input, parent);
            var second = IssueReport.Write(input, parent);
            Assert.NotEqual(first.Folder, second.Folder);
            Assert.EndsWith("(2)", second.Folder);
            Assert.DoesNotContain('"', Path.GetFileName(first.Folder));
            Assert.Contains("No screenshots or recordings were made in this chat.", File.ReadAllText(first.Html));
            Assert.Equal(0, first.Findings);
        }
        finally
        {
            if (Directory.Exists(parent)) Directory.Delete(parent, recursive: true);
        }
    }

    [Theory]
    [InlineData(0, 6, new int[0])]
    [InlineData(3, 6, new[] { 0, 1, 2 })]
    [InlineData(80, 1, new[] { 0 })]
    [InlineData(11, 6, new[] { 0, 2, 4, 6, 8, 10 })]
    public void KeyFramesAreSpreadEvenlyFromFirstToLast(int count, int wanted, int[] expected)
    {
        Assert.Equal(expected, IssueReport.Spread(count, wanted));
    }

    [Fact]
    public void MarkdownFormattingIsEscaped()
    {
        Assert.Equal("a\\*b\\_c \\[d\\](e) \\#1 \\| \\`x\\`", IssueReport.Md("a*b_c [d](e) #1 | `x`"));
    }
}
