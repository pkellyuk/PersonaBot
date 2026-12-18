using System.Globalization;
using System.Text.RegularExpressions;
using Automaton.Core.Services.ComputerUse;
using SkiaSharp;

namespace PersonaBot;

// Compare rendered text with the effects of the model's own plan. No benchmark
// answers, clipboard access or application internals are used for this check.
internal sealed class DesktopEvidence
{
    internal record Line(int X, int Y, string Text);
    internal readonly List<(ScreenPoint Point, string Text)> Submissions = [];
    internal readonly List<string> Edits = [];

    internal static Line[] Read(SKBitmap frame, ITextRecognizer recognizer, bool terminal)
    {
        using var clean = terminal ? Contrast(frame) : null;
        int scale = Math.Min(2, recognizer.MaxImageDimension / Math.Max(frame.Width, frame.Height));
        if (scale < 1) return [];
        using var scaled = (clean ?? frame).Resize(new SKImageInfo(frame.Width*scale, frame.Height*scale),
            new SKSamplingOptions(SKFilterMode.Linear));
        return recognizer.Recognize(scaled).Where(line => line.Words.Count > 0)
            .Select(line => new Line((int)line.Words[0].Bounds.X/scale, (int)line.Words[0].Bounds.Y/scale, line.Text.Trim()))
            .ToArray();
    }

    private static SKBitmap Contrast(SKBitmap frame)
    {
        var result = frame.Copy(SKColorType.Bgra8888);
        var pixels = result.GetPixelSpan();
        for (int y=0; y<frame.Height; y++)
        for (int x=0; x<frame.Width; x++)
        {
            int offset = y*result.RowBytes+x*4;
            var c = new SKColor(pixels[offset+2],pixels[offset+1],pixels[offset]);
            bool ink = (c.Red > 200 && c.Green > 200 && c.Blue > 200) ||
                       (c.Red < 50 && c.Green < 50 && c.Blue < 50);
            pixels[offset] = pixels[offset+1] = pixels[offset+2] = ink ? (byte)0 : (byte)255;
        }
        result.NotifyPixelsChanged();
        return result;
    }

    internal static string? Calculation(string expression)
    {
        if (!Regex.IsMatch(expression, @"\A[0-9]+(?:\.[0-9]+)?(?:[+*/-][0-9]+(?:\.[0-9]+)?)*\z")) return null;
        try
        {
            var value = new System.Data.DataTable { Locale = CultureInfo.InvariantCulture }.Compute(expression, "");
            return Convert.ToDecimal(value,CultureInfo.InvariantCulture).ToString("G29",CultureInfo.InvariantCulture);
        }
        catch (Exception e) when (e is ArithmeticException or System.Data.DataException or FormatException) { return null; }
    }

    internal bool? Check(DesktopElements elements, Line[] lines, ScreenRect active, ScreenRect screen)
    {
        if (lines.Length == 0) return null;
        switch (elements.App)
        {
            case DesktopApp.Calculator:
                var calc = Edits.LastOrDefault(a => a.StartsWith("CALC "));
                if (calc == null || Calculation(calc[5..]) is not { } value) return null;
                return lines.Any(l => l.X >= active.X && l.X < active.Right && l.Y >= active.Y-60 &&
                    l.Y < active.Y + active.Height/4 && l.Text == value);
            case DesktopApp.Terminal:
                if (Submissions.Count == 0) return null;
                return Submissions.All(item => lines.Any(l => l.Text == item.Text &&
                    Math.Abs(l.X-item.Point.X) < screen.Width/5 && Math.Abs(l.Y-item.Point.Y) < screen.Height/4));
            case DesktopApp.Writer:
                if (Edits.Count == 0) return null;
                return Edits.All(a => lines.Any(l => l.Text.TrimEnd('|') == (a.StartsWith("APPEND ") ? a[7..] : a.Split(" | ",2)[1])));
            case DesktopApp.Spreadsheet:
                return CheckCells(elements.Cells,lines);
            default:
                return null;
        }
    }

    // Text selected via the guest's X11 PRIMARY selection can disambiguate a
    // caret over a glyph or grid lines that the OCR engine included as text.
    internal bool? CheckSelection(DesktopApp app, string selection)
    {
        if (Edits.Count == 0 || string.IsNullOrEmpty(selection)) return null;
        var rows = selection.Replace("\r\n","\n").TrimEnd('\n').Split('\n');
        if (app == DesktopApp.Writer)
        {
            int next = rows.Length-Edits.Count(a => a.StartsWith("APPEND "));
            foreach (var edit in Edits)
            {
                var append = edit.StartsWith("APPEND ");
                var index = append ? next++ : int.Parse(edit.Split(' ')[1])-1;
                if (index < 0 || index >= rows.Length || rows[index] != (append ? edit[7..] : edit.Split(" | ",2)[1]))
                    return false;
            }
            return true;
        }
        if (app != DesktopApp.Spreadsheet) return null;
        var values = Values();
        foreach (var (address,text) in values)
        {
            int row = int.Parse(address[1..])-1, col = address[0]-'A';
            if (row >= rows.Length) return false;
            var columns = rows[row].Split('\t');
            if (col >= columns.Length) return false;
            var expected = Expected(text,values);
            if (expected == null) return null;
            if (expected != columns[col]) return false;
        }
        return true;
    }

    private Dictionary<string,string> Values()
    {
        var values = new Dictionary<string,string>();
        foreach (var edit in Edits)
        {
            var pair = edit[5..].Split(" | ",2);
            values[pair[0]] = pair[1];
        }
        return values;
    }

    private static string? Expected(string text, Dictionary<string,string> values)
    {
        if (!text.StartsWith('=')) return text;
        var sum = Regex.Match(text, @"^=SUM\(([A-Z])([1-9][0-9]?):\1([1-9][0-9]?)\)$");
        if (!sum.Success) return null;
        decimal total = 0;
        for (int i=int.Parse(sum.Groups[2].Value); i<=int.Parse(sum.Groups[3].Value); i++)
        {
            if (!values.TryGetValue(sum.Groups[1].Value+i,out var input) ||
                !decimal.TryParse(input, NumberStyles.Number, CultureInfo.InvariantCulture,out var n)) return null;
            total += n;
        }
        return total.ToString("G29",CultureInfo.InvariantCulture);
    }

    private bool? CheckCells(ScreenRect[] cells, Line[] lines)
    {
        if (cells.Length == 0 || Edits.Count == 0) return null;
        var size = cells.GroupBy(c => (c.Width,c.Height)).MaxBy(g => g.Count())!.Key;
        int dx = size.Width+1, dy = size.Height+1;
        int x0 = cells.Min(c => c.X), y0 = cells.Min(c => c.Y);
        // A selected cell can have a thicker border and be absent from the runs.
        if (x0 > dx) x0 %= dx;
        var values = Values();
        foreach (var (address, text) in values)
        {
            int x = x0 + (address[0]-'A')*dx, y = y0 + (int.Parse(address[1..])-1)*dy;
            var expected = Expected(text,values);
            if (expected == null) return null;
            if (!lines.Any(l => l.X >= x-2 && l.X < x+dx && l.Y >= y-2 && l.Y < y+dy && l.Text == expected))
                return false;
        }
        return true;
    }
}
