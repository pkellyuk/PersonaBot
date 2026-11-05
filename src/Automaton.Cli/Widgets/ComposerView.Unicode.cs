using System.Globalization;
using System.Text;

namespace Automaton.Cli.Widgets;

internal sealed partial class ComposerView
{
    private readonly record struct TextElement(int Start, int Length, int Width, string Display);
    private List<TextElement> _elements = [];
    private int[] _boundaries = [0];
    private string? _elementSource;
    private static readonly string[] AsciiDisplay = Enumerable.Range(0, 128).Select(value => value switch
    {
        9 => "    ", 10 => "\n", < 32 => ((char)(0x2400 + value)).ToString(), 127 => "\u2421", _ => ((char)value).ToString()
    }).ToArray();

    private void RebuildElements()
    {
        if (ReferenceEquals(_elementSource, _text)) return;
        _elementSource = _text;
        _elements.Clear();
        var starts = StringInfo.ParseCombiningCharacters(_text);
        _boundaries = [.. starts, _text.Length];
        for (var i = 0; i < starts.Length; i++)
        {
            var end = i + 1 < starts.Length ? starts[i + 1] : _text.Length;
            var length = end - starts[i];
            var ascii = length == 1 && _text[starts[i]] < 128;
            // Compose displayable combining sequences without changing copied
            // source text or its UTF-16 offsets. A pending surrogate key event
            // may temporarily be incomplete, so normalization must tolerate it.
            var display = ascii ? AsciiDisplay[_text[starts[i]]] : _text[starts[i]..end];
            if (!ascii && length > 1)
                try { display = display.Normalize(NormalizationForm.FormC); }
                catch (ArgumentException) { /* A split surrogate event is not complete yet. */ }
            var width = ascii ? _text[starts[i]] switch { '\n' => 0, '\t' => 4, _ => 1 }
                : display.EnumerateRunes().Sum(rune => Math.Max(0, global::System.Rune.ColumnWidth(new global::System.Rune((uint)rune.Value))));
            _elements.Add(new(starts[i], length, width, display));
        }
    }

    private int SnapBoundary(int index)
    {
        index = Math.Clamp(index, 0, _text.Length);
        var found = Array.BinarySearch(_boundaries, index);
        return found >= 0 ? index : _boundaries[Math.Max(0, ~found - 1)];
    }

    private int PreviousBoundary(int index)
    {
        var found = Array.BinarySearch(_boundaries, Math.Clamp(index, 0, _text.Length));
        return _boundaries[Math.Max(0, found >= 0 ? found - 1 : ~found - 1)];
    }

    private int NextBoundary(int index)
    {
        var found = Array.BinarySearch(_boundaries, Math.Clamp(index, 0, _text.Length));
        return _boundaries[Math.Min(_boundaries.Length - 1, found >= 0 ? found + 1 : ~found)];
    }

    private IEnumerable<TextElement> Elements(WrappedComposerLine line)
    {
        var first = Array.BinarySearch(_boundaries, line.StartIndex);
        for (var i = Math.Max(0, first >= 0 ? first : ~first); i < _elements.Count && _elements[i].Start < line.StartIndex + line.Length; i++)
            yield return _elements[i];
    }

    private int VisualColumn(WrappedComposerLine line, int offset)
        => Elements(line).TakeWhile(element => element.Start < line.StartIndex + offset).Sum(element => element.Width);

    private int OffsetAtColumn(WrappedComposerLine line, int column)
    {
        var cells = 0;
        foreach (var element in Elements(line))
        {
            if (cells + element.Width > column) return element.Start - line.StartIndex;
            cells += element.Width;
        }
        return line.Length;
    }
}
