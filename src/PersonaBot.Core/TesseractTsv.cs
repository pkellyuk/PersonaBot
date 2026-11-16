using System.Drawing;
using System.Globalization;
using Automaton.Core.Services.ComputerUse;

namespace PersonaBot;

/// <summary>Reads Tesseract's TSV output (tesseract image stdout tsv) into OCR lines with word boxes.</summary>
public static class TesseractTsv
{
    /// <summary>
    /// Groups the word rows (level 5) into lines by block, paragraph and line number, in reading
    /// order. Rows with no text or a negative confidence (layout rows) are skipped.
    /// </summary>
    public static IReadOnlyList<OcrTextLine> Parse(string tsv)
    {
        ArgumentNullException.ThrowIfNull(tsv);
        var lines = new Dictionary<(int, int, int), List<OcrTextWord>>();
        var order = new List<(int, int, int)>();
        foreach (var row in tsv.Split('\n'))
        {
            var f = row.TrimEnd('\r').Split('\t');
            if (f.Length < 12 || f[0] != "5" || string.IsNullOrWhiteSpace(f[11]))
            {
                continue;
            }
            if (!float.TryParse(f[10], NumberStyles.Float, CultureInfo.InvariantCulture, out var confidence) || confidence < 0)
            {
                continue;
            }
            if (!TryInts(f, out var numbers))
            {
                continue;
            }
            var key = (numbers[0], numbers[1], numbers[2]);
            if (!lines.TryGetValue(key, out var words))
            {
                words = [];
                lines[key] = words;
                order.Add(key);
            }
            words.Add(new OcrTextWord { Text = f[11].Trim(), Bounds = new RectangleF(numbers[3], numbers[4], numbers[5], numbers[6]) });
        }
        var result = order.Select(k => new OcrTextLine { Text = string.Join(' ', lines[k].Select(w => w.Text)), Words = lines[k] }).ToList();
        System.Diagnostics.Trace.WriteLine($"TesseractTsv.Parse: {tsv.Length} chars of TSV -> {result.Count} line(s), {result.Sum(l => l.Words.Count)} word(s)");
        return result;
    }

    /// <summary>block, paragraph, line, left, top, width, height.</summary>
    private static bool TryInts(string[] f, out int[] numbers)
    {
        numbers = new int[7];
        int[] columns = [2, 3, 4, 6, 7, 8, 9];
        for (var i = 0; i < columns.Length; i++)
        {
            if (!int.TryParse(f[columns[i]], NumberStyles.Integer, CultureInfo.InvariantCulture, out numbers[i]))
            {
                return false;
            }
        }
        return true;
    }
}
