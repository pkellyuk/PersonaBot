using Android.Content;
using Android.Graphics;
using Android.Text;
using Android.Text.Style;
using Android.Views;
using Android.Widget;
using AndroidHelper.Presentation;
using TableColumnAlign = Markdig.Extensions.Tables.TableColumnAlign;
using ClipboardManager = Android.Content.ClipboardManager;

namespace AndroidHelper;

/// <summary>Native formatted blocks. Tables and code scroll inside their message; prose wraps.</summary>
public static class MarkdownText
{
    private static readonly Color CodeBand = Color.ParseColor("#141024");

    public static View CreateView(Context context, IReadOnlyList<ChatBlock> blocks, Color ink)
    {
        var column = Column(context);
        foreach (var block in blocks)
        {
            var view = Render(context, block, ink);
            var layout = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
            layout.BottomMargin = NeonTheme.Dip(context, 8);
            column.AddView(view, layout);
        }
        return column;
    }

    private static LinearLayout Column(Context context) => new(context) { Orientation = Orientation.Vertical };

    private static View Render(Context context, ChatBlock block, Color ink)
    {
        switch (block)
        {
            case Paragraph paragraph:
                var text = Text(context, paragraph.Runs, ink);
                if (paragraph.Heading > 0)
                {
                    text.TextSize = 15f * (paragraph.Heading switch { 1 => 1.5f, 2 => 1.3f, _ => 1.1f });
                    text.SetTypeface(Typeface.Default, TypefaceStyle.Bold);
                }
                return text;
            case Code code:
                var codePanel = Column(context);
                codePanel.SetBackgroundColor(CodeBand);
                var bar = new LinearLayout(context) { Orientation = Orientation.Horizontal };
                var language = new TextView(context) { Text = string.IsNullOrWhiteSpace(code.Language) ? "Code" : code.Language, TextSize = 11 };
                language.SetTextColor(NeonTheme.Dim);
                bar.AddView(language, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1));
                var copy = new Button(context) { Text = "Copy", TextSize = 11 };
                copy.Click += (_, _) =>
                {
                    if (context.GetSystemService(Context.ClipboardService) is ClipboardManager clipboard)
                        clipboard.PrimaryClip = ClipData.NewPlainText("Code", code.Text);
                };
                bar.AddView(copy);
                codePanel.AddView(bar);
                var codeText = Text(context, [new(code.Text)], ink);
                codeText.SetTypeface(Typeface.Monospace, TypefaceStyle.Normal);
                codeText.TextSize = 13;
                codeText.SetHorizontallyScrolling(true);
                codeText.SetPadding(NeonTheme.Dip(context, 8), NeonTheme.Dip(context, 6), NeonTheme.Dip(context, 8), NeonTheme.Dip(context, 6));
                var codeScroll = new HorizontalScrollView(context) { FillViewport = false };
                codeScroll.AddView(codeText, new ViewGroup.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
                codePanel.AddView(codeScroll);
                return codePanel;
            case ChatTable table:
                var tableLayout = new TableLayout(context) { StretchAllColumns = false };
                for (var row = 0; row < table.Rows.Count; row++)
                {
                    var tr = new TableRow(context);
                    if (row == 0 && table.HasHeader) tr.SetBackgroundColor(NeonTheme.PanelHigh);
                    for (var col = 0; col < table.Rows[row].Count; col++)
                    {
                        var cell = Text(context, table.Rows[row][col], ink);
                        cell.SetMinWidth(NeonTheme.Dip(context, 96));
                        cell.SetMaxWidth(NeonTheme.Dip(context, 240));
                        cell.SetPadding(NeonTheme.Dip(context, 10), NeonTheme.Dip(context, 6), NeonTheme.Dip(context, 10), NeonTheme.Dip(context, 6));
                        if (row == 0 && table.HasHeader) cell.SetTypeface(Typeface.Default, TypefaceStyle.Bold);
                        cell.Gravity = col < table.Alignments.Count ? table.Alignments[col] switch
                        {
                            TableColumnAlign.Right => GravityFlags.Right,
                            TableColumnAlign.Center => GravityFlags.CenterHorizontal,
                            _ => GravityFlags.Left
                        } : GravityFlags.Left;
                        tr.AddView(cell);
                    }
                    tableLayout.AddView(tr);
                    var divider = new View(context); divider.SetBackgroundColor(NeonTheme.Dim);
                    tableLayout.AddView(divider, new TableLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, NeonTheme.Dip(context, 1)));
                }
                var tableScroll = new HorizontalScrollView(context) { FillViewport = false };
                tableScroll.AddView(tableLayout, new ViewGroup.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
                return tableScroll;
            case ChatList list:
                var items = Column(context);
                for (var i = 0; i < list.Items.Count; i++)
                {
                    var row = new LinearLayout(context) { Orientation = Orientation.Horizontal };
                    var marker = Text(context, [new(list.Ordered ? $"{list.Start + i}." : "•")], ink);
                    marker.SetPadding(0, 0, NeonTheme.Dip(context, 10), 0);
                    row.AddView(marker);
                    row.AddView(CreateView(context, list.Items[i], ink), new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1));
                    items.AddView(row);
                }
                return items;
            case Quote quote:
                var quoted = new LinearLayout(context) { Orientation = Orientation.Horizontal };
                var stripe = new View(context); stripe.SetBackgroundColor(NeonTheme.Violet);
                quoted.AddView(stripe, new LinearLayout.LayoutParams(NeonTheme.Dip(context, 3), ViewGroup.LayoutParams.MatchParent));
                var body = CreateView(context, quote.Blocks, ink);
                body.SetPadding(NeonTheme.Dip(context, 12), 0, 0, 0);
                quoted.AddView(body, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1));
                return quoted;
            default:
                var rule = new View(context); rule.SetBackgroundColor(NeonTheme.Dim);
                rule.SetMinimumHeight(NeonTheme.Dip(context, 1));
                return rule;
        }
    }

    private static TextView Text(Context context, IReadOnlyList<TextRun> runs, Color ink)
    {
        var output = new SpannableStringBuilder();
        foreach (var run in runs)
        {
            var start = output.Length();
            output.Append(run.Text);
            var end = output.Length();
            if (start == end) continue;
            var bold = run.Style.HasFlag(TextStyle.Bold);
            var italic = run.Style.HasFlag(TextStyle.Italic);
            if (bold || italic) output.SetSpan(new StyleSpan(bold && italic ? TypefaceStyle.BoldItalic : bold ? TypefaceStyle.Bold : TypefaceStyle.Italic), start, end, SpanTypes.ExclusiveExclusive);
            if (run.Style.HasFlag(TextStyle.Code))
            {
                output.SetSpan(new TypefaceSpan("monospace"), start, end, SpanTypes.ExclusiveExclusive);
                output.SetSpan(new BackgroundColorSpan(CodeBand), start, end, SpanTypes.ExclusiveExclusive);
            }
            if (run.Style.HasFlag(TextStyle.Strike)) output.SetSpan(new StrikethroughSpan(), start, end, SpanTypes.ExclusiveExclusive);
            if (run.Style.HasFlag(TextStyle.Link)) output.SetSpan(new UnderlineSpan(), start, end, SpanTypes.ExclusiveExclusive);
        }
        var text = new TextView(context) { TextSize = 15, TextFormatted = output };
        text.SetTypeface(Typeface.Default, TypefaceStyle.Normal);
        text.SetTextColor(ink);
        text.SetLineSpacing(0, 1.1f);
        text.SetTextIsSelectable(true);
        return text;
    }
}
