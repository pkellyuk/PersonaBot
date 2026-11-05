using System.Text;
using Markdig.Syntax.Inlines;

namespace Automaton.Cli.Widgets;

[Flags]
internal enum TranscriptInlineStyle
{
    None = 0, Strong = 1, Emphasis = 2, Code = 4, Link = 8,
    Keyword = 16, String = 32, Number = 64, Comment = 128, Property = 256, Added = 512, Removed = 1024
}
internal readonly record struct TranscriptStyleSpan(int Start, int Length, TranscriptInlineStyle Style);

internal static partial class TranscriptMarkdown
{
    private sealed record StyledInlineText(string Text, IReadOnlyList<TranscriptStyleSpan>? Styles)
    {
        internal IEnumerable<TranscriptTextLine> Lines(string prefix, TranscriptLineKind kind)
        {
            var start = 0;
            foreach (var line in Text.Split('\n'))
            {
                yield return Prefix(new(line, kind, SliceStyles(Styles, start, line.Length)), prefix);
                start += line.Length + 1;
            }
        }
    }

    private sealed class InlineBuilder
    {
        private readonly StringBuilder _text = new();
        private readonly List<TranscriptStyleSpan> _styles = [];
        internal void Append(string text, TranscriptInlineStyle style = TranscriptInlineStyle.None)
        {
            text = SafeText(text);
            if (text.Length == 0) return;
            var start = _text.Length; _text.Append(text);
            if (style == TranscriptInlineStyle.None) return;
            if (_styles.Count > 0 && _styles[^1] is var previous && previous.Style == style && previous.Start + previous.Length == start)
                _styles[^1] = previous with { Length = previous.Length + text.Length };
            else _styles.Add(new(start, text.Length, style));
        }
        internal void Append(StyledInlineText content)
        {
            var offset = _text.Length; _text.Append(content.Text);
            if (content.Styles != null) _styles.AddRange(content.Styles.Select(span => span with { Start = span.Start + offset }));
        }
        internal StyledInlineText Build() => new(_text.ToString(), _styles.Count == 0 ? null : _styles.ToArray());
    }

    private static StyledInlineText InlineContent(ContainerInline? container, TranscriptInlineStyle style = TranscriptInlineStyle.None)
    {
        var result = new InlineBuilder();
        for (var inline = container?.FirstChild; inline != null; inline = inline.NextSibling)
        {
            switch (inline)
            {
                case LiteralInline literal: result.Append(literal.Content.ToString(), style); break;
                case CodeInline code: result.Append(code.Content, style | TranscriptInlineStyle.Code); break;
                case LineBreakInline lineBreak: result.Append(lineBreak.IsHard ? "\n" : " ", style); break;
                case EmphasisInline emphasis:
                    var emphasisStyle = emphasis.DelimiterCount >= 2 ? TranscriptInlineStyle.Strong : TranscriptInlineStyle.Emphasis;
                    if (emphasis.DelimiterCount == 3) emphasisStyle |= TranscriptInlineStyle.Emphasis;
                    result.Append(InlineContent(emphasis, style | emphasisStyle)); break;
                case LinkInline link:
                    var label = InlineContent(link, style | TranscriptInlineStyle.Link);
                    if (link.IsImage) result.Append("[Image: ", style | TranscriptInlineStyle.Link);
                    result.Append(label);
                    if (link.IsImage) result.Append("]", style | TranscriptInlineStyle.Link);
                    if (!string.IsNullOrEmpty(link.Url) && link.Url != label.Text)
                        result.Append(" (" + link.Url + ")", style | TranscriptInlineStyle.Link);
                    break;
                case AutolinkInline link: result.Append(link.Url, style | TranscriptInlineStyle.Link); break;
                case HtmlInline html: result.Append(html.Tag, style); break;
                case HtmlEntityInline entity: result.Append(entity.Transcoded.ToString(), style); break;
                case ContainerInline child: result.Append(InlineContent(child, style)); break;
            }
        }
        return result.Build();
    }

    private static TranscriptTextLine Prefix(TranscriptTextLine line, string prefix) => line with
    {
        Text = prefix + line.Text,
        Styles = line.Styles?.Select(span => span with { Start = span.Start + prefix.Length }).ToArray()
    };

    /// <summary>UTF-16 offsets follow selection/copy offsets; binary search avoids rescanning all spans for every wrap.</summary>
    internal static IReadOnlyList<TranscriptStyleSpan>? SliceStyles(IReadOnlyList<TranscriptStyleSpan>? spans, int start, int length)
    {
        if (spans == null || length == 0) return null;
        var low = 0; var high = spans.Count;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (spans[middle].Start + spans[middle].Length <= start) low = middle + 1; else high = middle;
        }
        List<TranscriptStyleSpan>? result = null;
        for (var i = low; i < spans.Count && spans[i].Start < start + length; i++)
        {
            var span = spans[i]; var first = Math.Max(start, span.Start); var end = Math.Min(start + length, span.Start + span.Length);
            (result ??= []).Add(new(first - start, end - first, span.Style));
        }
        return result;
    }
}
