using System.Text.RegularExpressions;
using Android.Graphics;
using Android.Text;
using Android.Text.Method;
using Android.Text.Style;
using Android.Views;
using Android.Widget;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace PersonaBot;

public sealed partial class MainActivity
{
    private static readonly MarkdownPipeline ChatMarkdown = new MarkdownPipelineBuilder()
        .DisableHtml().UsePipeTables()
        .UseEmphasisExtras(Markdig.Extensions.EmphasisExtras.EmphasisExtraOptions.Strikethrough).Build();

    private TextView RenderChatText(CompanionMessage message)
    {
        if (message.Role is "Thinking" or "Tool" or "Result")
            return Label(message.Text, 15, selectable: true);

        var view = Label("", 15, selectable: true);
        var document = Markdown.Parse(message.Text, ChatMarkdown);
        // Only load images stored with the chat, through its authenticated PC connection.
        foreach (var image in document.Descendants<LinkInline>().Where(link => link.IsImage))
        {
            image.IsImage = false;
            image.Url = "";
            image.GetDynamicUrl = null;
        }
        var html = Markdown.ToHtml(document, ChatMarkdown);
        // Android's text parser has no preformatted block or table layout.
        html = Regex.Replace(html, @"<pre><code(?: [^>]*)?>(.*?)</code></pre>", block =>
            "<blockquote><tt>" + block.Groups[1].Value.TrimEnd('\n').Replace(" ", "&#160;").Replace("\n", "<br>") +
            "</tt></blockquote>", RegexOptions.Singleline);
        html = Regex.Replace(html, @"</t[dh]>\s*<t[dh](?: [^>]*)?>", " &nbsp;│&nbsp; ");
        html = html.Replace("</tr>", "<br>", StringComparison.Ordinal);
        using var formatted = Html.FromHtml(html.TrimEnd(), FromHtmlOptions.ModeCompact);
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

    private void AddChatImage(LinearLayout card, CompanionClient client, CompanionChatKey chat, int position,
        DateTimeOffset time, Dictionary<(int, DateTimeOffset), Bitmap> images, CancellationToken token)
    {
        var key = (position, time);
        void ShowImage(Bitmap bitmap, Button? button = null)
        {
            if (button != null) card.RemoveView(button);
            var image = new ImageView(this) { ContentDescription = "Chat image" };
            image.SetAdjustViewBounds(true);
            image.SetScaleType(ImageView.ScaleType.FitCenter);
            image.SetImageBitmap(bitmap);
            card.AddView(image, new LinearLayout.LayoutParams(-1, -2) { TopMargin = Dp(6) });
        }
        if (images.TryGetValue(key, out var cached)) { ShowImage(cached); return; }

        var load = ActionButton("Show image");
        AddSpaced(card, load);
        load.Click += async (_, _) =>
        {
            load.Enabled = false;
            load.Text = "Loading image…";
            try
            {
                var reply = await client.RequestAsync(new("message-image", chat, ImagePosition: position, MessageTime: time), token);
                if (token.IsCancellationRequested) return;
                if (reply.MessageImage is not { Length: > 0 and <= CompanionMessage.MaxImageBytes } bytes)
                {
                    load.Text = reply.Error ?? "Image unavailable";
                    return;
                }
                var bitmap = await Task.Run(() => DecodeChatImage(bytes), token);
                if (token.IsCancellationRequested) { bitmap?.Dispose(); return; }
                if (bitmap == null) { load.Text = "Image unavailable"; return; }
                if (images.Count >= 6) images.Remove(images.Keys.First());
                images[key] = bitmap;
                ShowImage(bitmap, load);
            }
            catch (Exception ex) when (IsConnectionFailure(ex) || ex is Java.Lang.IllegalArgumentException)
            {
                if (!token.IsCancellationRequested) load.Text = "Retry image";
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
