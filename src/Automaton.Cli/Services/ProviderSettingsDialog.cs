using System.Text.Json;
using Automaton.Core.Models;
using Terminal.Gui;

namespace Automaton.Cli.Services;

internal sealed class ProviderSettingsDialog
{
    private readonly AppConfig _workingConfig;
    private readonly string _configPath;
    private readonly bool _isInitialSetup;
    private readonly List<ProviderDraft> _providers;

    private View? _dialog;
    private ListView? _providerListView;
    private Label? _statusLabel;
    private TextField? _nameField;
    private TextField? _typeField;
    private TextField? _apiKeyField;
    private TextField? _baseUrlField;
    private TextField? _modelField;
    private TextField? _maxContextField;
    private CheckBox? _enabledCheckBox;
    private CheckBox? _defaultProviderCheckBox;
    private bool _isLoadingSelection;

    public ProviderSettingsDialog(AppConfig config, string configPath, bool isInitialSetup)
    {
        _workingConfig = CloneConfig(config);
        _configPath = configPath;
        _isInitialSetup = isInitialSetup;
        _providers = BuildDrafts(_workingConfig);

        if (_providers.Count == 0)
        {
            var provider = CreateProviderDraft("provider-1");
            provider.IsDefault = true;
            _providers.Add(provider);
        }
    }

    /// <summary>Raised when the user saves or closes the form (see <see cref="Result"/>).</summary>
    public event Action? Closed;

    /// <summary>Non-null when the form was closed via Save.</summary>
    public ProviderSettingsDialogResult? Result { get; private set; }

    /// <summary>
    /// Builds the provider form as a plain view (no modal loop), so it can be
    /// hosted inline by the shell's Providers page. The former <c>Show()</c>
    /// modal path is gone — the shell no longer runs modal dialogs.
    /// </summary>
    public View BuildView()
    {
        var saveButton = new Button(_isInitialSetup ? "Save and Continue" : "Save")
        {
            IsDefault = true
        };
        var resetButton = new Button("Reset");
        var cancelButton = new Button(_isInitialSetup ? "Use Current" : "Close");

        saveButton.Clicked += SaveAndClose;
        resetButton.Clicked += ResetSelection;
        cancelButton.Clicked += () =>
        {
            Result = null;
            Closed?.Invoke();
        };

        var frame = new FrameView(_isInitialSetup ? "Automaton Setup" : "Providers")
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(),
            ColorScheme = Colors.Dialog
        };
        _dialog = frame;

        var buttonRow = new View
        {
            X = 1,
            Y = Pos.AnchorEnd(1),
            Width = Dim.Fill(1),
            Height = 1,
            CanFocus = false
        };
        saveButton.X = 0;
        saveButton.Y = 0;
        resetButton.X = Pos.Right(saveButton) + 1;
        resetButton.Y = 0;
        cancelButton.X = Pos.Right(resetButton) + 1;
        cancelButton.Y = 0;
        buttonRow.Add(saveButton, resetButton, cancelButton);

        BuildLayout();
        RefreshProviderList(keepSelection: false);
        LoadProviderIntoEditor(GetSelectedIndex());
        frame.Add(buttonRow);
        _nameField?.SetFocus();

        return frame;
    }

    private void BuildLayout()
    {
        if (_dialog == null)
        {
            return;
        }

        var subtitle = new Label(_isInitialSetup
            ? "Configure the workspace LLM providers before entering the chat."
            : "Manage the same LLM provider settings available in the desktop client.")
        {
            X = 1,
            Y = 0,
            Width = Dim.Fill(1),
            Height = 1
        };

        var pathLabel = new Label($"Config: {_configPath}")
        {
            X = 1,
            Y = Pos.Bottom(subtitle),
            Width = Dim.Fill(1),
            Height = 1,
            ColorScheme = Colors.Base
        };

        var providersFrame = new FrameView("LLM Providers")
        {
            X = 1,
            Y = Pos.Bottom(pathLabel) + 1,
            Width = 34,
            Height = 20
        };

        _providerListView = new ListView(_providers.Select(GetProviderListText).ToList())
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = 13
        };
        _providerListView.SelectedItemChanged += args => LoadProviderIntoEditor(args.Item);

        var addButton = new Button("Add") { X = 0, Y = Pos.Bottom(_providerListView) + 1, Width = 9 };
        addButton.Clicked += AddProvider;

        var deleteButton = new Button("Delete") { X = Pos.Right(addButton) + 1, Y = Pos.Top(addButton), Width = 10 };
        deleteButton.Clicked += DeleteSelectedProvider;

        var upButton = new Button("Move Up") { X = 0, Y = Pos.Bottom(addButton) + 1, Width = 12 };
        upButton.Clicked += () => MoveSelectedProvider(-1);

        var downButton = new Button("Move Down") { X = Pos.Right(upButton) + 1, Y = Pos.Top(upButton), Width = 12 };
        downButton.Clicked += () => MoveSelectedProvider(1);

        providersFrame.Add(_providerListView, addButton, deleteButton, upButton, downButton);

        var editorFrame = new FrameView("Provider Configuration")
        {
            X = Pos.Right(providersFrame) + 1,
            Y = Pos.Top(providersFrame),
            Width = Dim.Fill(1),
            Height = 20
        };

        _enabledCheckBox = new CheckBox(0, 0, "Enabled");
        _enabledCheckBox.Toggled += _ => PushEditorState(refreshList: true);

        _defaultProviderCheckBox = new CheckBox(14, 0, "Use as default");
        _defaultProviderCheckBox.Toggled += _ =>
        {
            if (_isLoadingSelection || _defaultProviderCheckBox is null || !_defaultProviderCheckBox.Checked)
            {
                return;
            }

            var index = GetSelectedIndex();
            if (index < 0 || index >= _providers.Count)
            {
                return;
            }

            foreach (var provider in _providers)
            {
                provider.IsDefault = false;
            }

            _providers[index].IsDefault = true;
            RefreshProviderList(keepSelection: true);
        };

        var nameLabel = new Label("Name") { X = 0, Y = 2, Width = 18 };
        _nameField = new TextField(string.Empty) { X = 18, Y = 2, Width = Dim.Fill(1) };
        _nameField.TextChanged += _ => PushEditorState(refreshList: false);

        var typeLabel = new Label("Type") { X = 0, Y = 4, Width = 18 };
        _typeField = new TextField(string.Empty) { X = 18, Y = 4, Width = Dim.Fill(1) };
        _typeField.TextChanged += _ => PushEditorState(refreshList: false);

        var apiKeyLabel = new Label("API Key") { X = 0, Y = 6, Width = 18 };
        _apiKeyField = new TextField(string.Empty) { X = 18, Y = 6, Width = Dim.Fill(1), Secret = true };
        _apiKeyField.TextChanged += _ => PushEditorState(refreshList: false);

        var baseUrlLabel = new Label("Base URL") { X = 0, Y = 8, Width = 18 };
        _baseUrlField = new TextField(string.Empty) { X = 18, Y = 8, Width = Dim.Fill(1) };
        _baseUrlField.TextChanged += _ => PushEditorState(refreshList: false);

        var modelLabel = new Label("Model") { X = 0, Y = 10, Width = 18 };
        _modelField = new TextField(string.Empty) { X = 18, Y = 10, Width = Dim.Fill(1) };
        _modelField.TextChanged += _ => PushEditorState(refreshList: false);

        var maxContextLabel = new Label("Max Context Tokens") { X = 0, Y = 12, Width = 18 };
        _maxContextField = new TextField(string.Empty) { X = 18, Y = 12, Width = 16 };
        _maxContextField.TextChanged += _ => PushEditorState(refreshList: false);

        var hintLabel = new Label("Desktop parity: name, type, API key, base URL, model, context, enabled, default.")
        {
            X = 0,
            Y = 15,
            Width = Dim.Fill(1),
            Height = 2
        };

        editorFrame.Add(
            _enabledCheckBox,
            _defaultProviderCheckBox,
            nameLabel,
            _nameField,
            typeLabel,
            _typeField,
            apiKeyLabel,
            _apiKeyField,
            baseUrlLabel,
            _baseUrlField,
            modelLabel,
            _modelField,
            maxContextLabel,
            _maxContextField,
            hintLabel);

        _statusLabel = new Label(string.Empty)
        {
            X = 1,
            Y = Pos.Bottom(providersFrame) + 1,
            Width = Dim.Fill(1),
            Height = 1,
            ColorScheme = Colors.Base
        };

        _dialog.Add(subtitle, pathLabel, providersFrame, editorFrame, _statusLabel);
        SetStatus("Select a provider to edit. Save writes the shared workspace config.", isError: false);
    }

    private void SaveAndClose()
    {
        PullSelectedProviderEdits();
        var validationErrors = Validate();
        if (validationErrors.Count > 0)
        {
            SetStatus(string.Join("  ", validationErrors), isError: true);
            return;
        }

        PersistDraftsToConfig();
        Result = new ProviderSettingsDialogResult(true, CloneConfig(_workingConfig));
        Closed?.Invoke();
    }

    private void AddProvider()
    {
        PullSelectedProviderEdits();

        var providerKey = $"provider-{_providers.Count + 1}";
        while (_providers.Any(provider => string.Equals(provider.Key, providerKey, StringComparison.OrdinalIgnoreCase)))
        {
            providerKey = $"provider-{Random.Shared.Next(1000, 9999)}";
        }

        _providers.Add(CreateProviderDraft(providerKey));
        RefreshProviderList(keepSelection: false);
        _providerListView!.SelectedItem = _providers.Count - 1;
        LoadProviderIntoEditor(_providers.Count - 1);
        SetStatus($"Added provider '{providerKey}'.", isError: false);
    }

    private void DeleteSelectedProvider()
    {
        if (_providers.Count <= 1)
        {
            SetStatus("At least one provider is required.", isError: true);
            return;
        }

        var index = GetSelectedIndex();
        if (index < 0 || index >= _providers.Count)
        {
            return;
        }

        var removedWasDefault = _providers[index].IsDefault;
        var removedName = _providers[index].Name;
        _providers.RemoveAt(index);

        if (removedWasDefault && _providers.Count > 0)
        {
            _providers[0].IsDefault = true;
        }

        RefreshProviderList(keepSelection: false);
        _providerListView!.SelectedItem = Math.Clamp(index, 0, _providers.Count - 1);
        LoadProviderIntoEditor(_providerListView.SelectedItem);
        SetStatus($"Deleted provider '{removedName}'.", isError: false);
    }

    private void MoveSelectedProvider(int offset)
    {
        var index = GetSelectedIndex();
        var newIndex = index + offset;
        if (index < 0 || newIndex < 0 || newIndex >= _providers.Count)
        {
            return;
        }

        PullSelectedProviderEdits();
        (_providers[index], _providers[newIndex]) = (_providers[newIndex], _providers[index]);
        RefreshProviderList(keepSelection: false);
        _providerListView!.SelectedItem = newIndex;
        LoadProviderIntoEditor(newIndex);
        SetStatus($"Moved provider to position {newIndex + 1}.", isError: false);
    }

    private void ResetSelection()
    {
        var index = GetSelectedIndex();
        if (index < 0 || index >= _providers.Count)
        {
            return;
        }

        var currentKey = _providers[index].Key;
        var original = BuildDrafts(_workingConfig).FirstOrDefault(provider =>
            string.Equals(provider.Key, currentKey, StringComparison.OrdinalIgnoreCase));

        _providers[index] = original ?? CreateProviderDraft(currentKey);
        RefreshProviderList(keepSelection: true);
        LoadProviderIntoEditor(index);
        SetStatus("Reverted unsaved changes for the selected provider.", isError: false);
    }

    private void LoadProviderIntoEditor(int index)
    {
        if (index < 0 || index >= _providers.Count)
        {
            return;
        }

        _isLoadingSelection = true;
        try
        {
            var provider = _providers[index];
            _enabledCheckBox!.Checked = provider.IsEnabled;
            _defaultProviderCheckBox!.Checked = provider.IsDefault;
            _nameField!.Text = provider.Name;
            _typeField!.Text = provider.Type;
            _apiKeyField!.Text = provider.ApiKey;
            _baseUrlField!.Text = provider.BaseUrl;
            _modelField!.Text = provider.DefaultModel;
            _maxContextField!.Text = provider.MaxContextTokens?.ToString() ?? string.Empty;
        }
        finally
        {
            _isLoadingSelection = false;
        }
    }

    private void PushEditorState(bool refreshList)
    {
        if (_isLoadingSelection)
        {
            return;
        }

        PullSelectedProviderEdits();
        if (refreshList)
        {
            RefreshProviderList(keepSelection: true);
        }
    }

    private void PullSelectedProviderEdits()
    {
        var index = GetSelectedIndex();
        if (index < 0 || index >= _providers.Count)
        {
            return;
        }

        var provider = _providers[index];
        provider.Name = (_nameField?.Text?.ToString() ?? string.Empty).Trim();
        provider.Type = (_typeField?.Text?.ToString() ?? string.Empty).Trim();
        provider.ApiKey = _apiKeyField?.Text?.ToString() ?? string.Empty;
        provider.BaseUrl = (_baseUrlField?.Text?.ToString() ?? string.Empty).Trim();
        provider.DefaultModel = (_modelField?.Text?.ToString() ?? string.Empty).Trim();
        provider.IsEnabled = _enabledCheckBox?.Checked ?? true;
        provider.IsDefault = _defaultProviderCheckBox?.Checked ?? false;

        var maxContextText = (_maxContextField?.Text?.ToString() ?? string.Empty).Trim();
        provider.MaxContextTokens = int.TryParse(maxContextText, out var maxContext) ? maxContext : null;

        if (provider.IsDefault)
        {
            foreach (var otherProvider in _providers.Where((_, providerIndex) => providerIndex != index))
            {
                otherProvider.IsDefault = false;
            }
        }

        if (string.IsNullOrWhiteSpace(provider.Name))
        {
            provider.Name = provider.Key;
        }

        provider.Key = SanitizeProviderKey(provider.Name);
        _providers[index] = provider;
    }

    private void PersistDraftsToConfig()
    {
        var existingProviders = _workingConfig.Providers.ToDictionary(kvp => kvp.Key, kvp => kvp.Value);
        _workingConfig.Providers.Clear();

        foreach (var provider in _providers)
        {
            existingProviders.TryGetValue(provider.Key, out var existingProvider);
            _workingConfig.Providers[provider.Key] = new ProviderConfig
            {
                Type = provider.Type,
                ApiKey = string.IsNullOrWhiteSpace(provider.ApiKey) ? null : provider.ApiKey,
                BaseUrl = string.IsNullOrWhiteSpace(provider.BaseUrl) ? null : provider.BaseUrl,
                DefaultModel = string.IsNullOrWhiteSpace(provider.DefaultModel) ? null : provider.DefaultModel,
                MaxContextTokens = provider.MaxContextTokens,
                // Not editable here; preserved so a save from this dialog does not drop it.
                MaxOutputTokens = existingProvider?.MaxOutputTokens,
                ReasoningEffortLevels = existingProvider?.ReasoningEffortLevels,
                Enabled = provider.IsEnabled,
                RequestParameters = existingProvider?.RequestParameters ?? new()
            };
        }

        var defaultProvider = _providers.FirstOrDefault(provider => provider.IsDefault) ?? _providers[0];
        _workingConfig.DefaultProvider = defaultProvider.Key;
        _workingConfig.Llm.Provider = defaultProvider.Key;
        if (!string.IsNullOrWhiteSpace(defaultProvider.DefaultModel))
        {
            _workingConfig.Llm.Model = defaultProvider.DefaultModel;
        }

        if (defaultProvider.MaxContextTokens.HasValue)
        {
            _workingConfig.Llm.ContextLimitTokens = defaultProvider.MaxContextTokens.Value;
        }
    }

    private List<string> Validate()
    {
        var errors = new List<string>();

        if (_providers.Count == 0)
        {
            errors.Add("Add at least one provider.");
            return errors;
        }

        if (_providers.All(provider => !provider.IsDefault))
        {
            errors.Add("Choose a default provider.");
        }

        var duplicateKeys = _providers
            .GroupBy(provider => provider.Key, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToList();

        if (duplicateKeys.Count > 0)
        {
            errors.Add("Provider names must be unique.");
        }

        foreach (var provider in _providers.Where(provider => provider.IsEnabled))
        {
            if (string.IsNullOrWhiteSpace(provider.Name))
            {
                errors.Add("Each enabled provider needs a name.");
                break;
            }

            if (string.IsNullOrWhiteSpace(provider.Type))
            {
                errors.Add($"'{provider.Name}' is missing a type.");
                break;
            }

            if (string.IsNullOrWhiteSpace(provider.ApiKey))
            {
                errors.Add($"'{provider.Name}' is missing an API key.");
                break;
            }

            if (string.IsNullOrWhiteSpace(provider.BaseUrl))
            {
                errors.Add($"'{provider.Name}' is missing a base URL.");
                break;
            }
        }

        return errors;
    }

    private void RefreshProviderList(bool keepSelection)
    {
        if (_providerListView == null)
        {
            return;
        }

        var selectedIndex = keepSelection ? GetSelectedIndex() : 0;
        _providerListView.SetSource(_providers.Select(GetProviderListText).ToList());
        _providerListView.SelectedItem = Math.Clamp(selectedIndex, 0, _providers.Count - 1);
    }

    private int GetSelectedIndex()
    {
        return _providerListView?.SelectedItem ?? 0;
    }

    private void SetStatus(string message, bool isError)
    {
        if (_statusLabel == null)
        {
            return;
        }

        _statusLabel.Text = message;
        _statusLabel.ColorScheme = isError ? Colors.Error : Colors.Base;
    }

    private static ProviderDraft CreateProviderDraft(string key)
    {
        return new ProviderDraft
        {
            Key = key,
            Name = key,
            Type = "openai-compatible",
            ApiKey = string.Empty,
            BaseUrl = string.Empty,
            DefaultModel = string.Empty,
            MaxContextTokens = null,
            IsEnabled = true
        };
    }

    private static string GetProviderListText(ProviderDraft provider)
    {
        var state = provider.IsEnabled ? "enabled" : "disabled";
        var defaultMarker = provider.IsDefault ? " [default]" : string.Empty;
        var baseUrl = string.IsNullOrWhiteSpace(provider.BaseUrl) ? "no base URL" : provider.BaseUrl;
        return $"{provider.Name}{defaultMarker} ({state})\n{baseUrl}";
    }

    private static List<ProviderDraft> BuildDrafts(AppConfig config)
    {
        var drafts = config.Providers
            .Select(provider => new ProviderDraft
            {
                Key = provider.Key,
                Name = provider.Key,
                Type = provider.Value.Type,
                ApiKey = provider.Value.ApiKey ?? string.Empty,
                BaseUrl = provider.Value.BaseUrl ?? string.Empty,
                DefaultModel = provider.Value.DefaultModel ?? string.Empty,
                MaxContextTokens = provider.Value.MaxContextTokens,
                IsEnabled = provider.Value.Enabled,
                IsDefault = string.Equals(provider.Key, config.DefaultProvider, StringComparison.OrdinalIgnoreCase)
            })
            .ToList();

        if (drafts.Count > 0 && drafts.All(provider => !provider.IsDefault))
        {
            drafts[0].IsDefault = true;
        }

        return drafts;
    }

    private static string SanitizeProviderKey(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "provider";
        }

        var sanitized = new string(value
            .Trim()
            .Select(character => char.IsLetterOrDigit(character) ? char.ToLowerInvariant(character) : '-')
            .ToArray())
            .Trim('-');

        while (sanitized.Contains("--", StringComparison.Ordinal))
        {
            sanitized = sanitized.Replace("--", "-", StringComparison.Ordinal);
        }

        return string.IsNullOrWhiteSpace(sanitized) ? "provider" : sanitized;
    }

    private static AppConfig CloneConfig(AppConfig config)
    {
        var json = JsonSerializer.Serialize(config);
        return JsonSerializer.Deserialize<AppConfig>(json) ?? new AppConfig();
    }

    private sealed class ProviderDraft
    {
        public string Key { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Type { get; set; } = "openai-compatible";
        public string ApiKey { get; set; } = string.Empty;
        public string BaseUrl { get; set; } = string.Empty;
        public string DefaultModel { get; set; } = string.Empty;
        public int? MaxContextTokens { get; set; }
        public bool IsEnabled { get; set; } = true;
        public bool IsDefault { get; set; }
    }
}

internal readonly record struct ProviderSettingsDialogResult(bool Saved, AppConfig? UpdatedConfig);
