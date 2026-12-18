using System.Text.Json;
using Automaton.Core.Interfaces;
using PersonaBot;
using Xunit;

public class CompactDesktopTests
{
    private sealed class CaptureHandler : HttpMessageHandler
    {
        public string Request = "";
        public int Count;
        public System.Net.HttpStatusCode Status = System.Net.HttpStatusCode.OK;
        public string Finish = "stop";
        public string Command = "KEY ctrl+l\nTYPE example.org\nKEY enter";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Count++;
            Request = await request.Content!.ReadAsStringAsync(token);
            return new HttpResponseMessage(Status)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    choices = new[] { new { finish_reason = Finish, message = new { content = Command } } }
                }))
            };
        }
    }

    [Fact]
    public async Task TruncationRetryIsBoundedAndDoesNotDispatchPartialInput()
    {
        var handler = new CaptureHandler { Finish = "length", Command = "KEY enter" };
        using var http = new HttpClient(handler);
        var client = new NumberedTargetDecoder(new Uri("http://localhost/v1/chat/completions"), "Qwen4", () => "", http);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            client.DecodeFrameAsync("test", "note", null, "grammar", default, 100, retryTruncated: true));
        Assert.Equal(2, handler.Count);
    }

    [Theory]
    [InlineData("off", "disabled")]
    [InlineData("low", "enabled")]
    public async Task FlashUsesJsonAndKeepsNativeDetailAvailable(string effort, string thinking)
    {
        var handler = new CaptureHandler { Command = """{"command":"FULL"}""" };
        using var http = new HttpClient(handler);
        var compact = new CompactDesktop(new DeepSeekCompactDecoder(() => "test", effort, http), "test");
        compact.Observe(CompactDesktop.Parse("BEGIN").ToolCalls.Single(), Preview(SkiaSharp.SKColors.White));
        var full = Assert.Single((await compact.NextAsync("safe", default)).ToolCalls);
        Assert.Equal("cu_screenshot", full.Tool);
        Assert.True(JsonDocument.Parse(full.Arguments).RootElement.GetProperty("nativeSize").GetBoolean());
        using var doc = JsonDocument.Parse(handler.Request);
        var root = doc.RootElement;
        Assert.False(root.TryGetProperty("grammar", out _));
        Assert.Equal("deepseek-flash", root.GetProperty("model").GetString());
        Assert.Equal(thinking, root.GetProperty("thinking").GetProperty("type").GetString());
        Assert.Equal("json_object", root.GetProperty("response_format").GetProperty("type").GetString());
        Assert.Equal(effort == "low", root.TryGetProperty("reasoning_effort", out _));
        Assert.Equal("image_url", root.GetProperty("messages")[1].GetProperty("content")[0].GetProperty("type").GetString());
    }

    [Theory]
    [InlineData("""{"command":"CLICK 1001,42"}""")]
    [InlineData("""{"command":"GRID"}""")]
    [InlineData("""{"command":"CLICK 2,2","command":"CLICK 3,3"}""")]
    [InlineData("""{"command":"TYPE example.org\nFULL"}""")]
    public void FlashRejectsInvalidOrUnavailableCommands(string json) =>
        Assert.Throws<InvalidDataException>(() => DeepSeekCompactDecoder.ReadCommand(json, ["CLICK", "KEY", "TYPE", "FULL"]));

    [Fact]
    public void FlashDoesNotExpandLocalProviderAccess()
    {
        var settings = new Settings { ProviderType = "openai-compatible", BaseUrl = "https://api.deepseek.com", Model = "deepseek-flash" };
        Assert.Null(NumberedTargetDecoder.ForLocalProvider(settings));
        Assert.IsType<DeepSeekCompactDecoder>(DeepSeekCompactDecoder.ForProvider(settings));
        settings.BaseUrl = "https://api.deepseek.com.invalid";
        Assert.Null(DeepSeekCompactDecoder.ForProvider(settings));
    }

    [Fact]
    public async Task FlashBillingFailureDoesNotRetryOrExposeCredentials()
    {
        var handler = new CaptureHandler { Status = System.Net.HttpStatusCode.PaymentRequired };
        using var http = new HttpClient(handler);
        var flash = new DeepSeekCompactDecoder(() => "private-test-key", "off", http);
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            flash.DecodeFrameAsync("test", "test", null, "root ::= \"BEGIN\"", default, 100, false, null, true));
        Assert.Equal(1, handler.Count);
        Assert.Contains("insufficient balance", ex.Message);
        Assert.DoesNotContain("private-test-key", ex.Message);
    }

    private static ToolResult Preview(SkiaSharp.SKColor background, bool cursor = false)
    {
        using var image = new SkiaSharp.SKBitmap(480, 300);
        image.Erase(background);
        if (cursor) image.SetPixel(32, 32, SkiaSharp.SKColors.Red);
        using var data = image.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        return new ToolResult { Attachments = [new ToolAttachment
        {
            Filename = "cu-thumbnail.jpg", ContentType = "image/png", Content = Convert.ToBase64String(data.ToArray())
        }] };
    }

    [Fact]
    public async Task StableScreenSuppressesRefreshAndModelCanEscalate()
    {
        var handler = new CaptureHandler { Command = "WAIT" };
        using var http = new HttpClient(handler);
        var compact = new CompactDesktop(new NumberedTargetDecoder(new Uri("http://localhost/v1/chat/completions"), "test", () => "", http), "test");
        compact.Observe(CompactDesktop.Parse("BEGIN").ToolCalls.Single(), Preview(SkiaSharp.SKColors.White));
        var wait = await compact.NextAsync("safe", default);
        compact.Observe(wait.ToolCalls.Single(), Preview(SkiaSharp.SKColors.White, cursor: true));
        handler.Command = "FULL";
        var full = await compact.NextAsync("safe", default);
        Assert.Equal("cu_screenshot", full.ToolCalls.Single().Tool);
        using var request = JsonDocument.Parse(handler.Request);
        var grammar = request.RootElement.GetProperty("grammar").GetString();
        Assert.DoesNotContain("WAIT", grammar);
        Assert.Contains("GRID", grammar);
        Assert.DoesNotContain("ZOOM", grammar);
    }

    [Fact]
    public async Task UnchangedClickRequiresDifferentActionAndChangedScreenRestoresClick()
    {
        var handler = new CaptureHandler { Command = "CLICK 240,45" };
        using var http = new HttpClient(handler);
        var compact = new CompactDesktop(new NumberedTargetDecoder(new Uri("http://localhost/v1/chat/completions"), "test", () => "", http), "test");
        compact.Observe(CompactDesktop.Parse("BEGIN").ToolCalls.Single(), Preview(SkiaSharp.SKColors.White));
        var click = await compact.NextAsync("safe", default);
        compact.Observe(click.ToolCalls.Single(), Preview(SkiaSharp.SKColors.White, cursor: true));
        handler.Command = "GRID";
        var grid = await compact.NextAsync("safe", default);
        using var unchanged = JsonDocument.Parse(handler.Request);
        Assert.DoesNotContain("CLICK", unchanged.RootElement.GetProperty("grammar").GetString());
        compact.Observe(grid.ToolCalls.Single(), Preview(SkiaSharp.SKColors.Black));
        handler.Command = "ZOOM B2";
        await compact.NextAsync("safe", default);
        using var changed = JsonDocument.Parse(handler.Request);
        var grammar = changed.RootElement.GetProperty("grammar").GetString();
        Assert.Contains("CLICK", grammar);
        Assert.Contains("ZOOM", grammar);
        Assert.DoesNotContain("GRID", grammar);
    }

    [Fact]
    public async Task Qwen4RemembersNormalizedClicksOnlyOnMatchingViews()
    {
        var handler = new CaptureHandler { Command = "CLICK 197,521" };
        using var http = new HttpClient(handler);
        var compact = new CompactDesktop(new NumberedTargetDecoder(new Uri("http://localhost/v1/chat/completions"), "Qwen4", () => "", http), "test");
        var white = Preview(SkiaSharp.SKColors.White);
        var black = Preview(SkiaSharp.SKColors.Black);
        compact.Observe(CompactDesktop.Parse("BEGIN").ToolCalls.Single(), white);
        compact.Observe((await compact.NextAsync("safe", default)).ToolCalls.Single(), Preview(SkiaSharp.SKColors.White, cursor: true));
        handler.Command = "WAIT";
        compact.Observe((await compact.NextAsync("safe", default)).ToolCalls.Single(), black);
        Assert.DoesNotContain("Similar screen after clicks", handler.Request);
        handler.Command = "DOWN";
        compact.Observe((await compact.NextAsync("safe", default)).ToolCalls.Single(), white);
        handler.Command = "CLICK 197,521";
        compact.Observe((await compact.NextAsync("safe", default)).ToolCalls.Single(), white);
        handler.Command = "KEY ctrl+l\nTYPE example.org\nKEY enter";
        foreach (var call in (await compact.NextAsync("safe", default)).ToolCalls)
            compact.Observe(call, black);
        handler.Command = "DOWN";
        compact.Observe((await compact.NextAsync("safe", default)).ToolCalls.Single(), white);
        Assert.DoesNotContain("Similar screen after clicks", handler.Request);
        handler.Command = "FULL";
        await compact.NextAsync("safe", default);
        using var json = JsonDocument.Parse(handler.Request);
        var parts = json.RootElement.GetProperty("messages")[1].GetProperty("content");
        Assert.Equal(2, parts.GetArrayLength());
        var prompt = parts[1].GetProperty("text").GetString();
        Assert.Contains("Similar screen after clicks at 197,521", prompt);
        Assert.Contains("example.org", prompt);
        Assert.Contains("\"FULL\"", json.RootElement.GetProperty("grammar").GetString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyFinalMatchingThumbnailCanReviewRequestedFull(bool match)
    {
        var handler = new CaptureHandler { Command = "FULL" };
        using var http = new HttpClient(handler);
        var compact = new CompactDesktop(new NumberedTargetDecoder(new Uri("http://localhost/v1/chat/completions"), "Qwen4", () => "", http), "test");
        var white = Preview(SkiaSharp.SKColors.White);
        compact.Observe(CompactDesktop.Parse("BEGIN").ToolCalls.Single(), white);
        var full = Preview(SkiaSharp.SKColors.White);
        var detail = new ToolResult { Attachments = [new ToolAttachment
        {
            Filename = "full.png", ContentType = "image/png", Content = full.Attachments[0].Content
        }] };
        compact.Observe((await compact.NextAsync("safe", default)).ToolCalls.Single(), detail);
        handler.Command = "DOWN";
        compact.Observe((await compact.NextAsync("safe", default)).ToolCalls.Single(),
            match ? white : Preview(SkiaSharp.SKColors.Black));
        handler.Command = "ANSWER uncertain";
        await compact.NextAsync("safe", default, final: true);
        using var json = JsonDocument.Parse(handler.Request);
        var parts = json.RootElement.GetProperty("messages")[1].GetProperty("content");
        Assert.Equal(match ? 2 : 1, parts.EnumerateArray().Count(p => p.GetProperty("type").GetString() == "image_url"));
    }

    [Fact]
    public async Task Qwen4SendsOnlyCurrentImageAndCanRequestNativeDetail()
    {
        var handler = new CaptureHandler { Command = "DOWN" };
        using var http = new HttpClient(handler);
        var compact = new CompactDesktop(new NumberedTargetDecoder(new Uri("http://localhost/v1/chat/completions"), "Qwen4-35B-A3B", () => "", http), "test");
        compact.Observe(CompactDesktop.Parse("BEGIN").ToolCalls.Single(), Preview(SkiaSharp.SKColors.White));
        var current = Preview(SkiaSharp.SKColors.Blue);
        compact.Observe((await compact.NextAsync("safe", default)).ToolCalls.Single(), current);
        handler.Command = "FULL";
        var full = (await compact.NextAsync("safe", default)).ToolCalls.Single();
        using var args = JsonDocument.Parse(full.Arguments);
        Assert.True(args.RootElement.GetProperty("nativeSize").GetBoolean());
        using var json = JsonDocument.Parse(handler.Request);
        var parts = json.RootElement.GetProperty("messages")[1].GetProperty("content");
        Assert.Contains("\"FULL\"", json.RootElement.GetProperty("grammar").GetString());
        Assert.Equal("image_url", parts[0].GetProperty("type").GetString());
        var prompt = parts[1].GetProperty("text").GetString();
        Assert.DoesNotContain("Request FULL for reliable reading", prompt);
        Assert.Contains("Navigate directly", prompt);
        var image = Assert.Single(parts.EnumerateArray(), p => p.GetProperty("type").GetString() == "image_url");
        Assert.EndsWith(current.Attachments[0].Content, image.GetProperty("image_url").GetProperty("url").GetString());
    }

    [Fact]
    public async Task MemoryKeepsThreePriorThumbnailsInOrderBeforeCurrentImage()
    {
        var handler = new CaptureHandler { Command = "DOWN" };
        using var http = new HttpClient(handler);
        var compact = new CompactDesktop(new NumberedTargetDecoder(new Uri("http://localhost/v1/chat/completions"), "test", () => "", http), "test");
        var first = Preview(SkiaSharp.SKColors.White);
        var second = Preview(SkiaSharp.SKColors.Black);
        var current = Preview(SkiaSharp.SKColors.Blue);
        compact.Observe(CompactDesktop.Parse("BEGIN").ToolCalls.Single(), first);
        var third = Preview(SkiaSharp.SKColors.Green);
        var fourth = Preview(SkiaSharp.SKColors.Red);
        foreach (var result in new[] { second, third, fourth, current })
            compact.Observe((await compact.NextAsync("safe", default)).ToolCalls.Single(), result);
        await compact.NextAsync("safe", default);
        using var json = JsonDocument.Parse(handler.Request);
        var parts = json.RootElement.GetProperty("messages")[1].GetProperty("content");
        Assert.Equal(6, parts.GetArrayLength());
        Assert.EndsWith(second.Attachments[0].Content, parts[1].GetProperty("image_url").GetProperty("url").GetString());
        Assert.EndsWith(third.Attachments[0].Content, parts[2].GetProperty("image_url").GetProperty("url").GetString());
        Assert.EndsWith(fourth.Attachments[0].Content, parts[3].GetProperty("image_url").GetProperty("url").GetString());
        Assert.EndsWith(current.Attachments[0].Content, parts[5].GetProperty("image_url").GetProperty("url").GetString());
    }

    [Theory]
    [InlineData("It does not exist.")]
    [InlineData("The store doesn't sell these.")]
    [InlineData("There is no such model.")]
    [InlineData("It is not currently listed.")]
    public async Task MissingEvidenceGetsAnotherTurnThenUncertainty(string conclusion)
    {
        var handler = new CaptureHandler { Command = "ANSWER " + conclusion };
        using var http = new HttpClient(handler);
        var compact = new CompactDesktop(new NumberedTargetDecoder(new Uri("http://localhost/v1/chat/completions"), "test", () => "", http), "test");
        compact.Observe(CompactDesktop.Parse("BEGIN").ToolCalls.Single(), Preview(SkiaSharp.SKColors.White));
        var attempt = await compact.NextAsync("safe", default);
        Assert.True(compact.RetryForEvidence);
        Assert.DoesNotContain(conclusion, attempt.Text);
        handler.Command = "FULL";
        await compact.NextAsync("safe", default);
        Assert.False(compact.RetryForEvidence);
        using var json = JsonDocument.Parse(handler.Request);
        Assert.DoesNotContain("ANSWER", json.RootElement.GetProperty("grammar").GetString());
        handler.Command = "ANSWER " + conclusion;
        Assert.Contains("couldn't verify", (await compact.NextAsync("safe", default, true)).Text);
    }

    [Fact]
    public async Task OnlyLatestFrameGoesToModelWithSafetyAndKeyboardContext()
    {
        var handler = new CaptureHandler();
        using var http = new HttpClient(handler);
        var client = new NumberedTargetDecoder(new Uri("http://localhost/v1/chat/completions"), "test", () => "", http);
        var compact = new CompactDesktop(client, "view the page");
        var batch = CompactDesktop.Parse("KEY ctrl+l\nTYPE example.org\nKEY enter");
        foreach (var call in batch.ToolCalls)
        {
            Assert.True(compact.Observe(call, new ToolResult
            {
                Attachments = [new ToolAttachment { ContentType = "image/jpeg", Content = call.Id }]
            }));
        }
        var response = await compact.NextAsync("safety marker", CancellationToken.None);
        Assert.Equal(3, response.ToolCalls.Count);
        using var json = JsonDocument.Parse(handler.Request);
        var messages = json.RootElement.GetProperty("messages");
        Assert.Contains("safety marker", messages[0].GetProperty("content").GetString());
        var content = messages[1].GetProperty("content");
        Assert.Equal(2, content.GetArrayLength());
        Assert.Contains("ctrl+l", content[0].GetProperty("text").GetString());
        Assert.EndsWith(batch.ToolCalls.Last().Id, content[1].GetProperty("image_url").GetProperty("url").GetString());
        Assert.DoesNotContain(batch.ToolCalls.First().Id, handler.Request);
        Assert.False(compact.Observe(batch.ToolCalls.First(), new ToolResult { Title = "Tool failed" }));
        handler.Finish = "length";
        await Assert.ThrowsAsync<InvalidDataException>(() => compact.NextAsync("safe", CancellationToken.None));
    }

    [Fact]
    public void KeyboardBatchPreservesOrderAndText()
    {
        var calls = CompactDesktop.Parse("KEY ctrl+l\nTYPE maps \"north\" £\nKEY enter").ToolCalls;
        Assert.Equal(new[] { "cu_key", "cu_type", "cu_key" }, calls.Select(c => c.Tool));
        Assert.Equal(3, calls.Select(c => c.Id).Distinct().Count());
        using var json = JsonDocument.Parse(calls[1].Arguments);
        Assert.Equal("maps \"north\" £", json.RootElement.GetProperty("text").GetString());
    }

    [Theory]
    [InlineData("KEY ctrl+l\nTYPE example.org\nKEY enter\nKEY tab\nKEY enter")]
    [InlineData("KEY ctrl+l\nFULL")]
    [InlineData("KEY ctrl+l\nSHELL command")]
    [InlineData("ANSWER ok\nCLICK 10,10")]
    [InlineData("CLICK 9,2\nKEY enter")]
    [InlineData("CLICK -1,20")]
    [InlineData("CLICK 1001,4")]
    [InlineData("CLICK 0,1080")]
    [InlineData("ZOOM abc")]
    public void InvalidBatchIsRejectedBeforeDispatch(string text) =>
        Assert.Throws<InvalidDataException>(() => CompactDesktop.Parse(text));

    [Theory]
    [InlineData("WAIT", "cu_begin", "reason", "Inspect desktop")]
    [InlineData("FULL", "cu_screenshot", "region", "screen")]
    [InlineData("GRID", "cu_grid", "region", "screen")]
    [InlineData("ZOOM B2", "cu_grid", "around", "B2")]
    [InlineData("CLICK 479,299", "cu_click_at", "at", "47.9%,29.9%")]
    [InlineData("CLICK 500,500", "cu_click_at", "at", "50%,50%")]
    [InlineData("CLICK 0,1000", "cu_click_at", "at", "0%,100%")]
    [InlineData("DOWN", "cu_scroll", "direction", "down")]
    public void VisualActionsUseStandardTools(string text, string tool, string key, string expected)
    {
        var call = Assert.Single(CompactDesktop.Parse(text).ToolCalls);
        Assert.Equal(tool, call.Tool);
        using var json = JsonDocument.Parse(call.Arguments);
        Assert.Equal(expected, json.RootElement.GetProperty(key).GetString());
    }

    [Fact]
    public void FinalAnswerDoesNotAct()
    {
        var response = CompactDesktop.Parse("ANSWER Total £55.");
        Assert.Empty(response.ToolCalls);
        Assert.Equal("Total £55.", response.Text);
    }
}
