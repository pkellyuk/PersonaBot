using Automaton.Core.Models;
using Automaton.Core.Services;
using Terminal.Gui;

namespace Automaton.Cli.Pages;

/// <summary>
/// Provider/model overview. Selecting a row changes the active provider through the
/// same application callback used by the chat model picker; provider editing remains
/// in the existing in-page Provider form.
/// </summary>
internal sealed class ModelsPage : ListPageBase
{
    internal sealed record PeerChoice(string Id, string Label, bool Active);
    private sealed record ModelRow(string ProviderKey, string ModelId, bool Enabled, bool Peer = false);
    private Func<AppConfig>? _configProvider;
    private Func<string, Task>? _selectHandler;
    private Func<IReadOnlyList<PeerChoice>?>? _peerChoices;
    internal void ConfigurePeer(Func<IReadOnlyList<PeerChoice>?> choices) { _peerChoices = choices; Refresh(); }

    public ModelsPage()
        : base("models", "Models")
    {
    }

    public event Action? ConfigureRequested;

    public void Configure(Func<AppConfig> configProvider, Func<string, Task> selectHandler)
    {
        _configProvider = configProvider;
        _selectHandler = selectHandler;
        Refresh();
    }

    protected override Task<List<PageListItem>> BuildItemsAsync(CancellationToken refreshToken)
    {
        var peerChoices = _peerChoices?.Invoke();
        if (peerChoices != null)
            return Task.FromResult(peerChoices.Count == 0
                ? new List<PageListItem> { new("No peer models advertised. Open a saved peer chat or update its owner.") }
                : peerChoices.Select(choice => new PageListItem($"[{(choice.Active ? "*" : " ")}] [peer] {choice.Label}",
                    new ModelRow(choice.Id, choice.Label, true, Peer: true))).ToList());
        var config = _configProvider?.Invoke();
        if (config == null)
        {
            return Task.FromResult<List<PageListItem>>([new PageListItem("Model configuration not attached yet.")]);
        }

        var activeProvider = config.Llm.Provider;
        var rows = config.Providers
            .OrderBy(provider => provider.Key, StringComparer.OrdinalIgnoreCase)
            .Select(provider =>
            {
                var model = string.Equals(provider.Key, activeProvider, StringComparison.OrdinalIgnoreCase)
                    ? config.Llm.Model : ConversationModelResolver.ResolveProviderModelId(config, provider.Key, provider.Value);
                var active = string.Equals(provider.Key, activeProvider, StringComparison.OrdinalIgnoreCase) ? "*" : " ";
                var enabled = provider.Value.Enabled ? "on " : "off";
                return new PageListItem(
                    $"[{active}] [{enabled}] {provider.Key} — {model}",
                    new ModelRow(provider.Key, model, provider.Value.Enabled));
            })
            .ToList();

        return Task.FromResult(rows.Count == 0
            ? new List<PageListItem> { new("No providers configured. Use Actions > Configure providers.") }
            : rows);
    }

    protected override string BuildFooter()
    {
        var hint = _peerChoices?.Invoke() != null
            ? "Peer models · Actions selects models or configures LOCAL providers."
            : "Actions selects models or configures providers.";
        return SelectedItem?.Tag is ModelRow row
            ? row.Peer ? $"{hint}   — {row.ModelId}" : $"{hint}   — {row.ProviderKey}: {row.ModelId}"
            : hint;
    }

    protected override void HandleActionKey(View.KeyEventEventArgs args)
    {
        if (args.KeyEvent.Key is Key.Enter or (Key)'s' or Key.S)
        {
            args.Handled = true;
            _ = SelectAsync();
        }
        else if (args.KeyEvent.Key is (Key)'c' or Key.C)
        {
            args.Handled = true;
            ConfigureRequested?.Invoke();
        }
    }

    private async Task SelectAsync()
    {
        if (SelectedItem?.Tag is not ModelRow row || _selectHandler == null)
        {
            SetFooter("Select a configured provider first.");
            return;
        }

        try
        {
            if (!row.Enabled) throw new InvalidOperationException("Enable this provider in Providers before selecting it.");
            await _selectHandler(row.ProviderKey);
            SetFooter(row.Peer ? $"Peer settings updated: {row.ModelId}" : $"Active model: {row.ProviderKey} — {row.ModelId}");
            Refresh();
        }
        catch (Exception ex)
        {
            SetFooter($"Model switch failed: {ex.Message}");
        }
    }
}
