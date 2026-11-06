using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using TableRow = Markdig.Extensions.Tables.TableRow;

namespace AndroidHelper.Presentation;

[Flags]
public enum TextStyle { None = 0, Bold = 1, Italic = 2, Code = 4, Strike = 8, Link = 16 }
public sealed record TextRun(string Text, TextStyle Style = TextStyle.None);
public abstract record ChatBlock;
public sealed record Paragraph(IReadOnlyList<TextRun> Runs, int Heading = 0) : ChatBlock;
public sealed record Code(string Text, string Language) : ChatBlock;
public sealed record Quote(IReadOnlyList<ChatBlock> Blocks) : ChatBlock;
public sealed record ChatList(IReadOnlyList<IReadOnlyList<ChatBlock>> Items, bool Ordered, int Start) : ChatBlock;
public sealed record ChatTable(IReadOnlyList<IReadOnlyList<IReadOnlyList<TextRun>>> Rows, IReadOnlyList<TableColumnAlign?> Alignments, bool HasHeader) : ChatBlock;
public sealed record Rule : ChatBlock;

/// <summary>The same Markdig grammar as Avalonia, projected into Android-independent presentation data.</summary>
public static class TranscriptMarkdown
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UsePipeTables().UseEmphasisExtras(Markdig.Extensions.EmphasisExtras.EmphasisExtraOptions.Strikethrough)
        .UseAutoLinks().DisableHtml().Build();

    public static IReadOnlyList<ChatBlock> Parse(string? text) => Blocks(Markdown.Parse(text ?? string.Empty, Pipeline));

    private static IReadOnlyList<ChatBlock> Blocks(ContainerBlock source)
    {
        var result = new List<ChatBlock>();
        foreach (var block in source)
        {
            switch (block)
            {
                case HeadingBlock heading: result.Add(new Paragraph(Runs(heading.Inline), heading.Level)); break;
                case ParagraphBlock paragraph: result.Add(new Paragraph(Runs(paragraph.Inline))); break;
                case CodeBlock code:
                    result.Add(new Code(code.Lines.ToString(), (code as FencedCodeBlock)?.Info ?? string.Empty));
                    break;
                case Table table:
                    result.Add(new ChatTable(table.OfType<TableRow>().Select(row => (IReadOnlyList<IReadOnlyList<TextRun>>)row
                        .OfType<TableCell>().Select(cell => (IReadOnlyList<TextRun>)cell.OfType<LeafBlock>()
                            .SelectMany(leaf => Runs(leaf.Inline)).ToArray()).ToArray()).ToArray(),
                        table.ColumnDefinitions.Select(c => c.Alignment).ToArray(), table.OfType<TableRow>().FirstOrDefault()?.IsHeader == true));
                    break;
                case ListBlock list:
                    result.Add(new ChatList(list.OfType<ListItemBlock>().Select(Blocks).ToArray(), list.IsOrdered,
                        int.TryParse(list.OrderedStart, out var start) ? start : 1));
                    break;
                case QuoteBlock quote: result.Add(new Quote(Blocks(quote))); break;
                case ThematicBreakBlock: result.Add(new Rule()); break;
                case ContainerBlock container: result.AddRange(Blocks(container)); break;
                case LeafBlock leaf: result.Add(new Paragraph(Runs(leaf.Inline))); break;
            }
        }
        return result;
    }

    private static IReadOnlyList<TextRun> Runs(ContainerInline? source, TextStyle style = TextStyle.None)
    {
        var result = new List<TextRun>();
        if (source == null) return result;
        foreach (var inline in source)
        {
            switch (inline)
            {
                case LiteralInline literal: result.Add(new(literal.Content.ToString(), style)); break;
                case CodeInline code: result.Add(new(code.Content, style | TextStyle.Code)); break;
                case HtmlEntityInline entity: result.Add(new(entity.Transcoded.ToString(), style)); break;
                case LineBreakInline: result.Add(new("\n", style)); break;
                case EmphasisInline emphasis:
                    result.AddRange(Runs(emphasis, style | (emphasis.DelimiterChar == '~' ? TextStyle.Strike
                        : emphasis.DelimiterCount >= 2 ? TextStyle.Bold : TextStyle.Italic)));
                    break;
                case LinkInline link: result.AddRange(Runs(link, style | TextStyle.Link)); break;
                case AutolinkInline link: result.Add(new(link.Url, style | TextStyle.Link)); break;
                case ContainerInline container: result.AddRange(Runs(container, style)); break;
            }
        }
        return result;
    }
}
