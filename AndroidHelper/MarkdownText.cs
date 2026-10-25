using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Android.Graphics;
using Android.Text;
using Android.Text.Style;
using Java.Lang;

namespace AndroidHelper;

/// <summary>
/// A model's markdown as a phone can show it in a chat bubble: headings bold, **bold**, *italic*,
/// `code` and code blocks in monospace on a dark band, bullets as bullets, and tables - which never
/// fit a phone's width - as one small block per row ("Header: value" lines). Nothing is clickable:
/// the bubble is a list row.
/// </summary>
public static class MarkdownText
{
    private static readonly Regex HeadingLine = new(@"^\s{0,3}(#{1,6})\s+(.*)$", RegexOptions.Compiled);
    private static readonly Regex BulletLine = new(@"^(\s*)[-*+]\s+(.*)$", RegexOptions.Compiled);
    private static readonly Regex NumberedLine = new(@"^(\s*)(\d+[.)])\s+(.*)$", RegexOptions.Compiled);
    private static readonly Regex RuleLine = new(@"^\s{0,3}([-*_])(\s*\1){2,}\s*$", RegexOptions.Compiled);
    private static readonly Regex TableRule = new(@"^\s*\|?\s*:?-{2,}:?\s*(\|\s*:?-{2,}:?\s*)*\|?\s*$", RegexOptions.Compiled);

    private static readonly Color CodeBand = Color.Argb(255, 20, 16, 36);

    /// <summary>Formats <paramref name="markdown"/> for a TextView.</summary>
    public static ICharSequence Format(string? markdown)
    {
        var output = new SpannableStringBuilder();
        if (string.IsNullOrEmpty(markdown))
        {
            return output;
        }

        var lines = markdown.Replace("\r\n", "\n").Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];

            // A fenced code block, as it is: monospace on a band.
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                var code = new List<string>();
                i++;
                while (i < lines.Length && !lines[i].TrimStart().StartsWith("```", StringComparison.Ordinal))
                {
                    code.Add(lines[i]);
                    i++;
                }

                NewParagraph(output);
                Styled(output, string.Join("\n", code), new TypefaceSpan("monospace"), new RelativeSizeSpan(0.85f), new BackgroundColorSpan(CodeBand));
                continue;
            }

            // A table: header, rule, rows - each row becomes a block of "Header: value" lines.
            if (line.TrimStart().StartsWith('|') && i + 1 < lines.Length && TableRule.IsMatch(lines[i + 1]))
            {
                var headers = Cells(line);
                i += 2;
                var first = true;
                while (i < lines.Length && lines[i].TrimStart().StartsWith('|'))
                {
                    var cells = Cells(lines[i]);
                    NewParagraph(output);
                    if (!first)
                    {
                        output.Append("\n");
                    }

                    first = false;
                    for (var c = 0; c < cells.Count; c++)
                    {
                        if (c > 0)
                        {
                            output.Append("\n");
                        }

                        var header = c < headers.Count ? headers[c] : string.Empty;
                        if (header.Length > 0 && headers.Count > 1)
                        {
                            Styled(output, header + ": ", new StyleSpan(TypefaceStyle.Bold));
                        }

                        Inline(output, cells[c]);
                    }

                    i++;
                }

                i--;
                continue;
            }

            NewLine(output, i);
            if (RuleLine.IsMatch(line))
            {
                Styled(output, "────────", new ForegroundColorSpan(NeonTheme.Dim));
                continue;
            }

            var heading = HeadingLine.Match(line);
            if (heading.Success)
            {
                var start = output.Length();
                Inline(output, heading.Groups[2].Value);
                output.SetSpan(new StyleSpan(TypefaceStyle.Bold), start, output.Length(), SpanTypes.ExclusiveExclusive);
                output.SetSpan(new RelativeSizeSpan(heading.Groups[1].Value.Length <= 2 ? 1.2f : 1.1f), start, output.Length(), SpanTypes.ExclusiveExclusive);
                continue;
            }

            var bullet = BulletLine.Match(line);
            if (bullet.Success)
            {
                output.Append(new string(' ', bullet.Groups[1].Value.Length) + "• ");
                Inline(output, bullet.Groups[2].Value);
                continue;
            }

            var numbered = NumberedLine.Match(line);
            if (numbered.Success)
            {
                output.Append(new string(' ', numbered.Groups[1].Value.Length) + numbered.Groups[2].Value + " ");
                Inline(output, numbered.Groups[3].Value);
                continue;
            }

            if (line.TrimStart().StartsWith('>'))
            {
                var start = output.Length();
                Inline(output, line.TrimStart().TrimStart('>').TrimStart());
                output.SetSpan(new StyleSpan(TypefaceStyle.Italic), start, output.Length(), SpanTypes.ExclusiveExclusive);
                output.SetSpan(new ForegroundColorSpan(NeonTheme.Dim), start, output.Length(), SpanTypes.ExclusiveExclusive);
                continue;
            }

            Inline(output, line);
        }

        return output;
    }

    /// <summary>A line break before every line but the first.</summary>
    private static void NewLine(SpannableStringBuilder output, int index)
    {
        if (index > 0 && output.Length() > 0)
        {
            output.Append("\n");
        }
    }

    /// <summary>A block (code, a table row) starts on a line of its own.</summary>
    private static void NewParagraph(SpannableStringBuilder output)
    {
        if (output.Length() > 0 && output.CharAt(output.Length() - 1) != '\n')
        {
            output.Append("\n");
        }
    }

    private static List<string> Cells(string row)
    {
        var trimmed = row.Trim();
        if (trimmed.StartsWith('|'))
        {
            trimmed = trimmed[1..];
        }

        if (trimmed.EndsWith('|'))
        {
            trimmed = trimmed[..^1];
        }

        return trimmed.Split('|').Select(c => c.Trim()).ToList();
    }

    private static void Styled(SpannableStringBuilder output, string text, params Java.Lang.Object[] spans)
    {
        var start = output.Length();
        output.Append(text);
        foreach (var span in spans)
        {
            output.SetSpan(span, start, output.Length(), SpanTypes.ExclusiveExclusive);
        }
    }

    /// <summary>`code`, **bold**, __bold__, *italic*, and [text](link) shown as its text.</summary>
    private static void Inline(SpannableStringBuilder output, string text)
    {
        var i = 0;
        while (i < text.Length)
        {
            if (text[i] == '`')
            {
                var end = text.IndexOf('`', i + 1);
                if (end > i)
                {
                    Styled(output, text[(i + 1)..end], new TypefaceSpan("monospace"), new BackgroundColorSpan(CodeBand));
                    i = end + 1;
                    continue;
                }
            }

            if ((text.AsSpan(i).StartsWith("**") || text.AsSpan(i).StartsWith("__")) && i + 2 < text.Length)
            {
                var marker = text.Substring(i, 2);
                var end = text.IndexOf(marker, i + 2, StringComparison.Ordinal);
                if (end > i + 2)
                {
                    var start = output.Length();
                    Inline(output, text[(i + 2)..end]);
                    output.SetSpan(new StyleSpan(TypefaceStyle.Bold), start, output.Length(), SpanTypes.ExclusiveExclusive);
                    i = end + 2;
                    continue;
                }
            }

            // *italic*, but not a lone * or one before a space ("2 * 3").
            if (text[i] == '*' && i + 1 < text.Length && !char.IsWhiteSpace(text[i + 1]))
            {
                var end = text.IndexOf('*', i + 1);
                if (end > i + 1 && !char.IsWhiteSpace(text[end - 1]))
                {
                    var start = output.Length();
                    Inline(output, text[(i + 1)..end]);
                    output.SetSpan(new StyleSpan(TypefaceStyle.Italic), start, output.Length(), SpanTypes.ExclusiveExclusive);
                    i = end + 1;
                    continue;
                }
            }

            if (text[i] == '[')
            {
                var close = text.IndexOf("](", i + 1, StringComparison.Ordinal);
                var paren = close > i ? text.IndexOf(')', close + 2) : -1;
                if (close > i && paren > close)
                {
                    Styled(output, text[(i + 1)..close], new UnderlineSpan());
                    i = paren + 1;
                    continue;
                }
            }

            var next = NextMarker(text, i + 1);
            output.Append(text[i..next]);
            i = next;
        }
    }

    /// <summary>Where the next character that might start formatting is, or the end.</summary>
    private static int NextMarker(string text, int from)
    {
        for (var i = from; i < text.Length; i++)
        {
            if (text[i] is '`' or '*' or '_' or '[')
            {
                return i;
            }
        }

        return text.Length;
    }
}
