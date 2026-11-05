using System.Globalization;
using System.Text.Json;
using Automaton.Cli.Widgets;
using Automaton.Core.Models;
using Terminal.Gui;

namespace Automaton.Cli.Services;

internal sealed partial class SettingsDialog
{
    private bool _loadingProviderSelection;
    private TextField? _providerOutputField, _providerEffortsField;
    private TextView? _providerParametersField;
    private Label? _providerOptionsTitle;
    private CheckBox? _providerSuggestReplies, _providerIsCloud;
    private static readonly JsonSerializerOptions ParameterLayout = new() { WriteIndented = true, MaxDepth = 64 };

    private View BuildProviderOptions()
    {
        var view = new View { Width = Dim.Fill(), Height = 19 };
        _providerOptionsTitle = new Label("Select a provider in Providers.") { X = 0, Y = 0, Width = Dim.Fill(), Height = 2 };
        _providerNameField!.TextChanged += _ => _providerOptionsTitle.Text = $"Provider: {_providerNameField.Text}";
        _providerOutputField = Field(view, "Output cap", "", 2);
        _providerEffortsField = Field(view, "Reasoning levels", "", 3);
        _providerSuggestReplies = new CheckBox("Suggest replies (extra model request)") { X = 0, Y = 4, Width = Dim.Fill(), Height = 1 };
        view.Add(_providerSuggestReplies);
        _providerIsCloud = new CheckBox("Cloud model (parallel workers)") { X = 0, Y = 5, Width = Dim.Fill(), Height = 1 };
        view.Add(_providerIsCloud);
        view.Add(_providerOptionsTitle);
        view.Add(new Label("Cloud allows background workers.\nBlank caps inherit app defaults.\nReasoning: comma-separated levels.")
            { X = 0, Y = 6, Width = Dim.Fill(), Height = 3 });
        view.Add(new Label("Request parameters (JSON object):") { X = 0, Y = 9, Width = Dim.Fill(), Height = 1 });
        _providerParametersField = new CliTextView { X = 0, Y = 10, Width = Dim.Fill(1), Height = 6, WordWrap = true, AllowsTab = false, ColorScheme = Colors.Base };
        view.Add(_providerParametersField);
        view.Add(new Label("Settings belong to the selected provider.\nSave applies; Close discards the draft.")
            { X = 0, Y = 17, Width = Dim.Fill(), Height = 2 });
        return Scroll(view, 19);
    }

    private static string ParametersText(ProviderConfig config) => JsonSerializer.Serialize(config.RequestParameters ?? [], ParameterLayout);

    private void LoadProviderOptions(ProviderDraft provider)
    {
        if (_providerOutputField == null) return;
        _providerOptionsTitle!.Text = $"Provider: {provider.Name}";
        _providerOutputField.Text = provider.Configuration.MaxOutputTokens?.ToString(CultureInfo.InvariantCulture) ?? "";
        _providerEffortsField!.Text = string.Join(", ", provider.Configuration.ReasoningEffortLevels ?? []);
        _providerParametersField!.Text = ParametersText(provider.Configuration);
        _providerSuggestReplies!.Checked = provider.Configuration.SuggestReplies;
        _providerIsCloud!.Checked = provider.Configuration.IsCloud;
    }

    private bool TryPullProviderEdits()
    {
        if (_selectedProviderIndex < 0 || _selectedProviderIndex >= _providers.Count) return true;
        try
        {
            var context = _providerMaxContextField?.Text.ToString() ?? "";
            if (!string.IsNullOrWhiteSpace(context) && (!int.TryParse(context, NumberStyles.None, CultureInfo.InvariantCulture, out var cap) || cap <= 0))
                throw new ArgumentException("Provider context cap must be a positive integer, or blank.");
            var provider = _providers[_selectedProviderIndex];
            if (_providerOutputField != null)
            {
                var output = _providerOutputField.Text.ToString() ?? "";
                int? maximum = null;
                if (!string.IsNullOrWhiteSpace(output))
                {
                    if (!int.TryParse(output, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed <= 0)
                        throw new ArgumentException("Provider output cap must be a positive integer, or blank.");
                    maximum = parsed;
                }
                var levelsText = _providerEffortsField!.Text.ToString() ?? "";
                var levels = levelsText.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                if (levels.Length > 16 || levels.Any(level => level.Length > 32 || level.Any(char.IsControl)) || levels.Distinct(StringComparer.OrdinalIgnoreCase).Count() != levels.Length)
                    throw new ArgumentException("Use up to 16 distinct reasoning levels, each at most 32 characters.");
                var parametersText = _providerParametersField!.Text.ToString() ?? "";
                if (parametersText.Length > 65536) throw new ArgumentException("Provider request parameters exceed 65,536 characters.");
                using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(parametersText) ? "{}" : parametersText, new JsonDocumentOptions { MaxDepth = 32 });
                if (document.RootElement.ValueKind != JsonValueKind.Object) throw new ArgumentException("Provider request parameters must be a JSON object.");
                var parameters = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                foreach (var property in document.RootElement.EnumerateObject())
                {
                    if (!parameters.TryAdd(property.Name, property.Value.Clone())) throw new ArgumentException("Provider request parameter names must be unique.");
                    if (new[] { "model", "messages", "tools", "tool_choice", "stream", "temperature", "max_tokens" }.Contains(property.Name, StringComparer.OrdinalIgnoreCase) &&
                        !(provider.Configuration.RequestParameters?.TryGetValue(property.Name, out var old) == true && JsonElement.DeepEquals(old, property.Value)))
                        throw new ArgumentException($"'{property.Name}' uses the model, General or provider-cap controls; it cannot be overridden here.");
                }
                // Validate everything before changing the selected draft.
                provider.Configuration.MaxOutputTokens = maximum;
                provider.Configuration.SuggestReplies = _providerSuggestReplies?.Checked == true;
                provider.Configuration.IsCloud = _providerIsCloud?.Checked == true;
                if (levelsText != string.Join(", ", provider.Configuration.ReasoningEffortLevels ?? []))
                    provider.Configuration.ReasoningEffortLevels = levels.Length == 0 ? null : levels.ToList();
                if (parametersText != ParametersText(provider.Configuration)) provider.Configuration.RequestParameters = parameters;
            }
            PullSelectedProviderEdits();
            if (string.IsNullOrWhiteSpace(context) && provider.Configuration.MaxContextTokens.GetValueOrDefault() > 0) provider.MaxContextTokens = 0;
            return true;
        }
        catch (JsonException) { ShowError("Provider request parameters need valid JSON (maximum depth 32)."); return false; }
        catch (ArgumentException ex) { ShowError(ex.Message); return false; }
    }

    private void ResetSelectedProvider()
    {
        if (_selectedProviderIndex < 0 || _selectedProviderIndex >= _providers.Count) return;
        var current = _providers[_selectedProviderIndex];
        var key = current.OriginalKey ?? current.Name ?? "default";
        var config = current.OriginalKey != null && _originalConfig.Providers.TryGetValue(current.OriginalKey, out var original)
            ? CliConfigurationEdit.Clone(original) : new ProviderConfig { Type = "openai-compatible" };
        _providers[_selectedProviderIndex] = new ProviderDraft { OriginalKey = current.OriginalKey, Configuration = config, Name = key,
            Type = config.Type, ApiKey = config.ApiKey, BaseUrl = config.BaseUrl, Model = config.DefaultModel,
            MaxContextTokens = config.MaxContextTokens.GetValueOrDefault(), IsEnabled = config.Enabled,
            IsDefault = current.OriginalKey == _originalConfig.DefaultProvider };
        if (_providers[_selectedProviderIndex].IsDefault)
            foreach (var provider in _providers.Where(provider => provider != _providers[_selectedProviderIndex])) provider.IsDefault = false;
        LoadProviderList();
        _providerStatusLabel!.Text = "Selected provider reset to its opening values.";
    }
}
