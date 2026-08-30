using Terminal.Gui;

namespace Automaton.Cli.Shell;

/// <summary>
/// The shell's content region: hosts exactly one <see cref="IShellPage"/> at a
/// time and fills it to the available bounds. Replaces the old ad-hoc
/// <c>_contentArea</c> view of the monolith.
/// </summary>
internal sealed class ContentHost : View
{
    private IShellPage? _current;

    /// <summary>The page currently hosted, or null before the first <see cref="Show"/>.</summary>
    public IShellPage? Current => _current;

    /// <summary>Replaces the hosted page with <paramref name="page"/> (idempotent for the same page).</summary>
    public void Show(IShellPage page)
    {
        if (ReferenceEquals(_current, page))
        {
            page.FocusContent();
            return;
        }

        if (_current != null)
        {
            Remove(_current.Root);
            _current.OnNavigatedFrom();
        }

        _current = page;
        page.Root.X = 0;
        page.Root.Y = 0;
        page.Root.Width = Dim.Fill();
        page.Root.Height = Dim.Fill();
        Add(page.Root);
        page.OnNavigatedTo();
        page.FocusContent();
        SetNeedsDisplay();
    }
}
