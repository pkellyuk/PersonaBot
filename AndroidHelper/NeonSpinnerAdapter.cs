using System;
using System.Collections.Generic;
using Android.Content;
using Android.Graphics;
using Android.Views;
using Android.Widget;

namespace AndroidHelper;

/// <summary>
/// A spinner's rows in the app's colours.
///
/// The stock spinner rows take their colour from the framework's own layouts, which on this
/// theme come out as dark text on a dark sheet.
/// </summary>
public sealed class NeonSpinnerAdapter : ArrayAdapter<string>
{
    private readonly Context _context;

    public NeonSpinnerAdapter(Context context)
        : base(context, Android.Resource.Layout.SimpleSpinnerItem, new List<string>())
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        SetDropDownViewResource(Android.Resource.Layout.SimpleSpinnerDropDownItem);
    }

    public override View GetView(int position, View? convertView, ViewGroup parent)
    {
        var view = base.GetView(position, convertView, parent);
        Paint(view, NeonTheme.Ink, dropDown: false);
        return view;
    }

    public override View GetDropDownView(int position, View? convertView, ViewGroup? parent)
    {
        var view = base.GetDropDownView(position, convertView, parent);
        Paint(view, NeonTheme.Cyan, dropDown: true);
        return view;
    }

    private void Paint(View? view, Color colour, bool dropDown)
    {
        if (view is not TextView text)
        {
            return;
        }

        text.SetTextColor(colour);
        text.SetTypeface(NeonTheme.Mono, TypefaceStyle.Normal);
        text.TextSize = 14f;

        if (!dropDown)
        {
            return;
        }

        text.SetBackgroundColor(NeonTheme.Panel);
        text.SetPadding(
            NeonTheme.Dip(_context, 14f),
            NeonTheme.Dip(_context, 12f),
            NeonTheme.Dip(_context, 14f),
            NeonTheme.Dip(_context, 12f));
    }
}
