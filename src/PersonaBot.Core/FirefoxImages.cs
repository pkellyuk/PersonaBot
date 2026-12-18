using System.Diagnostics;
using System.Text.RegularExpressions;
using Automaton.Core.Interfaces;
using Automaton.Core.Services.ComputerUse;
using SkiaSharp;

namespace PersonaBot;

internal static class FirefoxImages
{
    internal record Result(int Width, int Height, string Url, ToolAttachment Frame, bool Cached = false);

    // Firefox's standalone image viewer reports intrinsic dimensions even when
    // it initially fits the image to the viewport. Ignore web page titles and icons.
    internal static (int Width, int Height)? Size(string title)
    {
        var m = Regex.Match(title, @"(?i)\((?:JPEG|PNG|GIF|WebP|AVIF|BMP) Image,\s*(\d{2,5})\s*[×x]\s*(\d{2,5}) pixels\)");
        if (!m.Success) return null;
        int w = int.Parse(m.Groups[1].Value), h = int.Parse(m.Groups[2].Value);
        return Math.Max(w,h) >= 640 && Math.Min(w,h) >= 320 ? (w,h) : null;
    }

    internal static (int X, int Y)? Label(ITextRecognizer ocr, ToolAttachment frame, string text, bool panel)
    {
        using var bitmap = SKBitmap.Decode(Convert.FromBase64String(frame.Content));
        foreach (var line in ocr.Recognize(bitmap))
        {
            if (line.Words.Count == 0 || !line.Text.Contains(text, StringComparison.OrdinalIgnoreCase)) continue;
            var b = line.Words.FirstOrDefault(w => w.Text.Equals(text, StringComparison.OrdinalIgnoreCase))?.Bounds ?? line.Words[0].Bounds;
            var x = (int)(1000 * (b.X + b.Width / 2) / bitmap.Width);
            var y = (int)(1000 * (b.Y + b.Height / 2) / bitmap.Height);
            if (panel && (x < 700 || y < 300 || y > 915 || !line.Words.Any(w => w.Text.Equals(text, StringComparison.OrdinalIgnoreCase)))) continue;
            return (x,y);
        }
        return null;
    }

    internal static async Task<Result?> TryOpenAsync(ToolAttachment grid, ITextRecognizer ocr,
        Func<string,object,Task<ToolAttachment>> call, Func<string,Task<string>> read,
        Func<ToolAttachment,Task<string>> locate, Action<string>? trace, Action<int,ToolAttachment>? observe,
        CancellationToken token)
    {
        var visit = Label(ocr,grid,"Visit",true);
        var elapsed = Stopwatch.StartNew();
        Result? cached = null;
        Task<ToolAttachment> Click(int x,int y,string button = "left") => call("click_at",
            new { at = FormattableString.Invariant($"{x/1000d},{y/1000d}"), region = "screen", button });
        Task<ToolAttachment> Key(string keys) => call("key",new { keys });
        Task<ToolAttachment> Screen() => call("screenshot",new { region = "screen" });
        Task<string> Title() => read("xdotool getactivewindow getwindowname");
        async Task<Result?> Viewer()
        {
            var title = await Title();
            if (Size(title) is not { } size) return null;
            await Key("ctrl+l");
            string? url = null;
            for (int attempt = 0; attempt < 3 && url == null; attempt++)
            {
                await Task.Delay(80 + 100 * attempt, token);
                await Key("ctrl+c");
                var address = (await read("timeout 1 xclip -selection clipboard -o 2>/dev/null | head -c 2048")).Split('\n')[0].Trim();
                url = GuestTools.SourceAddress(address);
            }
            await Key("esc");
            if (url == null) return null;
            bool proxy = new Uri(url).Host.EndsWith(".gstatic.com",StringComparison.OrdinalIgnoreCase);
            await Task.Delay(200,token);
            var frame = await Screen();
            observe?.Invoke(proxy ? 2001 : 2000,frame);
            trace?.Invoke($"Firefox {(proxy ? "cached" : "source")} image · {size.Width} × {size.Height} · {url}");
            return new Result(size.Width,size.Height,url,frame,proxy);
        }
        async Task<Result?> OpenAt(int x,int y)
        {
            var before = await Title();
            await Click(x,y,"right");
            for (int n=0;n<3;n++)
            {
                await Task.Delay(120,token);
                var menu = await Screen();
                observe?.Invoke(2100+n,menu);
                if (Label(ocr,menu,"Open Image in New Tab",false) is not { } item) continue;
                await Click(item.X,item.Y);
                trace?.Invoke("Opened Firefox image tab");
                for (int j=0;j<24;j++)
                {
                    await Task.Delay(230,token);
                    if (await Viewer() is { } shown) return shown;
                    var current = await Title();
                    if (j is 1 or 9 or 23 || current.Contains("pixels)"))
                    {
                        observe?.Invoke(2300+j,await Screen());
                    }
                    if (j==1 && current == before) await Key("ctrl+tab");
                    if (current.Contains("pixels)") || current.Contains("Problem loading page")) break;
                }
                trace?.Invoke("Image document not verified");
                if (await Title() != before)
                {
                    await Key("ctrl+shift+tab");
                    await Task.Delay(300,token);
                }
                return null;
            }
            await Key("esc");
            return null;
        }

        // The image sits above the caption and Visit button. Use the image's
        // context menu, leaving the publisher as the fallback for proxy thumbnails.
        if (visit == null || visit.Value.Y > 470)
        {
            // The first paint can still be the search engine's temporary JPEG.
            await Task.Delay(750, token);
            visit = Label(ocr, await Screen(), "Visit", true);
            // A right-click can identify the image without reading the small
            // button. Only permit left-click navigation on a fresh OCR match.
            if (await OpenAt(816, visit == null ? 510 : (visit.Value.Y + 350)/2) is { } full)
            {
                if (!full.Cached) return full;
                cached = full;
                await Key("ctrl+shift+tab");
                await Task.Delay(300,token);
            }
            if (!(await Title()).Contains("Google Search")) return cached;
            visit = Label(ocr,await Screen(),"Visit",true);
            if (visit == null) return cached;
        }
        trace?.Invoke("Opening publisher from the selected preview");
        await Click(visit.Value.X,visit.Value.Y);
        string lastTitle = "";
        for (int n=0;n<40 && elapsed.Elapsed.TotalSeconds < 20;n++)
        {
            await Task.Delay(330,token);
            var title = await Title();
            if (title != lastTitle)
            {
                trace?.Invoke("Page · " + title.Split('\n')[0][..Math.Min(title.Split('\n')[0].Length,100)]);
                lastTitle = title;
            }
            if (Size(title) != null) return await Viewer() ?? cached;
            if (title.Contains("Problem loading page")) break;
            if (title.Contains("Google Search") || title.StartsWith("Mozilla Firefox")) continue;
            var frame = await Screen();
            observe?.Invoke(2200+n,frame);
            using (var bitmap = SKBitmap.Decode(Convert.FromBase64String(frame.Content)))
                if (!WebProgress.PreviewPainted(bitmap) && ocr.Recognize(bitmap).Count < 8) continue;
            var decision = await locate(frame);
            trace?.Invoke("Publisher · " + decision);
            if (decision == "STOP") break;
            if (decision == "DOWN") await call("scroll",new {direction="down",amount=4});
            if (Regex.Match(decision,@"^IMAGE (\d{2,3}),(\d{3})$") is { Success:true } p)
            {
                int x = int.Parse(p.Groups[1].Value), y = int.Parse(p.Groups[2].Value);
                if (y < 220 || y > 885) continue;
                return await OpenAt(x,y) ?? cached;
            }
        }
        return cached;
    }
}
