using Automaton.Cli.Services;
using Terminal.Gui;

namespace Automaton.Cli.Pages;

internal sealed class ChangeReviewPage() : WorkspaceListPage("review", "Review changes")
{
    private Func<bool, CancellationToken, Task<CliReviewResult>>? _load;
    private bool _workingTree;
    internal void Configure(Func<bool, CancellationToken, Task<CliReviewResult>> load) { _load = load; }
    private sealed record Detail(string Title, string Text);
    protected override async Task<List<PageListItem>> BuildItemsAsync(CancellationToken refreshToken)
    {
        if (_load == null) return [new("Change review is initializing.")];
        CliReviewResult result;
        try { result = await _load(_workingTree, refreshToken); }
        catch (OperationCanceledException) when (refreshToken.IsCancellationRequested) { throw; }
        catch (Exception ex) { result = new("", "Change review unavailable", [], ex.Message, false); }
        var rows = new List<PageListItem> { new(result.Scope + (result.Complete ? "" : " [incomplete]"), new Detail(result.Scope, result.Root + "\n\n" + result.Notice), "scope") };
        foreach (var file in result.Files)
        {
            var title = $"{file.Status}: {SearchPage.Clean(file.Path, 256)}";
            rows.Add(new(title, new Detail(title, file.Origin + "\n\n" + file.Details), "file:" + file.Path));
        }
        if (result.Files.Count == 0) rows.Add(new(result.Complete ? "No changes in this view." : "No verified diff available. Enter on the scope row for details."));
        return rows;
    }
    protected override string BuildFooter() => (_workingTree ? "HEAD" : "LATEST LOCAL TURN") + " · Enter diff/details · Actions changes view · read-only";
    protected override IReadOnlyList<PageAction> GetActions() => SelectedItem?.Tag is Detail
        ? [new("View diff / details", Key.Enter), new(_workingTree ? "Show latest local turn" : "Show working tree against HEAD", (Key)'v')]
        : [new(_workingTree ? "Show latest local turn" : "Show working tree against HEAD", (Key)'v')];
    protected override void HandleActionKey(View.KeyEventEventArgs args)
    {
        if (args.KeyEvent.Key != Key.Enter) return;
        args.Handled = true; Show(SelectedItem?.Tag as Detail);
    }
    protected override void HandleMenuAction(Key key, PageListItem? selection)
    {
        if (key == (Key)'v') { _workingTree = !_workingTree; Refresh(); }
        else if (key == Key.Enter) Show(selection?.Tag as Detail);
    }
    private void Show(Detail? detail)
    {
        if (detail == null) return;
        // Preserve newlines/tabs, neutralize terminal controls in filenames and file contents.
        var text = string.Concat(detail.Text.Select(c => char.IsControl(c) && c is not ('\n' or '\t') ? ' ' : c));
        RunAction(token => { ShowDetailsOnUi("Change review", text, token); return Task.CompletedTask; });
    }
}
