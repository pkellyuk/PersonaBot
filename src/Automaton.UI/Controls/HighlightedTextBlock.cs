using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Automaton.Core.Services;

namespace Automaton.UI.Controls;

/// <summary>
/// Selectable text that paints search matches with a highlight background.
///
/// Two ways to say what to highlight, because the two panes of the search dialog know
/// different things:
/// <list type="bullet">
/// <item><description><see cref="MarkedText"/> — text already carrying the control-character
/// markers that FTS5's snippet() inserted, used for the hit list. This is the accurate one:
/// the markers came from the tokenizer, so stemmed matches ("running" for "run") are marked.</description></item>
/// <item><description><see cref="SourceText"/> plus <see cref="HighlightTerms"/> — raw message
/// text highlighted by plain case-insensitive term matching, used for the transcript pane where
/// no snippet() output exists.</description></item>
/// </list>
/// Base <c>Text</c> is never set; the control always renders through Inlines.
/// </summary>
public class HighlightedTextBlock : Avalonia.Controls.SelectableTextBlock
{
    public static readonly StyledProperty<string?> MarkedTextProperty =
        AvaloniaProperty.Register<HighlightedTextBlock, string?>(nameof(MarkedText));

    /// <summary>
    /// Text containing <see cref="ConversationSearchService.HighlightStart"/> /
    /// <see cref="ConversationSearchService.HighlightEnd"/> marker pairs around matches.
    /// Takes precedence over <see cref="SourceText"/> when both are set.
    /// </summary>
    public string? MarkedText
    {
        get => GetValue(MarkedTextProperty);
        set => SetValue(MarkedTextProperty, value);
    }

    public static readonly StyledProperty<string?> SourceTextProperty =
        AvaloniaProperty.Register<HighlightedTextBlock, string?>(nameof(SourceText));

    /// <summary>
    /// Unmarked text, highlighted by matching <see cref="HighlightTerms"/> against it.
    /// </summary>
    public string? SourceText
    {
        get => GetValue(SourceTextProperty);
        set => SetValue(SourceTextProperty, value);
    }

    public static readonly StyledProperty<IReadOnlyList<string>?> HighlightTermsProperty =
        AvaloniaProperty.Register<HighlightedTextBlock, IReadOnlyList<string>?>(nameof(HighlightTerms));

    /// <summary>
    /// Terms to highlight within <see cref="SourceText"/>. Ignored when <see cref="MarkedText"/> is used.
    /// </summary>
    public IReadOnlyList<string>? HighlightTerms
    {
        get => GetValue(HighlightTermsProperty);
        set => SetValue(HighlightTermsProperty, value);
    }

    public static readonly StyledProperty<IBrush?> HighlightBackgroundProperty =
        AvaloniaProperty.Register<HighlightedTextBlock, IBrush?>(
            nameof(HighlightBackground),
            new SolidColorBrush(Color.FromRgb(0xC8, 0x8A, 0x00)));

    public IBrush? HighlightBackground
    {
        get => GetValue(HighlightBackgroundProperty);
        set => SetValue(HighlightBackgroundProperty, value);
    }

    public static readonly StyledProperty<IBrush?> HighlightForegroundProperty =
        AvaloniaProperty.Register<HighlightedTextBlock, IBrush?>(
            nameof(HighlightForeground),
            Brushes.Black);

    public IBrush? HighlightForeground
    {
        get => GetValue(HighlightForegroundProperty);
        set => SetValue(HighlightForegroundProperty, value);
    }

    /// <summary>
    /// Caps how much text is rendered. Individual indexed messages run to 100k characters and
    /// building inlines for those stalls the UI thread, so long messages are clipped for display.
    /// </summary>
    public static readonly StyledProperty<int> MaxRenderedLengthProperty =
        AvaloniaProperty.Register<HighlightedTextBlock, int>(nameof(MaxRenderedLength), 20000);

    public int MaxRenderedLength
    {
        get => GetValue(MaxRenderedLengthProperty);
        set => SetValue(MaxRenderedLengthProperty, value);
    }

    static HighlightedTextBlock()
    {
        MarkedTextProperty.Changed.AddClassHandler<HighlightedTextBlock>((control, _) => control.Rebuild());
        SourceTextProperty.Changed.AddClassHandler<HighlightedTextBlock>((control, _) => control.Rebuild());
        HighlightTermsProperty.Changed.AddClassHandler<HighlightedTextBlock>((control, _) => control.Rebuild());
        HighlightBackgroundProperty.Changed.AddClassHandler<HighlightedTextBlock>((control, _) => control.Rebuild());
        HighlightForegroundProperty.Changed.AddClassHandler<HighlightedTextBlock>((control, _) => control.Rebuild());
    }

    private void Rebuild()
    {
        var inlines = Inlines;
        if (inlines == null)
        {
            Inlines = inlines = new InlineCollection();
        }

        inlines.Clear();

        var marked = MarkedText;
        if (!string.IsNullOrEmpty(marked))
        {
            AppendMarked(inlines, Clip(marked));
            return;
        }

        var source = SourceText;
        if (string.IsNullOrEmpty(source))
        {
            return;
        }

        AppendWithTerms(inlines, Clip(source), HighlightTerms);
    }

    private string Clip(string text)
    {
        var limit = MaxRenderedLength;
        if (limit <= 0 || text.Length <= limit)
        {
            return text;
        }

        return text[..limit] + "\n\n[... truncated for display ...]";
    }

    /// <summary>
    /// Splits marker-delimited text into plain and highlighted runs. Unpaired markers are
    /// tolerated — a start with no end highlights to the end of the text.
    /// </summary>
    private void AppendMarked(InlineCollection inlines, string marked)
    {
        var start = ConversationSearchService.HighlightStart;
        var end = ConversationSearchService.HighlightEnd;

        var position = 0;

        while (position < marked.Length)
        {
            var openIndex = marked.IndexOf(start, position, StringComparison.Ordinal);
            if (openIndex < 0)
            {
                AddRun(inlines, marked[position..], highlighted: false);
                return;
            }

            if (openIndex > position)
            {
                AddRun(inlines, marked[position..openIndex], highlighted: false);
            }

            var contentStart = openIndex + start.Length;
            var closeIndex = marked.IndexOf(end, contentStart, StringComparison.Ordinal);

            if (closeIndex < 0)
            {
                AddRun(inlines, marked[contentStart..], highlighted: true);
                return;
            }

            AddRun(inlines, marked[contentStart..closeIndex], highlighted: true);
            position = closeIndex + end.Length;
        }
    }

    /// <summary>
    /// Highlights every occurrence of every term. Overlapping matches are merged so a run is
    /// never emitted twice.
    /// </summary>
    private void AppendWithTerms(InlineCollection inlines, string text, IReadOnlyList<string>? terms)
    {
        var usableTerms = terms?
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (usableTerms == null || usableTerms.Count == 0)
        {
            AddRun(inlines, text, highlighted: false);
            return;
        }

        var spans = new List<(int Start, int End)>();

        foreach (var term in usableTerms)
        {
            var searchFrom = 0;
            while (searchFrom < text.Length)
            {
                var index = text.IndexOf(term, searchFrom, StringComparison.OrdinalIgnoreCase);
                if (index < 0)
                {
                    break;
                }

                spans.Add((index, index + term.Length));
                searchFrom = index + term.Length;
            }
        }

        if (spans.Count == 0)
        {
            AddRun(inlines, text, highlighted: false);
            return;
        }

        spans.Sort((left, right) => left.Start.CompareTo(right.Start));

        var merged = new List<(int Start, int End)>();
        var current = spans[0];

        for (var i = 1; i < spans.Count; i++)
        {
            if (spans[i].Start <= current.End)
            {
                current = (current.Start, Math.Max(current.End, spans[i].End));
                continue;
            }

            merged.Add(current);
            current = spans[i];
        }

        merged.Add(current);

        var position = 0;

        foreach (var span in merged)
        {
            if (span.Start > position)
            {
                AddRun(inlines, text[position..span.Start], highlighted: false);
            }

            AddRun(inlines, text[span.Start..span.End], highlighted: true);
            position = span.End;
        }

        if (position < text.Length)
        {
            AddRun(inlines, text[position..], highlighted: false);
        }
    }

    private void AddRun(InlineCollection inlines, string text, bool highlighted)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        var run = new Run(text);

        if (highlighted)
        {
            run.Background = HighlightBackground;
            run.Foreground = HighlightForeground;
            run.FontWeight = FontWeight.SemiBold;
        }

        inlines.Add(run);
    }
}
