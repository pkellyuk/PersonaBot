using Terminal.Gui;

namespace Automaton.Cli.Widgets;

/// <summary>A compact, conditional queue surface without a window-style frame.</summary>
internal sealed class QueueStrip : View
{
    private readonly Label _heading;

    public QueueStrip()
    {
        ColorScheme = Colors.Base;
        CanFocus = false;

        _heading = new Label("Queue")
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = 1,
            ColorScheme = Colors.Menu
        };

        Items = new View
        {
            X = 0,
            Y = 1,
            Width = Dim.Fill(),
            Height = Dim.Fill(),
            ColorScheme = Colors.Base,
            CanFocus = false
        };

        Add(_heading, Items);
    }

    public View Items { get; }

    public void SetCount(int count)
    {
        _heading.Text = count == 0 ? "Queue" : $"Queue ({count})";
    }
}
