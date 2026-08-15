using System;
using Android.Content;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Util;
using Android.Views;
using Android.Widget;
using Automaton.Core.Services;

namespace AndroidHelper;

/// <summary>
/// The app's look, built in code.
///
/// There are no XML layouts in this project - every screen is assembled from views - so
/// the palette and the drawables that carry it live here rather than in a resource file
/// that nothing would reference. One place to change means the two screens cannot drift
/// apart.
///
/// The look is deliberately dark: the phone is used while looking at a desktop, and a
/// white panel in a dim room is the wrong thing to hold. Everything readable is a
/// saturated line on near-black, which is also the cheapest thing an OLED can show.
/// </summary>
public static class NeonTheme
{
    /// <summary>The page behind everything.</summary>
    public static readonly Color Void = Color.ParseColor("#07050F");

    /// <summary>Slightly lifted from <see cref="Void"/>: panels, fields, list rows.</summary>
    public static readonly Color Panel = Color.ParseColor("#150F2E");

    /// <summary>A panel that wants to be noticed - the composer, the selected row.</summary>
    public static readonly Color PanelHigh = Color.ParseColor("#1D1442");

    /// <summary>The primary accent. You, your words, the idle talk button.</summary>
    public static readonly Color Magenta = Color.ParseColor("#FF2D95");

    /// <summary>The secondary accent. The Director, live state, anything happening now.</summary>
    public static readonly Color Cyan = Color.ParseColor("#00E5FF");

    /// <summary>Workers and other machinery talking.</summary>
    public static readonly Color Violet = Color.ParseColor("#A855F7");

    /// <summary>Warnings that are not failures - counting down, waiting.</summary>
    public static readonly Color Amber = Color.ParseColor("#FFC94D");

    /// <summary>Connected, accepted, healthy.</summary>
    public static readonly Color Lime = Color.ParseColor("#3BFF9E");

    /// <summary>Failed, refused, disconnected.</summary>
    public static readonly Color Alarm = Color.ParseColor("#FF4D6D");

    /// <summary>Body text.</summary>
    public static readonly Color Ink = Color.ParseColor("#ECE8FF");

    /// <summary>Secondary text, hints, labels.</summary>
    public static readonly Color Dim = Color.ParseColor("#877FB4");

    /// <summary>The typeface for everything. A terminal face is the whole point.</summary>
    public static Typeface Mono => Typeface.Create("monospace", TypefaceStyle.Normal)!;

    /// <summary>The typeface for headings and buttons.</summary>
    public static Typeface MonoBold => Typeface.Create("monospace", TypefaceStyle.Bold)!;

    /// <summary>Density-independent pixels to real ones.</summary>
    public static int Dip(Context context, float dip)
    {
        if (context == null)
        {
            AutomatonDebug.LogError("NeonTheme.Dip: context is null");
            throw new ArgumentNullException(nameof(context));
        }

        var density = context.Resources?.DisplayMetrics?.Density ?? 1f;
        return (int)Math.Round(dip * density);
    }

    /// <summary>
    /// The page background: a dusk gradient rather than flat black, so the screen has a
    /// top and a bottom even when it is nearly empty.
    /// </summary>
    public static Drawable PageBackground()
    {
        return new GradientDrawable(
            GradientDrawable.Orientation.TopBottom,
            [Color.ParseColor("#1A0B33"), Color.ParseColor("#0A0619"), Void]);
    }

    /// <summary>A rounded panel with a hairline edge in the given accent.</summary>
    public static Drawable PanelBox(Context context, Color edge, float cornerDip = 10f, bool high = false)
    {
        if (context == null)
        {
            AutomatonDebug.LogError("NeonTheme.PanelBox: context is null");
            throw new ArgumentNullException(nameof(context));
        }

        var drawable = new GradientDrawable();
        drawable.SetShape(ShapeType.Rectangle);
        drawable.SetColor(high ? PanelHigh : Panel);
        drawable.SetCornerRadius(Dip(context, cornerDip));
        drawable.SetStroke(Dip(context, 1f), WithAlpha(edge, 150));
        return drawable;
    }

    /// <summary>
    /// A pill button that fills with its accent when pressed. Pressed state is drawn
    /// rather than tinted: a tint on a dark theme is close to invisible.
    /// </summary>
    public static Drawable PillButton(Context context, Color accent)
    {
        if (context == null)
        {
            AutomatonDebug.LogError("NeonTheme.PillButton: context is null");
            throw new ArgumentNullException(nameof(context));
        }

        var radius = Dip(context, 22f);
        var stroke = Dip(context, 1.5f);

        var normal = new GradientDrawable();
        normal.SetShape(ShapeType.Rectangle);
        normal.SetColor(WithAlpha(accent, 28));
        normal.SetCornerRadius(radius);
        normal.SetStroke(stroke, WithAlpha(accent, 190));

        var pressed = new GradientDrawable();
        pressed.SetShape(ShapeType.Rectangle);
        pressed.SetColor(WithAlpha(accent, 120));
        pressed.SetCornerRadius(radius);
        pressed.SetStroke(stroke, accent);

        var disabled = new GradientDrawable();
        disabled.SetShape(ShapeType.Rectangle);
        disabled.SetColor(WithAlpha(Dim, 18));
        disabled.SetCornerRadius(radius);
        disabled.SetStroke(stroke, WithAlpha(Dim, 90));

        var states = new StateListDrawable();
        states.AddState([Android.Resource.Attribute.StatePressed], pressed);
        states.AddState([-Android.Resource.Attribute.StateEnabled], disabled);
        states.AddState([], normal);
        return states;
    }

    /// <summary>Applies the house style to a pill button in one call.</summary>
    public static Button StylePill(Context context, Button button, Color accent, float textSize = 13f)
    {
        if (context == null)
        {
            AutomatonDebug.LogError("NeonTheme.StylePill: context is null");
            throw new ArgumentNullException(nameof(context));
        }

        if (button == null)
        {
            AutomatonDebug.LogError("NeonTheme.StylePill: button is null");
            throw new ArgumentNullException(nameof(button));
        }

        button.Background = PillButton(context, accent);
        button.SetTextColor(accent);
        button.SetTypeface(MonoBold, TypefaceStyle.Bold);
        button.TextSize = textSize;
        button.LetterSpacing = 0.12f;
        button.StateListAnimator = null;

        // Single line, and no minimum width: the stock Button reserves 64dp of width it
        // does not need, which on a narrow screen is what pushed CLEAR onto two lines.
        button.SetSingleLine(true);
        button.SetMinWidth(0);
        button.SetMinimumWidth(0);
        button.SetPadding(Dip(context, 10f), Dip(context, 10f), Dip(context, 10f), Dip(context, 10f));

        // Last, and not before SetSingleLine: single-line mode installs its own text
        // transformation, which silently replaces the all-caps one and leaves the labels
        // in whatever case they were written.
        button.SetAllCaps(true);
        return button;
    }

    /// <summary>A heading: wide-tracked, upper case, and lit from behind.</summary>
    public static TextView Heading(Context context, string text, Color colour, float textSize = 16f)
    {
        if (context == null)
        {
            AutomatonDebug.LogError("NeonTheme.Heading: context is null");
            throw new ArgumentNullException(nameof(context));
        }

        var view = new TextView(context)
        {
            Text = (text ?? string.Empty).ToUpperInvariant(),
            TextSize = textSize,
            LetterSpacing = 0.22f
        };
        view.SetTypeface(MonoBold, TypefaceStyle.Bold);
        view.SetTextColor(colour);
        Glow(view, colour, 12f);
        return view;
    }

    /// <summary>A small dim label above a field.</summary>
    public static TextView Label(Context context, string text)
    {
        if (context == null)
        {
            AutomatonDebug.LogError("NeonTheme.Label: context is null");
            throw new ArgumentNullException(nameof(context));
        }

        var view = new TextView(context)
        {
            Text = (text ?? string.Empty).ToUpperInvariant(),
            TextSize = 11f,
            LetterSpacing = 0.16f
        };
        view.SetTypeface(MonoBold, TypefaceStyle.Bold);
        view.SetTextColor(Dim);
        return view;
    }

    /// <summary>
    /// The soft halo that makes text read as lit rather than printed. Cheap: it is the
    /// text shadow with no offset, not a second draw pass.
    /// </summary>
    public static void Glow(TextView view, Color colour, float radiusPx)
    {
        if (view == null)
        {
            AutomatonDebug.LogError("NeonTheme.Glow: view is null");
            return;
        }

        view.SetShadowLayer(radiusPx, 0f, 0f, WithAlpha(colour, 170));
    }

    /// <summary>A dark input field with an accent edge and a matching caret.</summary>
    public static EditText StyleField(Context context, EditText field, Color accent)
    {
        if (context == null)
        {
            AutomatonDebug.LogError("NeonTheme.StyleField: context is null");
            throw new ArgumentNullException(nameof(context));
        }

        if (field == null)
        {
            AutomatonDebug.LogError("NeonTheme.StyleField: field is null");
            throw new ArgumentNullException(nameof(field));
        }

        field.Background = PanelBox(context, accent, 10f, high: true);
        field.SetTextColor(Ink);
        field.SetHintTextColor(Dim);
        field.SetTypeface(Mono, TypefaceStyle.Normal);
        field.TextSize = 15f;
        field.SetPadding(Dip(context, 12f), Dip(context, 10f), Dip(context, 12f), Dip(context, 10f));

        // The default caret is a thin dark line that vanishes on this background.
        try
        {
            var caret = new GradientDrawable();
            caret.SetShape(ShapeType.Rectangle);
            caret.SetColor(accent);
            caret.SetSize(Dip(context, 2f), 1);
            field.TextCursorDrawable = caret;
        }
        catch (Exception ex)
        {
            // TextCursorDrawable is API 29+. An older phone keeps the stock caret, which
            // is ugly but not broken, so this is not worth failing a screen over.
            AutomatonDebug.LogWarning($"NeonTheme.StyleField: caret not styled: {ex.Message}");
        }

        return field;
    }

    /// <summary>A one-pixel neon rule, used to separate bands of the screen.</summary>
    public static View Rule(Context context, Color colour)
    {
        if (context == null)
        {
            AutomatonDebug.LogError("NeonTheme.Rule: context is null");
            throw new ArgumentNullException(nameof(context));
        }

        var rule = new View(context)
        {
            LayoutParameters = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent,
                Dip(context, 1f))
        };

        var gradient = new GradientDrawable(
            GradientDrawable.Orientation.LeftRight,
            [Color.Transparent, WithAlpha(colour, 200), Color.Transparent]);
        rule.Background = gradient;
        return rule;
    }

    /// <summary>The same colour at a different opacity.</summary>
    public static Color WithAlpha(Color colour, int alpha)
    {
        var clamped = Math.Clamp(alpha, 0, 255);
        return Color.Argb(clamped, colour.R, colour.G, colour.B);
    }

    /// <summary>Blends two colours; 0 gives <paramref name="from"/>, 1 gives <paramref name="to"/>.</summary>
    public static Color Mix(Color from, Color to, float amount)
    {
        var t = Math.Clamp(amount, 0f, 1f);
        return Color.Argb(
            (int)(from.A + (to.A - from.A) * t),
            (int)(from.R + (to.R - from.R) * t),
            (int)(from.G + (to.G - from.G) * t),
            (int)(from.B + (to.B - from.B) * t));
    }
}
