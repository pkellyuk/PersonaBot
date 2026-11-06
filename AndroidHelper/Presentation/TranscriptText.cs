using System.Text;
using System.Text.RegularExpressions;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace AndroidHelper.Presentation;

public static class TranscriptText
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder().UsePreciseSourceLocation().DisableHtml().Build();
    private static readonly Regex Think = new("<think>(.*?)(</think>|$)", RegexOptions.Singleline);

    /// <summary>Thinking tags in code are examples, not instructions to hide message content.</summary>
    public static (string Thinking, string Answer) SplitThinking(string text)
    {
        var thinking = new StringBuilder();
        var mask = MaskCode(text);
        var close = mask.IndexOf("</think>", StringComparison.Ordinal);
        var open = mask.IndexOf("<think>", StringComparison.Ordinal);
        if (close >= 0 && (open < 0 || close < open))
        {
            thinking.Append(text[..close]);
            text = text[(close + "</think>".Length)..];
            mask = MaskCode(text);
        }
        var answer = new StringBuilder();
        var position = 0;
        foreach (Match match in Think.Matches(mask))
        {
            answer.Append(text.AsSpan(position, match.Index - position));
            if (thinking.Length > 0) thinking.Append('\n');
            var content = match.Groups[1];
            thinking.Append(text.AsSpan(content.Index, content.Length));
            position = match.Index + match.Length;
        }
        answer.Append(text.AsSpan(position));
        return (thinking.ToString().Trim(), answer.ToString().Trim('\r', '\n'));
    }

    private static string MaskCode(string text)
    {
        var mask = text.ToCharArray();
        var document = Markdown.Parse(text, Pipeline);
        Visit(document);
        return new string(mask);

        void Protect(SourceSpan span)
        {
            if (span.Start < 0 || span.End < span.Start) return;
            for (var i = span.Start; i <= Math.Min(span.End, mask.Length - 1); i++)
                if (mask[i] is not ('\n' or '\r')) mask[i] = ' ';
        }

        void Visit(Block block)
        {
            if (block is CodeBlock code) Protect(code.Span);
            else if (block is ContainerBlock container)
                foreach (var child in container) Visit(child);
            else if (block is LeafBlock { Inline: { } inline }) VisitInline(inline);
        }

        void VisitInline(ContainerInline source)
        {
            foreach (var inline in source)
                if (inline is CodeInline code) Protect(code.Span);
                else if (inline is ContainerInline container) VisitInline(container);
        }
    }
}
