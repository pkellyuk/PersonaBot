using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;


using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace PersonaBot;

/// <summary>Native, selectable Markdown adapted from Automaton dev e3c7225. No HTML or remote images are executed.</summary>
public sealed class MarkdownText : ContentControl
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UsePipeTables().UseEmphasisExtras(Markdig.Extensions.EmphasisExtras.EmphasisExtraOptions.Strikethrough)
        .UseAutoLinks().DisableHtml().Build();

    public static readonly StyledProperty<string?> TextProperty = AvaloniaProperty.Register<MarkdownText, string?>(nameof(Text));

    public string? Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    static MarkdownText()
    {
        TextProperty.Changed.AddClassHandler<MarkdownText>((view, _) => view.Rebuild());
        FontSizeProperty.Changed.AddClassHandler<MarkdownText>((view, _) => view.Rebuild());
    }

    private void Rebuild()
    {
        if (OperatingSystem.IsAndroid())
        {
            Content = new SelectableTextBlock { Text = Text, TextWrapping = TextWrapping.Wrap };
            return;
        }

        var document = Markdown.Parse(Text ?? string.Empty, Pipeline);
        Content = RenderBlocks(document);
    }

    private StackPanel RenderBlocks(ContainerBlock blocks)
    {
        // Paragraph separation must remain visible at the user's chosen chat zoom.
        var panel = new StackPanel { Spacing = FontSize * 0.7 };
        foreach (var block in blocks)
        {
            panel.Children.Add(RenderBlock(block));
        }

        return panel;
    }

    private Control RenderBlock(Block block)
    {
        switch (block)
        {
            case HeadingBlock heading:
                var title = RenderText(heading.Inline);
                title.FontSize = FontSize * (heading.Level switch { 1 => 1.5, 2 => 1.3, _ => 1.1 });
                title.FontWeight = FontWeight.Bold;
                title.Margin = new Thickness(0, 6, 0, 2);
                return title;
            case ParagraphBlock paragraph:
                return RenderText(paragraph.Inline);
            case ListBlock list:
                var rows = new StackPanel { Spacing = 4 };
                var number = int.TryParse(list.OrderedStart, out var start) ? start : 1;
                foreach (var item in list.OfType<ListItemBlock>())
                {
                    var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
                    var marker = new TextBlock
                    {
                        Text = list.IsOrdered ? $"{number++}." : "•",
                        Margin = new Thickness(0, 0, 10, 0),
                        MinWidth = FontSize,
                        FontSize = FontSize
                    };
                    marker.Bind(TextBlock.ForegroundProperty, this.GetObservable(ForegroundProperty));
                    marker.Bind(TextBlock.FontFamilyProperty, this.GetObservable(FontFamilyProperty));
                    row.Children.Add(marker);
                    var body = RenderBlocks(item);
                    Grid.SetColumn(body, 1);
                    row.Children.Add(body);
                    rows.Children.Add(row);
                }

                return rows;
            case Table table:
                return RenderTable(table);
            case QuoteBlock quote:
                var quoted = new Border
                {
                    BorderThickness = new Thickness(3, 0, 0, 0),
                    Padding = new Thickness(12, 2, 0, 2),
                    Child = RenderBlocks(quote)
                };
                quoted.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("AccentPrimaryBrush"));
                return quoted;
            case CodeBlock code:
                var codeText = PlainText(code.Lines.ToString());
                codeText.FontFamily = new FontFamily("Consolas, Courier New, monospace");
                return new Border { Padding = new Thickness(8), Child = codeText };
            case ThematicBreakBlock:
                var rule = new Border { Height = 1, Margin = new Thickness(0, 6) };
                rule.Bind(Border.BackgroundProperty, new DynamicResourceExtension("BorderPrimaryBrush"));
                return rule;
            case ContainerBlock container:
                return RenderBlocks(container);
            case LeafBlock leaf:
                return leaf.Inline != null ? RenderText(leaf.Inline) : PlainText(leaf.Lines.ToString());
            default:
                return new TextBlock();
        }
    }

    private Control RenderTable(Table table)
    {
        var grid = new Grid { HorizontalAlignment = HorizontalAlignment.Left };
        var columns = table.OfType<TableRow>().Select(r => r.Count).DefaultIfEmpty(0).Max();
        for (var i = 0; i < columns; i++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        }

        for (var rowIndex = 0; rowIndex < table.Count; rowIndex++)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var row = (TableRow)table[rowIndex];
            for (var column = 0; column < row.Count; column++)
            {
                var body = RenderBlocks((TableCell)row[column]);
                if (row.IsHeader)
                {
                    TextElement.SetFontWeight(body, FontWeight.SemiBold);
                    foreach (var heading in body.Children.OfType<SelectableTextBlock>())
                    {
                        heading.FontWeight = FontWeight.SemiBold;
                    }
                }

                if (column < table.ColumnDefinitions.Count)
                {
                    body.HorizontalAlignment = table.ColumnDefinitions[column].Alignment switch
                    {
                        TableColumnAlign.Right => HorizontalAlignment.Right,
                        TableColumnAlign.Center => HorizontalAlignment.Center,
                        _ => HorizontalAlignment.Left
                    };
                }

                var cell = new Border
                {
                    Child = body,
                    Padding = new Thickness(10, 6),
                    BorderThickness = new Thickness(column == 0 ? 1 : 0, rowIndex == 0 ? 1 : 0, 1, 1)
                };
                cell.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("BorderPrimaryBrush"));
                if (row.IsHeader)
                {
                    cell.Bind(Border.BackgroundProperty, new DynamicResourceExtension("BgPrimaryBrush"));
                }

                Grid.SetColumn(cell, column);
                Grid.SetRow(cell, rowIndex);
                grid.Children.Add(cell);
            }
        }

        // Wide tables scroll within their bubble instead of widening the entire transcript.
        return new ScrollViewer
        {
            Content = grid,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled
        };
    }

    private SelectableTextBlock PlainText(string text)
    {
        var block = new SelectableTextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = FontSize };
        block.Bind(TextBlock.ForegroundProperty, this.GetObservable(ForegroundProperty));
        block.Bind(TextBlock.FontFamilyProperty, this.GetObservable(FontFamilyProperty));
        return block;
    }

    private SelectableTextBlock RenderText(ContainerInline? source)
    {
        var text = PlainText(string.Empty);
        text.Inlines = new InlineCollection();
        var links = new List<(int Start, int End, string Url)>();
        var position = 0;
        if (source != null)
        {
            Append(source, text.Inlines, links, ref position);
        }

        text.PointerReleased += async (_, e) =>
        {
            if (e.InitialPressMouseButton != MouseButton.Left || text.SelectionStart != text.SelectionEnd)
            {
                return;
            }

            var hit = text.TextLayout.HitTestPoint(e.GetPosition(text));
            var link = links.FirstOrDefault(l => hit.IsInside && hit.TextPosition >= l.Start && hit.TextPosition < l.End);
            if (link.Url != null && Uri.TryCreate(link.Url, UriKind.Absolute, out var uri)
                && uri.Scheme is "http" or "https" or "mailto")
            {
                System.Diagnostics.Trace.WriteLine($"MarkdownText.RenderText: link clicked ({uri.Scheme}, {link.Url.Length} chars); opening it");
                try
                {
                    if (TopLevel.GetTopLevel(this)?.Launcher is { } launcher)
                    {
                        var launched = await launcher.LaunchUriAsync(uri);
                        System.Diagnostics.Trace.WriteLine($"MarkdownText.RenderText: link launch {(launched ? "succeeded" : "was refused")}");
                    }
                    else
                    {
                        System.Diagnostics.Trace.WriteLine("MarkdownText.RenderText: no launcher available; link not opened");
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Trace.TraceWarning($"MarkdownText.RenderText: opening a {uri.Scheme} link failed: {ex.Message}");
                    System.Diagnostics.Trace.WriteLine(ex);
                }
            }
        };
        return text;
    }

    private void Append(ContainerInline source, InlineCollection target, List<(int Start, int End, string Url)> links, ref int position)
    {
        foreach (var inline in source)
        {
            switch (inline)
            {
                case LiteralInline literal:
                    position += Add(literal.Content.ToString());
                    break;
                case CodeInline code:
                    var run = new Run(code.Content) { FontFamily = new FontFamily("Consolas, Courier New, monospace") };
                    run.Bind(TextElement.BackgroundProperty, new DynamicResourceExtension("BgPrimaryBrush"));
                    target.Add(run);
                    position += code.Content.Length;
                    break;
                case LineBreakInline:
                    // Chat responses use literal newlines for verse and other deliberately
                    // laid-out text, even without Markdown's two trailing spaces.
                    position += Add("\n");
                    break;
                case HtmlEntityInline entity:
                    position += Add(entity.Transcoded.ToString());
                    break;
                case EmphasisInline emphasis:
                    var span = new Span();
                    if (emphasis.DelimiterChar == '~')
                    {
                        span.TextDecorations = TextDecorations.Strikethrough;
                    }
                    else if (emphasis.DelimiterCount >= 2)
                    {
                        span.FontWeight = FontWeight.Bold;
                    }
                    else
                    {
                        span.FontStyle = FontStyle.Italic;
                    }

                    Append(emphasis, span.Inlines, links, ref position);
                    target.Add(span);
                    break;
                case LinkInline link:
                    var label = new Span { TextDecorations = TextDecorations.Underline };
                    var start = position;
                    Append(link, label.Inlines, links, ref position);
                    if (!link.IsImage)
                    {
                        links.Add((start, position, link.GetDynamicUrl?.Invoke() ?? link.Url ?? string.Empty));
                    }

                    target.Add(label);
                    break;
                case AutolinkInline auto:
                    var autoStart = position;
                    target.Add(new Run(auto.Url) { TextDecorations = TextDecorations.Underline });
                    position += auto.Url.Length;
                    links.Add((autoStart, position, auto.IsEmail ? "mailto:" + auto.Url : auto.Url));
                    break;
                case ContainerInline container:
                    Append(container, target, links, ref position);
                    break;
            }
        }

        int Add(string value)
        {
            target.Add(new Run(value));
            return value.Length;
        }
    }
}
