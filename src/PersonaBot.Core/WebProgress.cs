using System.Text.RegularExpressions;
using SkiaSharp;
using Automaton.Core.Interfaces;

namespace PersonaBot;

// One task, one history. Coordinates alone are only meaningful within a viewport.
internal sealed class WebProgress
{
    private readonly HashSet<string> _queries = new();
    private readonly List<string> _titles = [];
    private readonly List<(string Page, int X, int Y)> _clicks = [];
    private readonly List<(int X, int Y)> _tiles = [];
    internal bool SelectTile(int x, int y)
    {
        if (_tiles.Any(t => Math.Abs(t.X - x) < 95 && Math.Abs(t.Y - y) < 115)) return false;
        _tiles.Add((x,y));
        return true;
    }
    internal void GridScrolled() => _tiles.Clear();
    private string _last = "";
    private int _same;

    internal static string Normalize(string value) =>
        Regex.Replace(value.ToLowerInvariant(), @"[^\p{L}\p{N}]+", " ").Trim();

    internal static bool RelevantLink(string query, string title)
    {
        var terms = Normalize(query).Split(' ').Where(w => w.Length >= 4 &&
            w is not ("guide" or "location" or "where" or "with" or "from" or "find" or "about")).ToArray();
        var normalized = Normalize(title);
        return terms.Length == 0 || terms.Any(normalized.Contains);
    }

    internal bool NewQuery(string query) =>
        _queries.Add(string.Join(' ', Normalize(query).Split(' ').Distinct().Order(StringComparer.Ordinal)));

    private static string Version(string text) =>
        Regex.Match(text, @"(?i)\bv(?:ersion\s*)?(\d+)\b").Groups[1].Value;

    internal static bool WrongVersion(string goal, string note) =>
        Version(goal) is { Length: > 0 } wanted && Version(note) is { Length: > 0 } &&
        Regex.Matches(note, @"(?i)\bv(?:ersion\s*)?(\d+)\b").Any(m => m.Groups[1].Value != wanted);

    // Constrained decoding can still produce a grammatical but unrelated query.
    // Keep the successful guide search when the proposed terms lack grounding.
    internal static string MapQuery(string proposed, string guideQuery, string evidence)
    {
        var terms = Normalize(guideQuery + " " + evidence).Split(' ').ToHashSet();
        if (Version(guideQuery) is { Length: > 0 } wanted && Version(proposed) != wanted ||
            Normalize(proposed).Split(' ').Where(w => w.Length >= 3).Distinct().Count(terms.Contains) < 2 ||
            Regex.IsMatch(proposed, @"(?i)\b(thinking process|the user|search keywords)\b"))
        {
            proposed = guideQuery;
            // Use the article subject and exact versioned item when the request
            // used an informal name. Keep the original search for other guides.
            var subject = Regex.Match(evidence, @"^([\w '-]{3,35}?) Guide\b", RegexOptions.IgnoreCase);
            var item = Regex.Match(evidence, @"\b(?:[A-Z][\w-]+ ){1,3}[vV]\d+\b");
            if (subject.Success && item.Success && Normalize(subject.Groups[1].Value).Split(' ').Any(
                w => w.Length >= 3 && Normalize(guideQuery).Split(' ').Contains(w)))
            {
                var area = Regex.Match(evidence[item.Index..], @"\b[A-Z][\w-]+ (?:Deck|Level|Zone|Sector|Floor|Area)\b");
                proposed = $"{subject.Groups[1].Value} {item.Value} {area.Value}".Trim();
            }
        }
        if (proposed.Length > 80) proposed = proposed[..80];
        return Regex.IsMatch(proposed, @"(?i)\bmap\b") ? proposed : proposed + " map";
    }

    internal void Open(string title) => _titles.Add(Normalize(title));

    internal bool Visited(string title)
    {
        var key = Normalize(title);
        return _titles.Any(t => t == key ||
            (t.Length >= 22 && key.Length >= 22 && t[..22] == key[..22]) ||
            (t.Length >= 18 && key.Length >= 18 && t[^18..] == key[^18..]));
    }

    internal bool NewClick(string page, int x, int y)
    {
        if (_clicks.Any(c => c.Page == page && Math.Abs(c.X-x) < 25 && Math.Abs(c.Y-y) < 22)) return false;
        _clicks.Add((page,x,y));
        return true;
    }

    internal bool Stalled(string visible)
    {
        var key = Normalize(visible);
        _same = key == _last ? _same + 1 : 0;
        _last = key;
        return _same >= 2;
    }

    internal static bool SearchChallenge(string text) => Regex.IsMatch(text,
        @"(?i)google\.com/sorry/|\bunusual\s+traffic\s+from\s+your\s+computer\b|\bi['’]?m not a robot\b");

    internal static bool DescribesMap(string text) =>
        Normalize(text).Split(' ', StringSplitOptions.RemoveEmptyEntries).Length >= 2 &&
        !Regex.IsMatch(text, @"(?i)^\W*(?:down|full|click|wait|stop)\b");

    internal static bool NetworkError(string text) => Regex.IsMatch(text,
        @"(?i)\b(server not found|network protocol error|unable to connect|problem loading page|connection (was reset|has timed out)|temporary failure in name resolution)\b");

    internal static bool Supported(string note, string body)
    {
        var words = Normalize(body).Split(' ').ToHashSet();
        return Normalize(note).Split(' ').Where(w => w.Length >= 4)
            .Distinct().Count(words.Contains) >= 3;
    }

    // A thumbnail grid can be fully painted while the large Firefox image
    // preview is still a blank panel with an animated spinner. Measure local
    // contrast across the panel, excluding the controls and caption.
    internal static bool PreviewPainted(SKBitmap frame)
    {
        int textured = 0;
        for (int row = 0; row < 10; row++)
        for (int col = 0; col < 12; col++)
        {
            int x = (680 + 24 * col) * frame.Width / 1000;
            int y = (390 + 20 * row) * frame.Height / 1000;
            var a = frame.GetPixel(x, y);
            var b = frame.GetPixel(x + frame.Width / 80, y + frame.Height / 100);
            if (Math.Abs(a.Red-b.Red) + Math.Abs(a.Green-b.Green) + Math.Abs(a.Blue-b.Blue) > 45) textured++;
        }
        return textured >= 16;
    }

    // Retain pixels from the selected tile before Firefox replaces the grid.
    internal static ToolAttachment Tile(ToolAttachment frame, int x, int y)
    {
        using var screen = SKBitmap.Decode(Convert.FromBase64String(frame.Content));
        int width = screen.Width / 5, height = screen.Height * 2 / 5;
        int left = Math.Clamp(x * screen.Width / 1000 - width / 2, 0, screen.Width - width);
        int top = Math.Clamp(y * screen.Height / 1000 - height / 2, 0, screen.Height - height);
        using var tile = new SKBitmap();
        if (!screen.ExtractSubset(tile, SKRectI.Create(left, top, width, height)))
            throw new InvalidDataException("Cannot capture selected thumbnail.");
        using var image = SKImage.FromBitmap(tile);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return new ToolAttachment { Content = Convert.ToBase64String(data.ToArray()), ContentType = "image/png" };
    }

    // Don't wait for ads or background requests when useful content is already readable.
    internal static bool Ready(bool results, bool google, bool consent, int linkCount, string body)
    {
        if (NetworkError(body) || consent) return true;
        if (results) return google && (linkCount > 0 || body.Length >= 120);
        return !google && body.Length >= 90;
    }
}
