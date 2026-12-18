using System.Globalization;
using System.Text.RegularExpressions;
using Automaton.Core.Interfaces;
using Automaton.Core.Services.ComputerUse;
using SkiaSharp;

namespace PersonaBot;

// Read-only check for explicit sterling price lookups. Never selects an action
// or captures a screen. Read only the FULL images requested by the model.
internal sealed class PriceEvidence(string product, string domain)
{
    private static readonly Regex Amount = new(@"(?:£|GBP)\s*(?<n>(?:\d{1,3}(?:,\d{3})+|\d+)(?:\.\d{2})?)(?!\d|[.,]\d)", RegexOptions.IgnoreCase);
    private readonly HashSet<decimal> _prices = [];
    private static bool Value(Match match, out decimal value) =>
        decimal.TryParse(match.Groups["n"].Value, NumberStyles.Number, CultureInfo.InvariantCulture, out value);
    private static string Words(string text) => Regex.Replace(text.ToLowerInvariant(), @"[^\p{L}\p{N}]+", " ").Trim();

    internal static PriceEvidence? For(string task)
    {
        if (!OperatingSystem.IsWindows() || !Regex.IsMatch(task, @"£|\bGBP\b", RegexOptions.IgnoreCase)) return null;
        var match = Regex.Match(task, @"\b(?:price (?:of|for)|cost of|how much is)\s+(?:the )?(?<item>[^?\r\n]+?)(?=\s+(?:in\s+(?:£|GBP)|on\b|from\b|at\b))", RegexOptions.IgnoreCase);
        var site = Regex.Match(task, @"\b(?:on|from|at)\s+(?:https?://)?(?:www\.)?(?<host>[\w.-]+\.[a-z]{2,})\b", RegexOptions.IgnoreCase);
        var item = Words(match.Groups["item"].Value);
        return item.Length > 0 && site.Success ? new(item, site.Groups["host"].Value.ToLowerInvariant()) : null;
    }

    internal string Hint { get; private set; } = "";
    internal void Read(ToolAttachment image)
    {
        try
        {
            using var bitmap = SKBitmap.Decode(Convert.FromBase64String(image.Content));
            if (bitmap == null) return;
            var recognizer = TextRecognizers.Default();
            var lines = DesktopEvidence.Read(bitmap, recognizer, false);
            // Scaling can drop the button next to a financing offer.
            if (lines.Any(l => l.Text.Contains("/mo.")) && !lines.Any(l => Words(l.Text) == "buy"))
            {
                var buttons = recognizer.Recognize(bitmap)
                    .Where(l => l.Words.Count > 0 && Words(l.Text) == "buy")
                    .Select(l => new DesktopEvidence.Line((int)l.Words[0].Bounds.X, (int)l.Words[0].Bounds.Y, l.Text.Trim()));
                lines = [.. lines, .. buttons];
            }
            Observe(lines);
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or System.Runtime.InteropServices.COMException)
        {
            Hint = "\nLocal text verification unavailable.";
        }
    }

    internal void Observe(DesktopEvidence.Line[] lines)
    {
        Hint = "";
        var source = lines.FirstOrDefault(l => l.Y < 155 && Regex.IsMatch(l.Text,
            @"(?:^|\s)(?:https?://)?(?:www\.)?" + Regex.Escape(domain) + @"(?:/|\s|$)", RegexOptions.IgnoreCase));
        if (source == null) return;
        var uk = Regex.IsMatch(source.Text, @"(?:\.uk\b|/uk\b|/en-gb\b)", RegexOptions.IgnoreCase);
        // A product-specific page can show financing before the cash price in a
        // floating Buy bar. Require both the product URL and matching window
        // title so a price from a category page cannot pass this check.
        var slug = Regex.Escape(product.Replace(' ', '-'));
        if (uk && Regex.IsMatch(source.Text, @"/" + slug + @"/?(?:[?#].*)?$", RegexOptions.IgnoreCase) &&
            lines.Any(l => l.Y < 80 && Words(l.Text.Split(" - ")[0]) == product))
        {
            foreach (var bar in lines.Where(l => l.Y >= 155))
            {
                if (!lines.Any(l => l.Text.Equals("Buy", StringComparison.OrdinalIgnoreCase) &&
                        Math.Abs(l.Y - bar.Y) < 22 && l.X > bar.X && l.X - bar.X < 430)) continue;
                var match = Regex.Match(bar.Text,
                    @"^From\s+[£E]\s*\d+(?:\.\d{2})?/mo\.?\s+or\s+[£E]\s*(?<n>(?:[\dlI]{1,3}(?:,\d{3})+|\d+)(?:\.\d{2})?)(?:[◊°*]|(?<=,\d{3})0)?\s*$");
                if (!match.Success || !decimal.TryParse(match.Groups["n"].Value.Replace('l','1').Replace('I','1'),
                        NumberStyles.Number, CultureInfo.InvariantCulture, out var cash)) continue;
                _prices.Add(cash);
                Hint = "\nRead the purchase price after 'or' beside Buy. ANSWER with that price and source only. Omit the monthly amount.";
                break;
            }
        }
        foreach (var title in lines.Where(l => l.Y >= 155))
        {
            var name = Words(title.Text);
            if (name != product && name != "buy " + product) continue;
            foreach (var line in lines.Where(l => l.Y > title.Y && l.Y - title.Y <= 115 && Math.Abs(l.X - title.X) <= 95).OrderBy(l => l.Y))
            {
                var text = line.Text;
                // Windows OCR can read £ as E and a leading 1 as l or I.
                if (uk)
                    text = Regex.Replace(text, @"^(From |Price:?\s+)[E£]([lI]?)(?=\d|,\d{3})",
                        m => m.Groups[1].Value + "£" + (m.Groups[2].Length == 0 ? "" : "1"));
                var amount = Amount.Match(text);
                if (!amount.Success) continue;
                if (!Regex.IsMatch(text[..amount.Index], @"^\s*(?:from|price:?|starting at)?\s*$", RegexOptions.IgnoreCase) ||
                    Regex.IsMatch(text[(amount.Index + amount.Length)..], @"^\s*(?:/|per\b|monthly|a month)", RegexOptions.IgnoreCase)) break;
                if (!Value(amount, out var value)) break;
                _prices.Add(value);
                Hint = $"\nCheck the requested item's price line around ({title.X},{line.Y}) in this full image (pixels). ANSWER with the full starting price and source only. Omit monthly payments.";
                break;
            }
        }
    }

    internal bool Supports(string text)
    {
        var amounts = Amount.Matches(text);
        return amounts.Count > 0 && amounts.All(m => Value(m, out var price) && _prices.Contains(price));
    }
}
