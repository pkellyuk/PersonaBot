using System.Text;
using System.Text.Json;
using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Automaton.Cli.Widgets;

internal enum TranscriptLineKind { Text, Heading, Code, Quote, Rule, Table }
internal readonly record struct TranscriptTextLine(string Text, TranscriptLineKind Kind = TranscriptLineKind.Text, IReadOnlyList<TranscriptStyleSpan>? Styles = null);

/// <summary>Presentation only: never executes HTML, opens links or alters stored messages.</summary>
internal static partial class TranscriptMarkdown
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder().UsePipeTables().Build();
    private static readonly JsonSerializerOptions JsonLayout = new() { WriteIndented = true, MaxDepth = 64 };

    internal static IReadOnlyList<TranscriptTextLine> FormatTool(string text, int width)
    {
        var candidate = text.Trim();
        var label = "";
        if (candidate.StartsWith("Result:", StringComparison.OrdinalIgnoreCase))
        {
            label = "Result:";
            candidate = candidate[7..].TrimStart();
        }
        if (candidate.Length is > 0 and <= 262144 && candidate[0] is '{' or '[')
        {
            try
            {
                using var document = JsonDocument.Parse(candidate, new JsonDocumentOptions { MaxDepth = 64 });
                var lines = new List<TranscriptTextLine>();
                if (label.Length > 0) lines.Add(new(label, TranscriptLineKind.Heading));
                lines.AddRange(TranscriptSyntax.Highlight(SafeText(JsonSerializer.Serialize(document.RootElement, JsonLayout)), "json"));
                return lines;
            }
            catch (JsonException) { /* Non-JSON tool output remains literal and complete. */ }
        }
        return Format(text, false, width);
    }

    internal static IReadOnlyList<TranscriptTextLine> Format(string text, bool markdown, int width)
    {
        text = SafeText(text);
        if (!markdown) return text.Split('\n').Select(line => new TranscriptTextLine(line)).ToArray();
        var lines = new List<TranscriptTextLine>();
        foreach (var block in Markdown.Parse(text, Pipeline)) Render(block, lines, "", Math.Max(1, width));
        while (lines.Count > 0 && lines[^1].Text.Length == 0) lines.RemoveAt(lines.Count - 1);
        return lines;
    }

    private static void Render(Block block, List<TranscriptTextLine> lines, string indent, int width)
    {
        switch (block)
        {
            case CodeBlock code:
                var language = (code as FencedCodeBlock)?.Info ?? "";
                lines.Add(new(indent + (language.Length == 0 ? "── code ──" : $"── {language} ──"), TranscriptLineKind.Code));
                var source = code.Lines.ToString().Replace("\r\n", "\n");
                foreach (var line in TranscriptSyntax.Highlight(source, language)) lines.Add(Prefix(line, indent));
                lines.Add(new(indent + "────────", TranscriptLineKind.Code));
                Blank(lines);
                break;
            case HeadingBlock heading:
                lines.AddRange(InlineContent(heading.Inline).Lines(indent, TranscriptLineKind.Heading));
                Blank(lines);
                break;
            case ThematicBreakBlock:
                lines.Add(new(indent + new string('─', Math.Max(1, Math.Min(40, width - indent.Length))), TranscriptLineKind.Rule));
                Blank(lines);
                break;
            case QuoteBlock quote:
                foreach (var child in quote) Render(child, lines, indent + "│ ", width);
                break;
            case ListBlock list:
                var number = int.TryParse(list.OrderedStart, out var start) ? start : 1;
                foreach (var item in list)
                {
                    var itemLines = new List<TranscriptTextLine>();
                    if (item is ContainerBlock container)
                        foreach (var child in container) Render(child, itemLines, "", Math.Max(1, width - indent.Length - 3));
                    while (itemLines.Count > 0 && itemLines[^1].Text.Length == 0) itemLines.RemoveAt(itemLines.Count - 1);
                    var marker = list.IsOrdered ? $"{number++}. " : "• ";
                    for (var i = 0; i < itemLines.Count; i++)
                        lines.Add(Prefix(itemLines[i], indent + (i == 0 ? marker : new string(' ', marker.Length))));
                }
                Blank(lines);
                break;
            case Table table:
                RenderTable(table, lines, indent, width);
                Blank(lines);
                break;
            case LeafBlock leaf:
                var content = leaf.Inline != null ? InlineContent(leaf.Inline) : new StyledInlineText(leaf.Lines.ToString(), null);
                lines.AddRange(content.Lines(indent, indent.Contains('│') ? TranscriptLineKind.Quote : TranscriptLineKind.Text));
                Blank(lines);
                break;
            case ContainerBlock container:
                foreach (var child in container) Render(child, lines, indent, width);
                break;
        }
    }

    private static void RenderTable(Table table, List<TranscriptTextLine> lines, string indent, int width)
    {
        var rows = table.OfType<TableRow>().Select(row => row.OfType<TableCell>().Select(cell =>
        {
            var builder = new InlineBuilder(); var first = true;
            foreach (var leaf in cell.OfType<LeafBlock>())
            {
                if (!first) builder.Append(" "); first = false;
                var content = InlineContent(leaf.Inline);
                builder.Append(content with { Text = content.Text.Replace('\n', ' ') });
            }
            return builder.Build();
        }).ToArray()).ToArray();
        if (rows.Length == 0) return;
        var columns = rows.Max(row => row.Length);
        var sizes = Enumerable.Range(0, columns).Select(i => rows.Max(row => i < row.Length ? CellWidth(row[i].Text) : 0)).ToArray();
        if (sizes.Sum() + Math.Max(0, columns - 1) * 3 + indent.Length <= width)
        {
            for (var r = 0; r < rows.Length; r++)
            {
                var builder = new InlineBuilder(); builder.Append(indent);
                for (var c = 0; c < columns; c++)
                {
                    if (c > 0) builder.Append(" │ ");
                    var cell = c < rows[r].Length ? rows[r][c] : new StyledInlineText("", null);
                    builder.Append(cell); builder.Append(new string(' ', sizes[c] - CellWidth(cell.Text)));
                }
                lines.AddRange(builder.Build().Lines("", r == 0 ? TranscriptLineKind.Heading : TranscriptLineKind.Table));
                if (r == 0) lines.Add(new(indent + string.Join("─┼─", sizes.Select(size => new string('─', size))), TranscriptLineKind.Rule));
            }
        }
        else
        {
            // A narrow terminal gets complete labelled records, never clipped cells.
            for (var r = 1; r < rows.Length; r++)
            {
                for (var c = 0; c < columns; c++)
                {
                    var builder = new InlineBuilder(); builder.Append(indent);
                    builder.Append(c < rows[0].Length && rows[0][c].Text.Length > 0 ? rows[0][c] : new StyledInlineText($"Column {c + 1}", null));
                    builder.Append(": ");
                    if (c < rows[r].Length) builder.Append(rows[r][c]);
                    lines.AddRange(builder.Build().Lines("", TranscriptLineKind.Table));
                }
                Blank(lines);
            }
            if (rows.Length == 1)
            {
                var builder = new InlineBuilder(); builder.Append(indent);
                for (var c = 0; c < rows[0].Length; c++) { if (c > 0) builder.Append(" | "); builder.Append(rows[0][c]); }
                lines.AddRange(builder.Build().Lines("", TranscriptLineKind.Heading));
            }
        }
    }

    private static int CellWidth(string text) => text.EnumerateRunes().Sum(rune => Math.Max(0, global::System.Rune.ColumnWidth(new global::System.Rune((uint)rune.Value))));

    private static void Blank(List<TranscriptTextLine> lines)
    {
        if (lines.Count > 0 && lines[^1].Text.Length != 0) lines.Add(new(""));
    }

    internal static string SafeText(string text)
    {
        var safe = new StringBuilder(text.Length);
        foreach (var ch in text.Replace("\r\n", "\n").Replace('\r', '\n'))
        {
            if (ch == '\t') safe.Append("    ");
            else if (ch == '\n' || !char.IsControl(ch)) safe.Append(ch);
            else safe.Append('�');
        }
        return safe.ToString();
    }
}
