using System.Globalization;
using Android.Content;
using Android.Content.Res;
using Android.Graphics;
using Android.Text;
using Android.Text.Method;
using Android.Text.Style;
using Android.Views;
using Android.Widget;
using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Renderers;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using MarkdownTableRow = Markdig.Extensions.Tables.TableRow;

namespace PersonaBot;

public sealed partial class MainActivity
{
    private static readonly MarkdownPipeline ChatMarkdown = new MarkdownPipelineBuilder()
        .DisableHtml().UsePipeTables().UseAutoLinks().UseSoftlineBreakAsHardlineBreak()
        .UseEmphasisExtras(Markdig.Extensions.EmphasisExtras.EmphasisExtraOptions.Strikethrough).Build();

    private View MessageHeader(CompanionMessage message, string sender)
    {
        var header = new LinearLayout(this);
        header.SetGravity(GravityFlags.CenterVertical);
        // Leave space for the floating transcript arrows on the right.
        header.SetPadding(0, 0, Dp(42), 0);
        var author = Label($"{sender} · {message.Time.ToLocalTime():HH:mm}", 12,
            message.Role == "You" ? Ink : Muted, bold: true);
        author.SetSingleLine(true);
        author.Ellipsize = TextUtils.TruncateAt.End;
        header.AddView(author, new LinearLayout.LayoutParams(0, -2, 1));
        header.AddView(CopyButton(message.Text, Loc.Text("Copy message"), Loc.Text("Message copied")), new LinearLayout.LayoutParams(Dp(44), Dp(38)));
        return header;
    }

    private ImageButton CopyButton(string text, string label, string confirmation)
    {
        var copy = new ImageButton(this)
        {
            ContentDescription = label,
            TooltipText = label,
            Enabled = !string.IsNullOrEmpty(text),
            ImageTintList = ColorStateList.ValueOf(Muted)
        };
        using var ripple = new global::Android.Util.TypedValue();
        if (Theme?.ResolveAttribute(global::Android.Resource.Attribute.SelectableItemBackgroundBorderless, ripple, true) == true)
            copy.SetBackgroundResource(ripple.ResourceId);
        copy.SetImageResource(AndroidCompanion.Resource.Drawable.ic_copy_message);
        copy.SetPadding(Dp(10), Dp(7), Dp(10), Dp(7));
        copy.Click += (_, _) =>
        {
            if (GetSystemService(ClipboardService) is not global::Android.Content.ClipboardManager clipboard) return;
            using var clip = ClipData.NewPlainText("PersonaBot", text);
            clipboard.PrimaryClip = clip;
            if (!OperatingSystem.IsAndroidVersionAtLeast(33))
                Toast.MakeText(this, confirmation, ToastLength.Short)?.Show();
        };
        return copy;
    }

    private View RenderChatText(CompanionMessage message)
    {
        if (message.Role is "Thinking" or "Tool" or "Result")
            return Label(message.Text, 15, selectable: true);

        var document = Markdown.Parse(message.Text, ChatMarkdown);
        // Only load images stored with the chat, through its authenticated PC connection.
        foreach (var image in document.Descendants<LinkInline>().Where(link => link.IsImage))
        {
            image.IsImage = false;
            image.Url = "";
            image.GetDynamicUrl = null;
        }
        return RenderMarkdownBlocks(document);
    }

    private LinearLayout RenderMarkdownBlocks(ContainerBlock blocks)
    {
        var column = Column();
        foreach (var block in blocks)
        {
            var margin = column.ChildCount == 0 ? 0 : block is HeadingBlock ? 13 : 8;
            AddSpaced(column, RenderMarkdownBlock(block), margin);
        }
        return column;
    }

    private View RenderMarkdownBlock(Block block)
    {
        switch (block)
        {
            case HeadingBlock heading:
                var title = RenderMarkdownText(heading, heading.Level switch { 1 => 22, 2 => 19, _ => 17 }, bold: true);
                if (OperatingSystem.IsAndroidVersionAtLeast(28)) title.AccessibilityHeading = true;
                return title;
            case Table table:
                return RenderMarkdownTable(table);
            case CodeBlock code:
                var source = code.Lines.ToString();
                var text = Label(source, 13, selectable: true);
                text.Typeface = Typeface.Monospace;
                text.SetHorizontallyScrolling(true);
                text.SetPadding(Dp(10), 0, Dp(10), Dp(8));
                var codePanel = Column();
                codePanel.Background = Shape(Canvas, Line);
                codePanel.AddView(CopyButton(source, Loc.Text("Copy code"), Loc.Text("Code copied")), new LinearLayout.LayoutParams(Dp(44), Dp(38))
                { Gravity = GravityFlags.End, RightMargin = Dp(42) });
                codePanel.AddView(ScrollMarkdownBlock(text));
                return codePanel;
            case ListBlock list:
                var items = Column();
                var number = int.TryParse(list.OrderedStart, out var start) ? start : 1;
                foreach (var item in list.OfType<ListItemBlock>())
                {
                    var line = new LinearLayout(this);
                    var marker = Label(list.IsOrdered ? $"{number++}." : "•", 15, Muted);
                    line.AddView(marker, new LinearLayout.LayoutParams(-2, -2) { LeftMargin = Dp(4), RightMargin = Dp(9) });
                    line.AddView(RenderMarkdownBlocks(item), new LinearLayout.LayoutParams(0, -2, 1));
                    AddSpaced(items, line, items.ChildCount == 0 ? 0 : 4);
                }
                return items;
            case QuoteBlock quote:
                var quoted = RenderMarkdownBlocks(quote);
                quoted.Background = Shape(Raised, Line);
                quoted.SetPadding(Dp(10), Dp(5), Dp(9), Dp(5));
                return quoted;
            case ThematicBreakBlock:
                var rule = new View(this);
                rule.SetMinimumHeight(Dp(1));
                rule.SetBackgroundColor(Line);
                return rule;
            case LeafBlock leaf:
                return RenderMarkdownText(leaf);
            case ContainerBlock container:
                return RenderMarkdownBlocks(container);
            default:
                return new View(this);
        }
    }

    private HorizontalScrollView RenderMarkdownTable(Table table)
    {
        var grid = new TableLayout(this);
        grid.SetBackgroundColor(Line);
        grid.SetPadding(Dp(1), Dp(1), Dp(1), 0);
        var rowIndex = 0;
        foreach (var source in table.OfType<MarkdownTableRow>())
        {
            var row = new global::Android.Widget.TableRow(this);
            var rowColor = source.IsHeader ? Raised : rowIndex % 2 == 0 ? Surface : Canvas;
            var column = 0;
            foreach (var cell in source.OfType<TableCell>())
            {
                var alignment = column < table.ColumnDefinitions.Count ? table.ColumnDefinitions[column].Alignment switch
                {
                    TableColumnAlign.Right => GravityFlags.Right,
                    TableColumnAlign.Center => GravityFlags.CenterHorizontal,
                    _ => GravityFlags.Left
                } : GravityFlags.Left;
                var body = Column();
                body.SetBackgroundColor(rowColor);
                body.SetPadding(Dp(8), Dp(5), Dp(8), Dp(5));
                body.SetMinimumWidth(Dp(42));
                foreach (var leaf in cell.OfType<LeafBlock>())
                {
                    var text = RenderMarkdownText(leaf, 14, source.IsHeader);
                    text.SetMaxWidth(Dp(200));
                    text.Gravity = alignment;
                    body.AddView(text, new LinearLayout.LayoutParams(-1, -2));
                }
                row.AddView(body, new global::Android.Widget.TableRow.LayoutParams(-2, -1)
                { LeftMargin = column++ == 0 ? 0 : Dp(1) });
            }
            grid.AddView(row, new TableLayout.LayoutParams(-1, -2) { BottomMargin = Dp(1) });
            rowIndex++;
        }
        return ScrollMarkdownBlock(grid, fillViewport: false);
    }

    private HorizontalScrollView ScrollMarkdownBlock(View block, bool fillViewport = true)
    {
        var scroll = new MarkdownBlockScroll(this) { HorizontalScrollBarEnabled = true, FillViewport = fillViewport };
        scroll.AddView(block, new FrameLayout.LayoutParams(-2, -2));
        return scroll;
    }

    private sealed class MarkdownBlockScroll(global::Android.Content.Context context) : HorizontalScrollView(context) { }

    private TextView RenderMarkdownText(LeafBlock leaf, float size = 15, bool bold = false)
    {
        if (leaf.Inline == null) return Label(leaf.Lines.ToString(), size, bold: bold, selectable: true);
        var view = Label("", size, bold: bold, selectable: true);
        using var writer = new StringWriter(CultureInfo.InvariantCulture);
        var renderer = new HtmlRenderer(writer);
        ChatMarkdown.Setup(renderer);
        renderer.WriteLeafInline(leaf);
        using var formatted = Html.FromHtml(writer.ToString(), FromHtmlOptions.ModeCompact);
        using var spans = new SpannableString(formatted);
        using var urlSpanClass = Java.Lang.Class.FromType(typeof(URLSpan));
        var hasLinks = false;
        foreach (var span in (spans.GetSpans(0, spans.Length(), urlSpanClass) ?? []).OfType<URLSpan>())
        {
            if (Uri.TryCreate(span.URL, UriKind.Absolute, out var url) && url.Scheme is "https" or "http")
                hasLinks = true;
            else spans.RemoveSpan(span);
        }
        view.SetText(spans, TextView.BufferType.Spannable);
        view.SetLinkTextColor(Accent);
        if (hasLinks) view.MovementMethod = LinkMovementMethod.Instance;
        return view;
    }

    private void AddChatImage(LinearLayout card, ICompanionClient client, CompanionChatKey chat, int position,
        DateTimeOffset time, Dictionary<(int, DateTimeOffset), Bitmap> images, CancellationToken token)
    {
        var key = (position, time);
        void ShowImage(Bitmap bitmap, Button? button = null)
        {
            if (button != null) card.RemoveView(button);
            var image = new ImageView(this) { ContentDescription = Loc.Text("Chat image") };
            image.SetAdjustViewBounds(true);
            image.SetScaleType(ImageView.ScaleType.FitCenter);
            image.SetImageBitmap(bitmap);
            card.AddView(image, new LinearLayout.LayoutParams(-1, -2) { TopMargin = Dp(6) });
        }
        if (images.TryGetValue(key, out var cached)) { ShowImage(cached); return; }

        var load = ActionButton(Loc.Text("Show image"));
        AddSpaced(card, load);
        load.Click += async (_, _) =>
        {
            load.Enabled = false;
            load.Text = Loc.Text("Loading image…");
            try
            {
                var reply = await client.RequestAsync(new("message-image", chat, ImagePosition: position, MessageTime: time), token);
                if (token.IsCancellationRequested) return;
                if (reply.MessageImage is not { Length: > 0 and <= CompanionMessage.MaxImageBytes } bytes)
                {
                    load.Text = reply.Error ?? Loc.Text("Image unavailable");
                    return;
                }
                var bitmap = await Task.Run(() => DecodeChatImage(bytes), token);
                if (token.IsCancellationRequested) { bitmap?.Dispose(); return; }
                if (bitmap == null) { load.Text = Loc.Text("Image unavailable"); return; }
                if (images.Count >= 6) images.Remove(images.Keys.First());
                images[key] = bitmap;
                ShowImage(bitmap, load);
            }
            catch (Exception ex) when (IsConnectionFailure(ex) || ex is Java.Lang.IllegalArgumentException)
            {
                if (!token.IsCancellationRequested) load.Text = Loc.Text("Retry image");
            }
            finally
            {
                if (!token.IsCancellationRequested) load.Enabled = true;
            }
        };
    }

    private static Bitmap? DecodeChatImage(byte[] bytes)
    {
        using var options = new BitmapFactory.Options { InJustDecodeBounds = true };
        BitmapFactory.DecodeByteArray(bytes, 0, bytes.Length, options);
        if (options.OutWidth < 1 || options.OutHeight < 1) return null;
        var sample = 1;
        while (Math.Max(options.OutWidth, options.OutHeight) / sample > 1440) sample *= 2;
        options.InJustDecodeBounds = false;
        options.InSampleSize = sample;
        return BitmapFactory.DecodeByteArray(bytes, 0, bytes.Length, options);
    }
}
