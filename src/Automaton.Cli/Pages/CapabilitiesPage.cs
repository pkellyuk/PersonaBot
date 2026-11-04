using Automaton.Cli.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Terminal.Gui;

namespace Automaton.Cli.Pages;

/// <summary>Local inspection only: never executes tools or connects services.</summary>
internal sealed class CapabilitiesPage() : WorkspaceListPage("capabilities", "Tools and diagnostics")
{
    private sealed record Row(string Title, string Details);
    private Func<AppConfig>? _configuration;
    private IToolRegistry? _registry;
    private Func<IReadOnlyList<CliMcpStatus>>? _mcp;
    private Func<bool>? _readOnly;
    private string _mode = "chat";
    internal void Configure(Func<AppConfig> configuration, IToolRegistry registry, Func<IReadOnlyList<CliMcpStatus>>? mcp = null, Func<bool>? readOnly = null)
    { _configuration = configuration; _registry = registry; _mcp = mcp; _readOnly = readOnly; Refresh(); }

    protected override async Task<List<PageListItem>> BuildItemsAsync(CancellationToken refreshToken)
    {
        if (_configuration == null || _registry == null) return [new("Tool registration is still initializing. Use Refresh when startup finishes.")];
        var mode = _mode; var config = CliConfigurationEdit.Clone(_configuration());
        var review = mode == "chat" && _readOnly?.Invoke() == true;
        var ids = (await _registry.GetToolIdsAsync()).ToHashSet(StringComparer.Ordinal);
        var model = CliDiagnosticsCommand.CheckModel(config); var browser = CliDiagnosticsCommand.CheckBrowser(); var shell = CliDiagnosticsCommand.CheckShell();
        var rows = new[] { model, browser, shell }.Select(check => Item(check.Id + " [" + check.State + "]", check.Detail, "check:" + check.Id)).ToList();
        if (review) rows.Add(Item("Local chat tools [read-only]", "Only local read, glob and question are permitted for foreground model turns. Explicit human controls, application persistence and independent hosted/background jobs keep their own policies.", "check:read-only"));
        foreach (var tool in CliDiagnosticsCommand.Describe(config, mode, browser.State == "configured", shell.State == "configured"))
        {
            var state = !ids.Contains(tool.Id) && tool.State != "unavailable" ? "not-registered" : tool.State;
            var reason = state == "not-registered" ? "Not in this host's current registry. Refresh after startup or inspect the failed capability." : tool.Reason;
            if (review && !CliReadOnlyPolicy.Allows(tool.Id)) { state = "read-only-blocked"; reason = "Read-only local review permits only local read, glob and question, regardless of FULL or other tool grants."; }
            rows.Add(Item(tool.Id + " [" + state + "]", reason + "\n\nMode: " + mode +
                (tool.RequiresAllowTool ? "\nBatch execution still requires --allow-tool " + tool.Id + "." : "") +
                "\nThe executing chat/run rechecks context and permissions. This page does not test authentication, connectivity or tool execution.", "tool:" + tool.Id));
        }
        var builtin = CliToolCatalog.Builtins.Select(tool => tool.Id).ToHashSet(StringComparer.Ordinal);
        var additional = ids.Where(id => !builtin.Contains(id)).Order(StringComparer.Ordinal).ToArray();
        foreach (var id in additional.Take(100)) rows.Add(Item(SearchPage.Clean(id, 128) + (review ? " [read-only-blocked]" : " [host-registered]"),
            (review ? "This additional tool is not available to read-only local review turns.\n" : "") + "Additional tool registered in this interactive host. Runtime availability and permissions still apply.\n" +
            "A separate batch process must explicitly reconnect its MCP server with --mcp NAME and allow the exact tool id. Connections are not shared between processes.", "extra:" + id));
        if (additional.Length > 100) rows.Add(new($"{additional.Length - 100} additional registered tools omitted. Inspect Local MCP servers for their source."));
        var statuses = _mcp?.Invoke() ?? [];
        foreach (var status in statuses.Take(32)) rows.Add(Item("MCP " + SearchPage.Clean(status.Name, 64) + " [" + SearchPage.Clean(status.State, 32) + "]",
            $"{status.Tools.Count} advertised tools in this host. Use Local MCP servers for explicit connection/test controls.\nNo process, endpoint or credential values are displayed here.", "mcp:" + status.Name));
        if (statuses.Count > 32) rows.Add(new($"{statuses.Count - 32} MCP statuses omitted. Inspect Local MCP servers for the full connection list."));
        return rows;
    }
    private static PageListItem Item(string title, string details, string key) => new(title, new Row(title, details), key);
    protected override string BuildFooter() => "LOCAL · " + _mode + " capabilities · Enter details · Actions changes mode. Refresh reads current state.";
    protected override IReadOnlyList<PageAction> GetActions() => SelectedItem?.Tag is Row
        ? [new("Details", Key.Enter), new(_mode == "chat" ? "Show run capabilities" : "Show chat capabilities", _mode == "chat" ? (Key)'r' : (Key)'c')]
        : [new(_mode == "chat" ? "Show run capabilities" : "Show chat capabilities", _mode == "chat" ? (Key)'r' : (Key)'c')];
    protected override void HandleActionKey(View.KeyEventEventArgs args)
    {
        if (args.KeyEvent.Key != Key.Enter) return;
        args.Handled = true; Show(SelectedItem?.Tag as Row);
    }
    protected override void HandleMenuAction(Key key, PageListItem? selection)
    {
        if (key is (Key)'r' or (Key)'c') { _mode = key == (Key)'r' ? "run" : "chat"; Refresh(); }
        else if (key == Key.Enter) Show(selection?.Tag as Row);
    }
    private void Show(Row? row)
    {
        if (row != null) RunAction(token => { ShowDetailsOnUi("Capability details", row.Title + "\n\n" + row.Details, token); return Task.CompletedTask; });
    }
}
