using Terminal.Gui;

namespace Automaton.Cli.Shell.Navigation;

/// <summary>
/// Minimal page registry and router (spec §3.6 <c>ShellNavigator</c>). Pages
/// register by id; the shell asks the navigator which page to show. Only the
/// chat page exists today; Goals / Calendar / Inbox / Settings pages arrive in
/// Phase 3.
/// </summary>
internal sealed class ShellNavigator
{
    private readonly Dictionary<string, IShellPage> _pages = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Registers (or replaces) a page under its <see cref="IShellPage.Id"/>.</summary>
    public void Register(IShellPage page) => _pages[page.Id] = page;

    /// <summary>Returns the page registered under <paramref name="pageId"/>.</summary>
    public IShellPage Navigate(string pageId)
    {
        if (!_pages.TryGetValue(pageId, out var page))
        {
            throw new InvalidOperationException($"Unknown shell page '{pageId}'.");
        }

        return page;
    }

    /// <summary>Ids of all registered pages.</summary>
    public IReadOnlyCollection<string> PageIds => _pages.Keys;
}
