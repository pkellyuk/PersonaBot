using Automaton.Core.Models;
using Terminal.Gui;

namespace Automaton.Cli.Pages;

/// <summary>
/// Provider/model overview. Selecting a row changes the active provider through the
/// same application callback used by the chat model picker; provider editing remains
/// in the existing in-page Provider form.
/// </summary>
internal sealed class ModelsPage : ListPageBase
{
    private sealed record ModelRow(string ProviderKey, string ModelId);
    private Func<AppConfig>? _configProvider;
    private Func<string, Task>? _selectHandler;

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

    protected override Task<List<PageListItem>> BuildItemsAsync()
    {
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
                var model = provider.Value.DefaultModel ?? "(provider default)";
                var active = string.Equals(provider.Key, activeProvider, StringComparison.OrdinalIgnoreCase) ? "*" : " ";
                var enabled = provider.Value.Enabled ? "on " : "off";
                return new PageListItem(
                    $"[{active}] [{enabled}] {provider.Key} — {model}",
                    new ModelRow(provider.Key, model));
            })
            .ToList();

        return Task.FromResult(rows.Count == 0
            ? new List<PageListItem> { new("No providers configured. Press 'c' to configure providers.") }
            : rows);
    }

    protected override string BuildFooter()
    {
        const string hint = "↑/↓ select   s set active   c configure   r refresh   Esc back";
        return SelectedItem?.Tag is ModelRow row
            ? $"{hint}   — {row.ProviderKey}: {row.ModelId}"
            : hint;
    }

    protected override void HandleActionKey(View.KeyEventEventArgs args)
    {
        if (args.KeyEvent.Key is (Key)'s' or Key.S)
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
            await _selectHandler(row.ProviderKey);
            SetFooter($"Active model: {row.ProviderKey} — {row.ModelId}");
            Refresh();
        }
        catch (Exception ex)
        {
            SetFooter($"Model switch failed: {ex.Message}");
        }
    }
}
