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
            Observe(DesktopEvidence.Read(bitmap, TextRecognizers.Default(), false));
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
