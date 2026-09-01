using Automaton.Cli.Pages;
using Terminal.Gui;

namespace Automaton.Cli.Widgets;

/// <summary>A fixed content-pane code preview without draggable/window chrome.</summary>
internal sealed class CodePreviewPane : View
{
    private readonly Label _heading;

    public CodePreviewPane()
    {
        ColorScheme = Colors.Base;

        _heading = new Label("Code")
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = 1,
            ColorScheme = Colors.Menu
        };

        Content = new TextView
        {
            X = 0,
            Y = 1,
            Width = Dim.Fill(),
            Height = Dim.Fill(),
            ReadOnly = true,
            WordWrap = false,
            ColorScheme = ChatPage.TextAreaScheme,
            WantMousePositionReports = true,
            WantContinuousButtonPressed = true
        };

        Add(_heading, Content);
    }

    public TextView Content { get; }

    public void SetContent(string? language, string text)
    {
        _heading.Text = string.IsNullOrWhiteSpace(language) ? "Code" : $"Code ({language})";
        Content.Text = text;
        Content.MoveHome();
    }
}
