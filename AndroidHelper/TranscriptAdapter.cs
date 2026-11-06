using System;
using System.Collections.Generic;
using Android.Content;
using Android.Graphics;
using Android.Views;
using Android.Widget;
using Automaton.Core.Services;
using AndroidHelper.Presentation;

namespace AndroidHelper;

/// <summary>
/// Who said one line, and in what colour.
/// </summary>
public sealed record TranscriptEntry
{
    public string? Key { get; init; }
    public string? Group { get; init; }
    public required string Who { get; init; }
    public required string Text { get; init; }
    public required Color Accent { get; init; }

    /// <summary>The words' colour; the theme's ink unless a kind of row has its own (thinking and tools: white).</summary>
    public Color? Ink { get; init; }

    /// <summary>
    /// <see cref="Text"/> formatted once (MarkdownText), the first time the row is shown: a long
    /// reply is not re-parsed every time it scrolls past.
    /// </summary>
    internal IReadOnlyList<ChatBlock>? Formatted { get; set; }
}

/// <summary>
/// The conversation list.
///
/// A plain <c>ArrayAdapter</c> over <c>SimpleListItem1</c> cannot be used here: its row
/// layout paints dark text, which is invisible on this theme, and it has nowhere to put
/// the speaker. Each row is built by hand instead - an accent stripe, a small caps
/// speaker label, and the line itself.
/// </summary>
public sealed class TranscriptAdapter : BaseAdapter<TranscriptEntry>
{
    private readonly Context _context;
    private readonly TranscriptRows<TranscriptEntry> _entries = new(e => e.Key, e => e.Group,
        (a, b) => a.Who == b.Who && a.Text == b.Text && a.Accent.Equals(b.Accent) && Nullable.Equals(a.Ink, b.Ink));

    private sealed class RowHolder : Java.Lang.Object
    {
        public long Id;
        public TranscriptEntry? Entry;
    }

    public static long? BoundId(View? view) => (view?.Tag as RowHolder)?.Id;
    public int FindPosition(long id) => _entries.IndexOf(id);
    public override bool HasStableIds => true;
    public void ReplaceAll(IEnumerable<TranscriptEntry> entries) => _entries.ReplaceAll(entries);
    public void ReplaceGroup(string group, IEnumerable<TranscriptEntry> entries) => _entries.ReplaceGroup(group, entries);

    public TranscriptAdapter(Context context)
    {
        AutomatonDebug.LogInfo("TranscriptAdapter: Constructor entry");

        _context = context ?? throw new ArgumentNullException(nameof(context));

        AutomatonDebug.LogInfo("TranscriptAdapter: Constructor exit");
    }

    public override int Count => _entries.Count;

    public override TranscriptEntry this[int position] => _entries[position].Item;

    public override long GetItemId(int position) => _entries[position].Id;

    public void Add(TranscriptEntry entry)
    {
        if (entry == null)
        {
            AutomatonDebug.LogError("TranscriptAdapter.Add: entry is null");
            return;
        }

        _entries.Add(entry);
    }

    public void Clear()
    {
        _entries.Clear();
    }

    public override View GetView(int position, View? convertView, ViewGroup? parent)
    {
        if (position < 0 || position >= _entries.Count)
        {
            AutomatonDebug.LogError($"TranscriptAdapter.GetView: position {position} is out of range");
            return BuildRow();
        }

        var row = convertView as LinearLayout ?? BuildRow();
        Bind(row, _entries[position].Item, _entries[position].Id);
        return row;
    }

    /// <summary>
    /// The recycled row skeleton. Parsed documents stay with their immutable entry;
    /// native block views are rebuilt only when a recycled row binds different content.
    /// </summary>
    private LinearLayout BuildRow()
    {
        var pad = NeonTheme.Dip(_context, 8f);

        var row = new LinearLayout(_context)
        {
            Orientation = Orientation.Horizontal,
            LayoutParameters = new AbsListView.LayoutParams(
                ViewGroup.LayoutParams.MatchParent,
                ViewGroup.LayoutParams.WrapContent)
        };
        row.SetPadding(0, pad / 2, 0, pad / 2);
        row.Tag = new RowHolder();
        row.LongClick += (_, _) =>
        {
            if ((row.Tag as RowHolder)?.Entry is { } entry &&
                _context.GetSystemService(Context.ClipboardService) is ClipboardManager clipboard)
                clipboard.PrimaryClip = ClipData.NewPlainText(entry.Who, entry.Text);
        };

        var stripe = new View(_context)
        {
            LayoutParameters = new LinearLayout.LayoutParams(
                NeonTheme.Dip(_context, 3f),
                ViewGroup.LayoutParams.MatchParent)
        };
        row.AddView(stripe);

        var column = new LinearLayout(_context)
        {
            Orientation = Orientation.Vertical,
            LayoutParameters = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent,
                ViewGroup.LayoutParams.WrapContent)
        };
        column.SetPadding(pad + pad / 2, pad / 2, pad, pad / 2);

        var who = new TextView(_context)
        {
            TextSize = 10f,
            LetterSpacing = 0.20f
        };
        who.SetTypeface(NeonTheme.MonoBold, TypefaceStyle.Bold);
        column.AddView(who);

        var body = new LinearLayout(_context) { Orientation = Orientation.Vertical };
        column.AddView(body, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        row.AddView(column);
        return row;
    }

    private void Bind(LinearLayout row, TranscriptEntry entry, long id)
    {
        if (row.Tag is not RowHolder holder)
            row.Tag = holder = new RowHolder();
        if (holder.Id == id && ReferenceEquals(holder.Entry, entry)) return;
        holder.Id = id;
        holder.Entry = entry;
        if (row.ChildCount < 2)
        {
            AutomatonDebug.LogError("TranscriptAdapter.Bind: row is not the expected shape");
            return;
        }

        var stripe = row.GetChildAt(0);
        var column = row.GetChildAt(1) as LinearLayout;

        if (stripe == null || column == null || column.ChildCount < 2)
        {
            AutomatonDebug.LogError("TranscriptAdapter.Bind: row is missing its parts");
            return;
        }

        stripe.SetBackgroundColor(entry.Accent);
        row.Background = NeonTheme.PanelBox(_context, NeonTheme.WithAlpha(entry.Accent, 90), 8f);

        if (column.GetChildAt(0) is TextView who)
        {
            who.Text = entry.Who.ToUpperInvariant();
            who.SetTextColor(entry.Accent);
            NeonTheme.Glow(who, entry.Accent, 8f);
        }

        if (column.GetChildAt(1) is LinearLayout body)
        {
            body.RemoveAllViews();
            entry.Formatted ??= TranscriptMarkdown.Parse(entry.Text);
            body.AddView(MarkdownText.CreateView(_context, entry.Formatted, entry.Ink ?? NeonTheme.Ink));
        }
    }
}
