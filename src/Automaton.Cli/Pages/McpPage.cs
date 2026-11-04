using System.Text.Json;
using Automaton.Cli.Services;
using Automaton.Core.Interfaces;
using Terminal.Gui;

namespace Automaton.Cli.Pages;

internal sealed class McpPage() : WorkspaceListPage("mcp", "Local MCP servers")
{
    internal CliMcpConfiguration? Configuration { get; set; }
    internal CliMcpHost? Host { get; set; }
    internal IToolRegistry? Registry { get; set; }

    protected override Task<List<PageListItem>> BuildItemsAsync(CancellationToken refreshToken)
    {
        if (Configuration == null || Host == null) return Task.FromResult(new List<PageListItem>());
        var statuses = Host.Statuses().ToDictionary(item => item.Name, StringComparer.OrdinalIgnoreCase);
        return Task.FromResult(Configuration.Servers().Select(server =>
        {
            statuses.TryGetValue(server.Name, out var status);
            return new PageListItem($"{server.Name} [{server.Transport}] {(server.Enabled ? "enabled" : "disabled")} — {status?.State ?? "not-connected"}, {status?.Tools.Count ?? 0} tools",
                server.Name, server.Name.ToUpperInvariant());
        }).ToList());
    }

    protected override string BuildFooter() => "LOCAL servers · Actions manages definitions and connections.";
    protected override void HandleActionKey(View.KeyEventEventArgs args)
    {
        var key = args.KeyEvent.Key;
        if (key is not ((Key)'n' or Key.N or (Key)'v' or Key.V or Key.Enter or (Key)'e' or Key.E or (Key)'c' or Key.C or (Key)'x' or Key.X or (Key)'g' or Key.G or (Key)'f' or Key.F or (Key)'d' or Key.D)) return;
        args.Handled = true; var name = SelectedItem?.Tag as string;
        RunAction(async token =>
        {
            var configuration = Configuration ?? throw new InvalidOperationException("MCP configuration is still initializing.");
            var host = Host ?? throw new InvalidOperationException("MCP host is still initializing.");
            if (key is (Key)'n' or Key.N)
            {
                var file = await PromptOnUiAsync("MCP definition JSON path:", token); if (string.IsNullOrWhiteSpace(file)) return;
                var server = await CliMcpConfiguration.ReadFileAsync(file, token);
                if (!await ConfirmDetailsAndWaitAsync("Save MCP definition (credentials redacted)", JsonSerializer.Serialize(CliMcpConfiguration.Describe(server), new JsonSerializerOptions { WriteIndented = true }), "Save", token)) return;
                await MutateAsync(null, async () => { await host.DisconnectAsync(server.Name, token); token.ThrowIfCancellationRequested(); configuration.Set(server); }, token);
                Refresh(); SetFooter("Saved. Connect explicitly to start the server."); return;
            }
            if (name == null) throw new InvalidOperationException("Select a configured MCP server first.");
            var selected = configuration.Resolve(name);
            if (key is Key.Enter or (Key)'v' or Key.V)
            {
                ShowDetailsOnUi("Local MCP server", JsonSerializer.Serialize(new { configuration = CliMcpConfiguration.Describe(selected), runtime = host.Statuses().FirstOrDefault(item => item.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) }, new JsonSerializerOptions { WriteIndented = true }), token);
                return;
            }
            if (key is (Key)'d' or Key.D)
            {
                if (!await ConfirmDetailsAndWaitAsync("Remove MCP server", $"{name}\n\nDisconnect this server and remove its saved CLI definition?", "Remove", token)) return;
                await MutateAsync(null, async () => { await host.DisconnectAsync(name, token); token.ThrowIfCancellationRequested(); configuration.Remove(name); }, token);
            }
            else if (key is (Key)'e' or Key.E)
                await MutateAsync(null, async () => { await host.DisconnectAsync(name, token); token.ThrowIfCancellationRequested(); configuration.Enabled(name, !selected.Enabled); }, token);
            else if (key is (Key)'x' or Key.X)
                await MutateAsync(null, () => host.DisconnectAsync(name, token), token);
            else if (key is (Key)'f' or Key.F)
            {
                await MutateAsync(null, async () =>
                {
                    selected.Enabled = true;
                    await using var probe = new CliMcpHost(Registry ?? throw new InvalidOperationException("MCP tools are still initializing."), exposeTools: false);
                    var status = await probe.ConnectAsync(selected, token);
                    ShowDetailsOnUi("MCP test (temporary connection)", JsonSerializer.Serialize(status, new JsonSerializerOptions { WriteIndented = true }), token);
                }, token);
            }
            else
                await MutateAsync(null, async () =>
                {
                    if (key is (Key)'g' or Key.G) await host.DisconnectAsync(name, token);
                    await host.ConnectAsync(selected, token);
                }, token);
            Refresh();
        });
    }
}
