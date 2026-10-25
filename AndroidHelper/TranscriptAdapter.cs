using System;
using System.Collections.Generic;
using Android.Content;
using Android.Graphics;
using Android.Views;
using Android.Widget;
using Automaton.Core.Services;

namespace AndroidHelper;

/// <summary>
/// Who said one line, and in what colour.
/// </summary>
public sealed class TranscriptEntry
{
    public required string Who { get; init; }
    public required string Text { get; init; }
    public required Color Accent { get; init; }

    /// <summary>The words' colour; the theme's ink unless a kind of row has its own (thinking and tools: white).</summary>
    public Color? Ink { get; init; }

    /// <summary>
    /// <see cref="Text"/> formatted once (MarkdownText), the first time the row is shown: a long
    /// reply is not re-parsed every time it scrolls past.
    /// </summary>
    internal Java.Lang.ICharSequence? Formatted { get; set; }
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
    private readonly List<TranscriptEntry> _entries = new();

    public TranscriptAdapter(Context context)
    {
        AutomatonDebug.LogInfo("TranscriptAdapter: Constructor entry");

        _context = context ?? throw new ArgumentNullException(nameof(context));

        AutomatonDebug.LogInfo("TranscriptAdapter: Constructor exit");
    }

    public override int Count => _entries.Count;

    public override TranscriptEntry this[int position] => _entries[position];

    public override long GetItemId(int position) => position;

    public void Add(TranscriptEntry entry)
    {
        if (entry == null)
        {
            AutomatonDebug.LogError("TranscriptAdapter.Add: entry is null");
            return;
        }

        _entries.Add(entry);
    }

    /// <summary>Drops the oldest rows until no more than <paramref name="limit"/> remain.</summary>
    public void TrimTo(int limit)
    {
        if (limit <= 0)
        {
            AutomatonDebug.LogError($"TranscriptAdapter.TrimTo: limit is {limit}");
            return;
        }

        while (_entries.Count > limit)
        {
            _entries.RemoveAt(0);
        }
    }

    public void Clear()
    {
        _entries.Clear();
    }

    /// <summary>Removes the newest <paramref name="count"/> rows (a streaming reply's bubbles, redrawn whole).</summary>
    public void RemoveLast(int count)
    {
        if (count <= 0)
        {
            return;
        }

        var keep = Math.Max(0, _entries.Count - count);
        _entries.RemoveRange(keep, _entries.Count - keep);
    }

    /// <summary>Replaces the newest row - a reply still being written grows in place.</summary>
    public void ReplaceLast(TranscriptEntry entry)
    {
        if (entry == null || _entries.Count == 0)
        {
            AutomatonDebug.LogError("TranscriptAdapter.ReplaceLast: nothing to replace");
            return;
        }

        _entries[^1] = entry;
    }

    public override View GetView(int position, View? convertView, ViewGroup? parent)
    {
        if (position < 0 || position >= _entries.Count)
        {
            AutomatonDebug.LogError($"TranscriptAdapter.GetView: position {position} is out of range");
            return convertView ?? BuildRow();
        }

        var row = convertView as LinearLayout ?? BuildRow();
        Bind(row, _entries[position]);
        return row;
    }

    /// <summary>
    /// The row skeleton. Built once per recycled view and re-filled by
    /// <see cref="Bind"/>, so scrolling a long conversation allocates nothing.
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

        // Prose in the ordinary face: monospace is kept for code (MarkdownText), where it means something.
        var body = new TextView(_context)
        {
            TextSize = 15f
        };
        body.SetTypeface(Typeface.Default, TypefaceStyle.Normal);
        body.SetLineSpacing(0f, 1.1f);
        body.SetTextColor(NeonTheme.Ink);
        body.SetPadding(0, NeonTheme.Dip(_context, 2f), 0, 0);
        column.AddView(body);

        row.AddView(column);
        return row;
    }

    private void Bind(LinearLayout row, TranscriptEntry entry)
    {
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

        if (column.GetChildAt(1) is TextView body)
        {
            entry.Formatted ??= MarkdownText.Format(entry.Text);
            body.TextFormatted = entry.Formatted;
            body.SetTextColor(entry.Ink ?? NeonTheme.Ink);
        }
    }
}
