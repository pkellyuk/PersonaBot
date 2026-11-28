using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace PersonaBot;

internal static partial class ReplySpeechText
{
    private const string Endings = ".?!。？！";
    private static readonly MarkdownPipeline MarkdownPipeline = new MarkdownPipelineBuilder().UsePipeTables().Build();

    [GeneratedRegex(@"\A(?:hi|hello|hey)(?: there)?[.!?]?\z|\A(?:(?:hi|hello|hey)[.!?] )?(?:yes, )?(?:i can hear you|i got your message)[.!]?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Greeting();

    [GeneratedRegex(@"\A[\p{L}\p{M}\p{N} ,.!?'’\-。？！、，،¿¡]+\z")]
    private static partial Regex Prose();

    [GeneratedRegex(@"(?<![\w-])(?:[bcdlps-]?[rwxst-]{9}|[r-][w-][xs-]|0[0-7]{3})(?![\w-])|\b(?:mode|permissions?) (?:is |are )?[0-7]{3}\b|(?:^| )-\S|[.?!。？！]{2}|(?:\p{L}\.\w|\d\.\p{L}|\d+(?:\.\d+){2,})|\b(?:sudo|chmod|chown|mkdir|grep|curl)\b|\b(?:type|run) (?:ls|cd|git|npm|dotnet|python|bash|echo|apt|pip|rm|cat|touch|cp|mv)\b|^(?-i:ls|cd|git|npm|dotnet|python|bash|echo|apt|pip|rm|cat|touch|cp|mv)(?:\s|[.!?]|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TechnicalLiteral();

    [GeneratedRegex(@"\A(?:(?:see|check|read|refer to|look in) (?:.* )?(?:the )?chat|(?:the )?(?:[\w-]+ ){0,3}(?:details|commands|instructions|permissions|logs|answer) (?:are |is |can be found )?(?:in|above in|below in) (?:the )?chat|(?:i put|i've put|i left|i've left) (?:.* )?in (?:the )?chat|sure|of course|here(?:'s| is) (?:what i found|a summary|the answer))[.!?]?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Filler();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"(?<=[.!?])\s+|(?<=[。？！])")]
    private static partial Regex SentenceBreak();

    [GeneratedRegex(@"\A(?:done|all done|complete|completed|finished|okay|ok|understood)[.!]?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Acknowledgement();

    internal static string? BriefGreeting(string text) => Greeting().IsMatch(text.Trim()) ? text.Trim() : null;

    internal static string? FirstSafeSentence(string? text, bool modelOutput = false) =>
        FindSentence(text, modelOutput, forNotification: false);

    internal static string? NotificationPreview(string text)
    {
        const int maxLength = 72;
        if (FindSentence(text, modelOutput: false, forNotification: true) is not { } sentence) return null;
        var boundaries = StringInfo.ParseCombiningCharacters(sentence);
        if (boundaries.Length <= maxLength) return sentence;
        var prefix = sentence[..boundaries[maxLength - 1]];
        var lastSpace = prefix.LastIndexOf(' ');
        if (lastSpace >= boundaries[maxLength * 2 / 3]) prefix = prefix[..lastSpace];
        return prefix.TrimEnd(' ', ',', ';', ':', '.') + "…";
    }

    private static string? FindSentence(string? text, bool modelOutput, bool forNotification)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        text = text.TrimEnd();
        if (modelOutput)
        {
            text = text.TrimStart();
            if (text.Length >= 2 && (text[0], text[^1]) is ('"', '"') or ('“', '”'))
                text = text[1..^1].Trim();
            if (text.StartsWith("- ", StringComparison.Ordinal)) text = text[2..];
        }

        string? brief = null;
        var document = Markdown.Parse(text, MarkdownPipeline);
        var paragraphs = forNotification ? document.Descendants<ParagraphBlock>() : document.OfType<ParagraphBlock>();
        foreach (var paragraph in paragraphs)
        {
            var plain = new StringBuilder();
            AppendInlines(paragraph.Inline, plain);
            var paragraphText = Spaces().Replace(plain.ToString(), " ").Replace(" — ", ", ").Replace(" – ", ", ").Trim();
            foreach (var chunk in SentenceBreak().Split(paragraphText))
            {
                var sentence = chunk.Trim();
                if (sentence.Length == 0 || (!forNotification && sentence.Length > 240) ||
                    !Prose().IsMatch(sentence) || TechnicalLiteral().IsMatch(sentence) ||
                    Filler().IsMatch(sentence) || !sentence.Any(char.IsLetter)) continue;
                if (BriefGreeting(sentence) != null || (forNotification && Acknowledgement().IsMatch(sentence)))
                {
                    brief ??= sentence;
                    continue;
                }
                if (forNotification || Endings.Contains(sentence[^1])) return sentence;
                if (modelOutput) return sentence + ".";
            }
        }
        return brief;
    }

    private static void AppendInlines(ContainerInline? nodes, StringBuilder output)
    {
        for (var node = nodes?.FirstChild; node != null; node = node.NextSibling)
        {
            switch (node)
            {
                case LiteralInline literal: output.Append(literal.Content.ToString()); break;
                case LineBreakInline: output.Append(' '); break;
                case EmphasisInline emphasis: AppendInlines(emphasis, output); break;
                default: output.Append('`'); break; // Keep this sentence ineligible if an inline contains code, a link or markup.
            }
        }
    }
}
