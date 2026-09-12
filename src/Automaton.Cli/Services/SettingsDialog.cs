using System;
using System.Collections.Generic;
using System.Linq;
using Automaton.Core.Models;
using Automaton.Core.Services;
using NStack;
using Terminal.Gui;
using TuiApplication = Terminal.Gui.Application;

namespace Automaton.Cli.Services;

internal sealed class SettingsDialog
{
    private View? _dialog;
    private bool _saved;

    // Working configs
    private readonly AppConfig _workingAppConfig;
    private readonly ConnectionConfig _workingConnectionConfig;
    private readonly SyslogConfig _workingSyslogConfig;
    private readonly string _configPath;

    // Provider fields
    private ListView? _providerListView;
    private TextField? _providerNameField;
    private TextField? _providerTypeField;
    private TextField? _providerApiKeyField;
    private TextField? _providerBaseUrlField;
    private TextField? _providerModelField;
    private TextField? _providerMaxContextField;
    private CheckBox? _providerEnabledCheckBox;
    private CheckBox? _providerDefaultCheckBox;
    private readonly List<ProviderDraft> _providers = new();
    private int _selectedProviderIndex = -1;
    private Label? _providerStatusLabel;

    // Remote fields
    private RadioGroup? _remoteModeRadioGroup;
    private TextField? _remoteListenPortField;
    private TextField? _remoteServerField;
    private TextField? _remoteServerPortField;
    private TextField? _remoteSharedKeyField;
    private Label? _remoteStatusLabel;

    // Syslog fields
    private CheckBox? _syslogEnabledCheckBox;
    private TextField? _syslogServerIpField;
    private TextField? _syslogServerPortField;
    private RadioGroup? _syslogSeverityRadioGroup;
    private CheckBox? _syslogAsyncCheckBox;
    private CheckBox? _syslogTimestampCheckBox;
    private CheckBox? _syslogSeverityCheckBox;
    private CheckBox? _syslogHostnameCheckBox;
    private CheckBox? _syslogThreadIdCheckBox;
    private Label? _syslogStatusLabel;

    // Device identity fields (the name peers see for this machine)
    private TextField? _deviceNameField;
    private Label? _deviceIdLabel;
    private Label? _devicePlatformLabel;
    private Label? _deviceOverrideNote;
    private DeviceIdentity? _workingDeviceIdentity;

    private Label? _mainStatusLabel;

    public SettingsDialog(
        AppConfig appConfig,
        ConnectionConfig connectionConfig,
        SyslogConfig syslogConfig,
        string configPath,
        DeviceIdentity? deviceIdentity = null)
    {
        _workingAppConfig = CloneAppConfig(appConfig);
        _workingConnectionConfig = CloneConnectionConfig(connectionConfig);
        _workingSyslogConfig = CloneSyslogConfig(syslogConfig);
        _configPath = configPath;
        _workingDeviceIdentity = CloneDeviceIdentity(deviceIdentity);
        BuildProviders();
    }

    /// <summary>Raised when the user saves or closes the form (see <see cref="Result"/>).</summary>
    public event Action? Closed;

    /// <summary>Non-null when the form was closed via Save.</summary>
    public SettingsDialogResult? Result { get; private set; }

    /// <summary>
    /// Builds the settings form as a plain view (no modal loop), so it can be
    /// hosted inline by the shell's Settings page. The former <c>Show()</c>
    /// modal path is gone — the shell no longer runs modal dialogs for settings.
    /// </summary>
    public View BuildView()
    {
        var saveButton = new Button("Save")
        {
            IsDefault = true
        };
        var closeButton = new Button("Close");

        saveButton.Clicked += SaveAndClose;
        closeButton.Clicked += () =>
        {
            _saved = false;
            Result = null;
            Closed?.Invoke();
        };

        var frame = new FrameView("Settings")
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(),
            ColorScheme = Colors.Dialog
        };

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
        closeButton.X = Pos.Right(saveButton) + 1;
        closeButton.Y = 0;
        buttonRow.Add(saveButton, closeButton);

        _dialog = frame;

        BuildLayout();
        frame.Add(buttonRow);
        LoadProviderList();
        LoadRemoteSettings();
        LoadSyslogSettings();
        LoadDeviceSettings();

        return frame;
    }

    private void BuildLayout()
    {
        if (_dialog == null) return;

        var scrollView = new ScrollView()
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill() - 1,
            ShowHorizontalScrollIndicator = false,
            ShowVerticalScrollIndicator = true,
            CanFocus = true,
            ColorScheme = Colors.Dialog
        };

        // Set content size for scrolling
        scrollView.ContentSize = new Size(108, 64);

        var contentView = new View()
        {
            X = 0,
            Y = 0,
            Width = 108,
            Height = 64
        };

        var y = 0;

        // === PROVIDER SECTION (original layout: list on left, editor on right) ===
        var providersFrame = new FrameView("LLM Providers")
        {
            X = 1,
            Y = y,
            Width = 34,
            Height = 20
        };

        _providerListView = new ListView(new List<string>())
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = 13
        };
        _providerListView.SelectedItemChanged += args =>
        {
            // ASSERTION: Providers list must not be empty when selection changes
            Assertions.Assert(_providers.Count > 0, 
                "Provider list is empty during selection change. Cannot process provider selection.",
                $"args.Item={args.Item}, _providers.Count={_providers.Count}");
            
            // ASSERTION: New selection index must be in valid range
            Assertions.AssertInRange(args.Item, 0, _providers.Count - 1, "args.Item");
            
            AutomatonDebug.Log($"[SettingsDialog.SelectedItemChanged] _selectedProviderIndex={_selectedProviderIndex}, args.Item={args.Item}, _providers.Count={_providers.Count}");
            
            // Only pull edits if we have a valid PREVIOUS selection AND the provider has meaningful data
            // Guard against pulling empty/default values on first load
            if (_selectedProviderIndex >= 0 && _selectedProviderIndex < _providers.Count)
            {
                var currentProvider = _providers[_selectedProviderIndex];
                AutomatonDebug.Log($"[SettingsDialog.SelectedItemChanged] currentProvider.Name={currentProvider.Name ?? "NULL"}");
                
                // ASSERTION: Verify current provider exists before saving
                Assertions.AssertNotNull(currentProvider, "currentProvider");
                
                // Only pull edits if this provider has actual configuration (not a placeholder)
                bool hasValidData = !string.IsNullOrEmpty(currentProvider.Type) || 
                                     !string.IsNullOrEmpty(currentProvider.ApiKey) ||
                                     !string.IsNullOrEmpty(currentProvider.BaseUrl) ||
                                     !string.IsNullOrEmpty(currentProvider.Model);
                
                if (hasValidData)
                {
                    AutomatonDebug.Log($"[SettingsDialog.SelectedItemChanged] Calling PullSelectedProviderEdits()");
                    PullSelectedProviderEdits();
                }
                else
                {
                    AutomatonDebug.Log($"[SettingsDialog.SelectedItemChanged] Skipping PullSelectedProviderEdits() (provider has no valid data)");
                }
            }
            else
            {
                AutomatonDebug.Log($"[SettingsDialog.SelectedItemChanged] Skipping PullSelectedProviderEdits() (_selectedProviderIndex out of range)");
            }
            _selectedProviderIndex = args.Item;
            AutomatonDebug.Log($"[SettingsDialog.SelectedItemChanged] After setting _selectedProviderIndex={_selectedProviderIndex}");
            for (int i = 0; i < _providers.Count; i++)
            {
                AutomatonDebug.Log($"[SettingsDialog.SelectedItemChanged] After event _providers[{i}].Name={_providers[i].Name ?? "NULL"}, Model={_providers[i].Model ?? "NULL"}");
            }
            LoadProviderIntoEditor(_selectedProviderIndex);
        };

        var addProviderButton = new Button("Add") { X = 0, Y = Pos.Bottom(_providerListView) + 1, Width = 9 };
        addProviderButton.Clicked += AddProvider;

        var deleteProviderButton = new Button("Delete") { X = Pos.Right(addProviderButton) + 1, Y = Pos.Top(addProviderButton), Width = 10 };
        deleteProviderButton.Clicked += DeleteSelectedProvider;

        var moveUpButton = new Button("Move Up") { X = 0, Y = Pos.Bottom(addProviderButton) + 1, Width = 12 };
        moveUpButton.Clicked += () => MoveSelectedProvider(-1);

        var moveDownButton = new Button("Move Down") { X = Pos.Right(moveUpButton) + 1, Y = Pos.Top(moveUpButton), Width = 12 };
        moveDownButton.Clicked += () => MoveSelectedProvider(1);

        providersFrame.Add(_providerListView, addProviderButton, deleteProviderButton, moveUpButton, moveDownButton);

        var editorFrame = new FrameView("Provider Configuration")
        {
            X = Pos.Right(providersFrame) + 1,
            Y = Pos.Top(providersFrame),
            Width = Dim.Fill(1),
            Height = 20
        };

        _providerEnabledCheckBox = new CheckBox(0, 0, "Enabled");
        _providerDefaultCheckBox = new CheckBox(14, 0, "Use as default");

        var nameLabel = new Label("Name") { X = 0, Y = 2, Width = 18 };
        _providerNameField = new TextField(string.Empty) { X = 18, Y = 2, Width = Dim.Fill(1) };

        var typeLabel = new Label("Type") { X = 0, Y = 4, Width = 18 };
        _providerTypeField = new TextField(string.Empty) { X = 18, Y = 4, Width = Dim.Fill(1) };

        var apiKeyLabel = new Label("API Key") { X = 0, Y = 6, Width = 18 };
        _providerApiKeyField = new TextField(string.Empty) { X = 18, Y = 6, Width = Dim.Fill(1), Secret = true };

        var baseUrlLabel = new Label("Base URL") { X = 0, Y = 8, Width = 18 };
        _providerBaseUrlField = new TextField(string.Empty) { X = 18, Y = 8, Width = Dim.Fill(1) };

        var modelLabel = new Label("Model") { X = 0, Y = 10, Width = 18 };
        _providerModelField = new TextField(string.Empty) { X = 18, Y = 10, Width = Dim.Fill(1) };

        var maxContextLabel = new Label("Max Context Tokens") { X = 0, Y = 12, Width = 18 };
        _providerMaxContextField = new TextField(string.Empty) { X = 18, Y = 12, Width = 16 };

        editorFrame.Add(
            _providerEnabledCheckBox,
            _providerDefaultCheckBox,
            nameLabel,
            _providerNameField,
            typeLabel,
            _providerTypeField,
            apiKeyLabel,
            _providerApiKeyField,
            baseUrlLabel,
            _providerBaseUrlField,
            modelLabel,
            _providerModelField,
            maxContextLabel,
            _providerMaxContextField);

        _providerStatusLabel = new Label(string.Empty)
        {
            X = 0,
            Y = Pos.Bottom(providersFrame) + 1,
            Width = Dim.Fill(1),
            Height = 1,
            ColorScheme = Colors.Base
        };

        // === REMOTE SECTION (stacked below provider section) ===
        y = 22;
        var remoteFrame = new FrameView("Remote Connection")
        {
            X = 1,
            Y = y,
            Width = 106,
            Height = 14
        };

        var remoteModeLabel = new Label("Mode:")
        {
            X = 0,
            Y = 1,
            Width = 10
        };

        _remoteModeRadioGroup = new RadioGroup(new ustring[] { "Disabled", "Master", "Slave" })
        {
            X = 11,
            Y = 0,
            Width = 20,
            Height = 3
        };
        _remoteModeRadioGroup.SelectedItemChanged += args => UpdateRemoteUiState();

        var masterLabel = new Label("Listen Port:")
        {
            X = 0,
            Y = 4,
            Width = 12
        };
        _remoteListenPortField = new TextField("8443")
        {
            X = 13,
            Y = 4,
            Width = 8
        };

        var slaveServerLabel = new Label("Server:")
        {
            X = 0,
            Y = 6,
            Width = 12
        };
        _remoteServerField = new TextField("https://localhost")
        {
            X = 13,
            Y = 6,
            Width = 20
        };

        var slavePortLabel = new Label("Port:")
        {
            X = 34,
            Y = 6,
            Width = 6
        };
        _remoteServerPortField = new TextField("8443")
        {
            X = 41,
            Y = 6,
            Width = 8
        };

        var sharedKeyLabel = new Label("Shared Key:")
        {
            X = 0,
            Y = 8,
            Width = 12
        };
        _remoteSharedKeyField = new TextField("")
        {
            X = 13,
            Y = 8,
            Width = 20,
            Secret = true
        };

        _remoteStatusLabel = new Label("")
        {
            X = 0,
            Y = 11,
            Width = Dim.Fill(),
            ColorScheme = Colors.Base
        };

        remoteFrame.Add(remoteModeLabel, _remoteModeRadioGroup, masterLabel, _remoteListenPortField,
            slaveServerLabel, _remoteServerField, slavePortLabel, _remoteServerPortField,
            sharedKeyLabel, _remoteSharedKeyField, _remoteStatusLabel);

        // === SYSLOG SECTION (stacked below remote) ===
        y = 38;
        var syslogFrame = new FrameView("Syslog Logging")
        {
            X = 1,
            Y = y,
            Width = 106,
            Height = 14
        };

        _syslogEnabledCheckBox = new CheckBox("Enable Syslog")
        {
            X = 0,
            Y = 1,
            Width = 15
        };
        _syslogEnabledCheckBox.Toggled += args => UpdateSyslogUiState();

        var syslogIpLabel = new Label("Server IP:")
        {
            X = 16,
            Y = 1,
            Width = 10
        };
        _syslogServerIpField = new TextField("")
        {
            X = 27,
            Y = 1,
            Width = 18
        };

        var syslogPortLabel = new Label("Port:")
        {
            X = 46,
            Y = 1,
            Width = 6
        };
        _syslogServerPortField = new TextField("514")
        {
            X = 53,
            Y = 1,
            Width = 8
        };

        var severityLabel = new Label("Min Severity:")
        {
            X = 62,
            Y = 1,
            Width = 13
        };
        _syslogSeverityRadioGroup = new RadioGroup(new ustring[] { "Debug", "Info", "Warn", "Error" })
        {
            X = 76,
            Y = 0,
            Width = 28,
            Height = 3
        };

        _syslogAsyncCheckBox = new CheckBox("Async")
        {
            X = 0,
            Y = 3,
            Width = 10
        };

        _syslogTimestampCheckBox = new CheckBox("Timestamp")
        {
            X = 11,
            Y = 3,
            Width = 12
        };

        _syslogSeverityCheckBox = new CheckBox("Severity")
        {
            X = 24,
            Y = 3,
            Width = 10
        };

        _syslogHostnameCheckBox = new CheckBox("Hostname")
        {
            X = 35,
            Y = 3,
            Width = 12
        };

        _syslogThreadIdCheckBox = new CheckBox("ThreadId")
        {
            X = 48,
            Y = 3,
            Width = 12
        };

        _syslogStatusLabel = new Label("")
        {
            X = 0,
            Y = 11,
            Width = Dim.Fill(),
            ColorScheme = Colors.Base
        };

        syslogFrame.Add(_syslogEnabledCheckBox, syslogIpLabel, _syslogServerIpField,
            syslogPortLabel, _syslogServerPortField, severityLabel, _syslogSeverityRadioGroup,
            _syslogAsyncCheckBox, _syslogTimestampCheckBox, _syslogSeverityCheckBox,
            _syslogHostnameCheckBox, _syslogThreadIdCheckBox, _syslogStatusLabel);

        // === DEVICE SECTION (stacked below syslog) ===
        y = 54;
        var deviceFrame = new FrameView("Device Identity")
        {
            X = 1,
            Y = y,
            Width = 106,
            Height = 8
        };

        var deviceNameLabel = new Label("Name:")
        {
            X = 0,
            Y = 1,
            Width = 12
        };
        _deviceNameField = new TextField("")
        {
            X = 13,
            Y = 1,
            Width = 40
        };

        _deviceIdLabel = new Label("")
        {
            X = 0,
            Y = 3,
            Width = Dim.Fill(),
            ColorScheme = Colors.Base
        };

        _devicePlatformLabel = new Label("")
        {
            X = 0,
            Y = 4,
            Width = Dim.Fill(),
            ColorScheme = Colors.Base
        };

        _deviceOverrideNote = new Label("")
        {
            X = 0,
            Y = 6,
            Width = Dim.Fill(),
            ColorScheme = Colors.Base
        };

        deviceFrame.Add(deviceNameLabel, _deviceNameField, _deviceIdLabel, _devicePlatformLabel, _deviceOverrideNote);

        // Main status
        y = 37;
        _mainStatusLabel = new Label("Configure settings and press Save, or Close to exit.")
        {
            X = 1,
            Y = y,
            Width = Dim.Fill(),
            ColorScheme = Colors.Base
        };

        contentView.Add(providersFrame, editorFrame, _providerStatusLabel, remoteFrame, syslogFrame, deviceFrame, _mainStatusLabel);
        scrollView.Add(contentView);
        _dialog.Add(scrollView);
    }

    private void BuildProviders()
    {
        AutomatonDebug.Log($"[SettingsDialog.BuildProviders] _workingAppConfig.Providers.Count={_workingAppConfig.Providers.Count}, DefaultProvider='{_workingAppConfig.DefaultProvider}'");
        
        // Detailed logging to see all providers
        int index = 0;
        foreach (var kvp in _workingAppConfig.Providers)
        {
            AutomatonDebug.Log($"[SettingsDialog.BuildProviders] [{index}] Provider key: '{kvp.Key}' (Length={kvp.Key?.Length ?? -1}), Type: '{kvp.Value.Type}', DefaultModel: '{kvp.Value.DefaultModel}', Enabled: {kvp.Value.Enabled}");
            index++;
        }
        
        // ASSERTION: Provider config dictionary should not be null
        Assertions.AssertNotNull(_workingAppConfig.Providers, "_workingAppConfig.Providers");
        
        _providers.Clear();
        index = 0;
        foreach (var kvp in _workingAppConfig.Providers)
        {
            // Skip empty provider keys - they indicate a config issue
            if (string.IsNullOrWhiteSpace(kvp.Key))
            {
                AutomatonDebug.LogError($"[SettingsDialog.BuildProviders] SKIPPING provider with EMPTY or NULL key at index {index}");
                index++;
                continue;
            }
            
            // CRITICAL DEBUG: Log the raw values from config BEFORE creating draft
            AutomatonDebug.Log($"[SettingsDialog.BuildProviders] RAW VALUES for '{kvp.Key}':");
            AutomatonDebug.Log($"  - kvp.Key: '{kvp.Key}' (IsNullOrEmpty={string.IsNullOrWhiteSpace(kvp.Key)})");
            AutomatonDebug.Log($"  - kvp.Value.Type: '{kvp.Value.Type}' (IsNullOrEmpty={string.IsNullOrEmpty(kvp.Value.Type)})");
            AutomatonDebug.Log($"  - kvp.Value.ApiKey: '{kvp.Value.ApiKey?.Length ?? -1} chars' (IsNullOrEmpty={string.IsNullOrEmpty(kvp.Value.ApiKey)})");
            AutomatonDebug.Log($"  - kvp.Value.BaseUrl: '{kvp.Value.BaseUrl}' (IsNullOrEmpty={string.IsNullOrEmpty(kvp.Value.BaseUrl)})");
            AutomatonDebug.Log($"  - kvp.Value.DefaultModel: '{kvp.Value.DefaultModel}' (IsNullOrEmpty={string.IsNullOrEmpty(kvp.Value.DefaultModel)})");
            AutomatonDebug.Log($"  - kvp.Value.MaxContextTokens: {kvp.Value.MaxContextTokens}");
            AutomatonDebug.Log($"  - kvp.Value.Enabled: {kvp.Value.Enabled}");
            
            var draft = new ProviderDraft
            {
                Name = kvp.Key,
                Type = kvp.Value.Type ?? "openai-compatible",
                ApiKey = kvp.Value.ApiKey ?? "",
                BaseUrl = kvp.Value.BaseUrl ?? "",
                Model = kvp.Value.DefaultModel ?? "",
                MaxContextTokens = kvp.Value.MaxContextTokens ?? 0,
                IsEnabled = kvp.Value.Enabled,
                IsDefault = kvp.Key == _workingAppConfig.DefaultProvider
            };
            
            // CRITICAL DEBUG: Log the draft values AFTER creating
            AutomatonDebug.Log($"[SettingsDialog.BuildProviders] DRAFT for '{draft.Name}':");
            AutomatonDebug.Log($"  - Name: '{draft.Name}'");
            AutomatonDebug.Log($"  - Type: '{draft.Type}'");
            AutomatonDebug.Log($"  - ApiKey: '{draft.ApiKey?.Length ?? -1} chars'");
            AutomatonDebug.Log($"  - BaseUrl: '{draft.BaseUrl}'");
            AutomatonDebug.Log($"  - Model: '{draft.Model}'");
            AutomatonDebug.Log($"  - MaxContextTokens: {draft.MaxContextTokens}");
            AutomatonDebug.Log($"  - IsEnabled: {draft.IsEnabled}");
            AutomatonDebug.Log($"  - IsDefault: {draft.IsDefault}");
            
            // ASSERTION: Verify draft has required data
            Assertions.AssertNotNull(draft, $"draft for {kvp.Key}");
            Assertions.AssertNotNullOrEmpty(draft.Name, $"draft.Name for {kvp.Key}");
            
            // ASSERTION: Warn if critical fields are empty (for debugging)
            if (string.IsNullOrEmpty(draft.Type))
            {
                AutomatonDebug.LogError($"[SettingsDialog.BuildProviders] WARNING: Provider '{kvp.Key}' has empty Type field");
            }
            if (string.IsNullOrEmpty(draft.Model) && !string.IsNullOrEmpty(kvp.Key))
            {
                AutomatonDebug.LogError($"[SettingsDialog.BuildProviders] WARNING: Provider '{kvp.Key}' has empty Model field");
            }
            
            AutomatonDebug.Log($"[SettingsDialog.BuildProviders] Created draft for {kvp.Key}: Name={draft.Name}, Model={draft.Model}, MaxContextTokens={draft.MaxContextTokens}");
            _providers.Add(draft);
            AutomatonDebug.Log($"[SettingsDialog.BuildProviders] _providers.Count={_providers.Count}, _providers[{_providers.Count-1}].Name='{_providers[_providers.Count-1].Name}', Model='{_providers[_providers.Count-1].Model}', MaxContextTokens={_providers[_providers.Count-1].MaxContextTokens}");
            index++;
        }
        AutomatonDebug.Log($"[SettingsDialog.BuildProviders] Final: Created {_providers.Count} provider drafts");
        for (int i = 0; i < _providers.Count; i++)
        {
            AutomatonDebug.Log($"[SettingsDialog.BuildProviders] Final _providers[{i}].Name='{_providers[i].Name}', Model='{_providers[i].Model}', MaxContextTokens={_providers[i].MaxContextTokens}");
        }

        if (_providers.Count == 0)
        {
            var defaultDraft = new ProviderDraft
            {
                Name = "default",
                Type = "openai-compatible",
                IsDefault = true
            };
            _providers.Add(defaultDraft);
        }
    }

    private void LoadProviderList()
    {
        if (_providerListView == null) return;

        AutomatonDebug.Log($"[SettingsDialog.LoadProviderList] Before SetSource: _providers.Count={_providers.Count}");
        for (int i = 0; i < _providers.Count; i++)
        {
            AutomatonDebug.Log($"[SettingsDialog.LoadProviderList] Before SetSource _providers[{i}].Name={_providers[i].Name}, Model={_providers[i].Model}, MaxContextTokens={_providers[i].MaxContextTokens}");
        }

        var names = _providers.Select(p => p.IsDefault ? $"{p.Name} *" : p.Name).ToList();
        AutomatonDebug.Log($"[SettingsDialog.LoadProviderList] About to call SetSource");
        _providerListView.SetSource(names);
        AutomatonDebug.Log($"[SettingsDialog.LoadProviderList] After SetSource: _providers.Count={_providers.Count}");
        for (int i = 0; i < _providers.Count; i++)
        {
            AutomatonDebug.Log($"[SettingsDialog.LoadProviderList] After SetSource _providers[{i}].Name={_providers[i].Name}, Model={_providers[i].Model}, MaxContextTokens={_providers[i].MaxContextTokens}");
        }

        if (_providers.Count > 0)
        {
            _selectedProviderIndex = -1;
            AutomatonDebug.Log($"[SettingsDialog.LoadProviderList] About to set SelectedItem=0");
            _providerListView.SelectedItem = 0;
            AutomatonDebug.Log($"[SettingsDialog.LoadProviderList] After setting SelectedItem=0: _providers.Count={_providers.Count}");
            for (int i = 0; i < _providers.Count; i++)
            {
                AutomatonDebug.Log($"[SettingsDialog.LoadProviderList] After SelectedItem _providers[{i}].Name={_providers[i].Name}, Model={_providers[i].Model}, MaxContextTokens={_providers[i].MaxContextTokens}");
            }
            _selectedProviderIndex = 0;
            AutomatonDebug.Log($"[SettingsDialog.LoadProviderList] About to call LoadProviderIntoEditor(0)");
            LoadProviderIntoEditor(0);
        }
    }

    private void LoadProviderIntoEditor(int index)
    {
        // ASSERTION: Index must be in valid range
        Assertions.AssertInRange(index, 0, _providers.Count - 1, "index");
        
        // ASSERTION: Provider at index must exist
        var provider = _providers[index];
        Assertions.AssertNotNull(provider, $"_providers[{index}]");
        
        // ASSERTION: All UI fields must be initialized
        Assertions.AssertNotNull(_providerNameField, "_providerNameField");
        Assertions.AssertNotNull(_providerTypeField, "_providerTypeField");
        Assertions.AssertNotNull(_providerApiKeyField, "_providerApiKeyField");
        Assertions.AssertNotNull(_providerBaseUrlField, "_providerBaseUrlField");
        Assertions.AssertNotNull(_providerModelField, "_providerModelField");
        Assertions.AssertNotNull(_providerMaxContextField, "_providerMaxContextField");
        Assertions.AssertNotNull(_providerEnabledCheckBox, "_providerEnabledCheckBox");
        Assertions.AssertNotNull(_providerDefaultCheckBox, "_providerDefaultCheckBox");
        
        AutomatonDebug.Log($"[SettingsDialog.LoadProviderIntoEditor] _providers.Count={_providers.Count}, index={index}");
        for (int i = 0; i < _providers.Count; i++)
        {
            AutomatonDebug.Log($"[SettingsDialog.LoadProviderIntoEditor] _providers[{i}].Name={_providers[i].Name}, Model={_providers[i].Model}, MaxContextTokens={_providers[i].MaxContextTokens}");
        }
        
        AutomatonDebug.Log($"[SettingsDialog.LoadProviderIntoEditor] Selected provider: Name={provider.Name}, Type={provider.Type}, Model={provider.Model}, MaxContextTokens={provider.MaxContextTokens}");
        
        // SAFETY: If provider name is empty, use a placeholder name
        // This prevents crashes from config files with empty provider keys
        string displayName = !string.IsNullOrEmpty(provider.Name) ? provider.Name : $"Provider-{index}";
        
        // ASSERTION: Warn if critical fields are empty (for debugging)
        if (string.IsNullOrEmpty(provider.Type))
        {
            AutomatonDebug.LogError($"[SettingsDialog.LoadProviderIntoEditor] WARNING: Provider '{displayName}' has empty Type field");
        }
        if (string.IsNullOrEmpty(provider.Model) && !string.IsNullOrEmpty(displayName))
        {
            AutomatonDebug.LogError($"[SettingsDialog.LoadProviderIntoEditor] WARNING: Provider '{displayName}' has empty Model field");
        }
        
        _providerNameField!.Text = displayName ?? "";
        _providerTypeField!.Text = provider.Type ?? "";
        _providerApiKeyField!.Text = provider.ApiKey ?? "";
        _providerBaseUrlField!.Text = provider.BaseUrl ?? "";
        _providerModelField!.Text = provider.Model ?? "";
        _providerMaxContextField!.Text = provider.MaxContextTokens > 0 ? provider.MaxContextTokens.ToString() : "";
        _providerEnabledCheckBox!.Checked = provider.IsEnabled;
        _providerDefaultCheckBox!.Checked = provider.IsDefault;
        AutomatonDebug.Log($"[SettingsDialog.LoadProviderIntoEditor] Loaded provider into editor");
    }

    private void AddProvider()
    {
        // Save current edits first
        PullSelectedProviderEdits();

        var providerKey = $"provider-{_providers.Count + 1}";
        while (_providers.Any(provider => string.Equals(provider.Name, providerKey, StringComparison.OrdinalIgnoreCase)))
        {
            providerKey = $"provider-{Random.Shared.Next(1000, 9999)}";
        }

        _providers.Add(new ProviderDraft
        {
            Name = providerKey,
            Type = "openai-compatible",
            IsEnabled = true,
            IsDefault = _providers.Count == 0
        });

        LoadProviderList();
        _selectedProviderIndex = _providers.Count - 1;
        _providerListView!.SelectedItem = _selectedProviderIndex;
        LoadProviderIntoEditor(_selectedProviderIndex);
        _providerStatusLabel!.Text = $"Added provider '{providerKey}'.";
    }

    private void DeleteSelectedProvider()
    {
        if (_selectedProviderIndex < 0 || _selectedProviderIndex >= _providers.Count) return;

        var removedWasDefault = _providers[_selectedProviderIndex].IsDefault;
        var removedName = _providers[_selectedProviderIndex].Name;
        _providers.RemoveAt(_selectedProviderIndex);

        if (removedWasDefault && _providers.Count > 0)
        {
            _providers[0].IsDefault = true;
        }

        if (_providers.Count > 0)
        {
            _selectedProviderIndex = Math.Min(_selectedProviderIndex, _providers.Count - 1);
        }
        else
        {
            // Add a new empty provider if list is empty
            _providers.Add(new ProviderDraft
            {
                Name = "default",
                Type = "openai-compatible",
                IsEnabled = true,
                IsDefault = true
            });
            _selectedProviderIndex = 0;
        }

        LoadProviderList();
        _providerListView!.SelectedItem = _selectedProviderIndex;
        LoadProviderIntoEditor(_selectedProviderIndex);
        _providerStatusLabel!.Text = $"Deleted provider '{removedName}'.";
    }

    private void MoveSelectedProvider(int offset)
    {
        var index = _selectedProviderIndex;
        var newIndex = index + offset;
        if (index < 0 || newIndex < 0 || newIndex >= _providers.Count)
        {
            return;
        }

        PullSelectedProviderEdits();
        (_providers[index], _providers[newIndex]) = (_providers[newIndex], _providers[index]);
        LoadProviderList();
        _providerListView!.SelectedItem = newIndex;
        LoadProviderIntoEditor(newIndex);
        _providerStatusLabel!.Text = $"Moved provider to position {newIndex + 1}.";
    }

    private void PullSelectedProviderEdits()
    {
        // ASSERTION: Index must be in valid range
        Assertions.AssertInRange(_selectedProviderIndex, 0, _providers.Count - 1, "_selectedProviderIndex");
        
        var provider = _providers[_selectedProviderIndex];
        Assertions.AssertNotNull(provider, $"_providers[{_selectedProviderIndex}]");
        
        // ASSERTION: All UI fields must be initialized before reading
        Assertions.AssertNotNull(_providerNameField, "_providerNameField");
        Assertions.AssertNotNull(_providerTypeField, "_providerTypeField");
        Assertions.AssertNotNull(_providerApiKeyField, "_providerApiKeyField");
        Assertions.AssertNotNull(_providerBaseUrlField, "_providerBaseUrlField");
        Assertions.AssertNotNull(_providerModelField, "_providerModelField");
        Assertions.AssertNotNull(_providerMaxContextField, "_providerMaxContextField");
        Assertions.AssertNotNull(_providerEnabledCheckBox, "_providerEnabledCheckBox");
        Assertions.AssertNotNull(_providerDefaultCheckBox, "_providerDefaultCheckBox");
        
        provider.Name = _providerNameField!.Text?.ToString() ?? provider.Name ?? "";
        provider.Type = _providerTypeField!.Text?.ToString() ?? provider.Type ?? "";
        provider.ApiKey = _providerApiKeyField!.Text?.ToString() ?? provider.ApiKey ?? "";
        provider.BaseUrl = _providerBaseUrlField!.Text?.ToString() ?? provider.BaseUrl ?? "";
        provider.Model = _providerModelField!.Text?.ToString() ?? provider.Model ?? "";

        if (int.TryParse(_providerMaxContextField!.Text?.ToString(), out var maxCtx))
        {
            provider.MaxContextTokens = maxCtx;
        }

        provider.IsEnabled = _providerEnabledCheckBox!.Checked == true;
        provider.IsDefault = _providerDefaultCheckBox!.Checked == true;
    }

    private void SaveProvider()
    {
        if (_selectedProviderIndex < 0 || _selectedProviderIndex >= _providers.Count) return;

        PullSelectedProviderEdits();

        // Update config
        var existingProviders = _workingAppConfig.Providers.ToDictionary(kvp => kvp.Key, kvp => kvp.Value);
        _workingAppConfig.Providers.Clear();
        foreach (var p in _providers)
        {
            if (string.IsNullOrWhiteSpace(p.Name)) continue;

            existingProviders.TryGetValue(p.Name, out var existingProvider);
            _workingAppConfig.Providers[p.Name] = new ProviderConfig
            {
                Type = p.Type,
                ApiKey = p.ApiKey,
                BaseUrl = p.BaseUrl,
                DefaultModel = p.Model,
                MaxContextTokens = p.MaxContextTokens > 0 ? p.MaxContextTokens : null,
                // Not editable in this dialog; carried across so saving here does not
                // silently drop a value set in the desktop settings screen.
                MaxOutputTokens = existingProvider?.MaxOutputTokens,
                ReasoningEffortLevels = existingProvider?.ReasoningEffortLevels,
                Enabled = p.IsEnabled,
                RequestParameters = existingProvider?.RequestParameters ?? new()
            };

            if (p.IsDefault)
            {
                _workingAppConfig.DefaultProvider = p.Name;
            }
        }
    }

    private void LoadRemoteSettings()
    {
        if (_remoteModeRadioGroup == null) return;

        _remoteModeRadioGroup.SelectedItem = (int)_workingConnectionConfig.Mode;
        _remoteListenPortField!.Text = _workingConnectionConfig.Master.ListenPort.ToString();
        _remoteServerField!.Text = _workingConnectionConfig.Slave.Server ?? "";
        _remoteServerPortField!.Text = _workingConnectionConfig.Slave.Port.ToString();
        _remoteSharedKeyField!.Text = _workingConnectionConfig.Auth.SharedKey ?? "";

        UpdateRemoteUiState();
    }

    private void UpdateRemoteUiState()
    {
        if (_remoteModeRadioGroup == null) return;

        var mode = (ConnectionMode)_remoteModeRadioGroup.SelectedItem;
        var isMaster = mode == ConnectionMode.Master;
        var isSlave = mode == ConnectionMode.Slave;

        _remoteListenPortField!.Enabled = isMaster;
        _remoteServerField!.Enabled = isSlave;
        _remoteServerPortField!.Enabled = isSlave;
    }

    private void SaveRemoteSettings()
    {
        if (_remoteModeRadioGroup == null) return;

        _workingConnectionConfig.Mode = (ConnectionMode)_remoteModeRadioGroup.SelectedItem;

        if (int.TryParse(_remoteListenPortField?.Text?.ToString(), out var listenPort))
        {
            _workingConnectionConfig.Master.ListenPort = listenPort;
        }

        _workingConnectionConfig.Slave.Server = _remoteServerField?.Text?.ToString();
        if (int.TryParse(_remoteServerPortField?.Text?.ToString(), out var serverPort))
        {
            _workingConnectionConfig.Slave.Port = serverPort;
        }

        _workingConnectionConfig.Auth.SharedKey = _remoteSharedKeyField?.Text?.ToString();

        var modeDesc = _workingConnectionConfig.Mode switch
        {
            ConnectionMode.None => "Disabled",
            ConnectionMode.Master => $"Master (port {_workingConnectionConfig.Master.ListenPort})",
            ConnectionMode.Slave => $"Slave ({_workingConnectionConfig.Slave.Server}:{_workingConnectionConfig.Slave.Port})",
            _ => "Unknown"
        };

        _remoteStatusLabel!.Text = $"Mode: {modeDesc}";
    }

    private void LoadSyslogSettings()
    {
        if (_syslogEnabledCheckBox == null) return;

        _syslogEnabledCheckBox.Checked = _workingSyslogConfig.SyslogEnabled;
        _syslogServerIpField!.Text = _workingSyslogConfig.SyslogServerIp ?? "";
        _syslogServerPortField!.Text = _workingSyslogConfig.SyslogServerPort > 0 ? _workingSyslogConfig.SyslogServerPort.ToString() : "514";

        var severityIndex = _workingSyslogConfig.SyslogMinimumSeverity switch
        {
            "Debug" => 0,
            "Info" => 1,
            "Warn" => 2,
            "Error" => 3,
            _ => 0
        };
        _syslogSeverityRadioGroup!.SelectedItem = severityIndex;

        _syslogAsyncCheckBox!.Checked = _workingSyslogConfig.SyslogAsyncLogging;
        _syslogTimestampCheckBox!.Checked = _workingSyslogConfig.SyslogIncludeTimestamp;
        _syslogSeverityCheckBox!.Checked = _workingSyslogConfig.SyslogIncludeSeverity;
        _syslogHostnameCheckBox!.Checked = _workingSyslogConfig.SyslogIncludeHostname;
        _syslogThreadIdCheckBox!.Checked = _workingSyslogConfig.SyslogIncludeThreadId;

        UpdateSyslogUiState();
    }

    private void UpdateSyslogUiState()
    {
        var enabled = _syslogEnabledCheckBox?.Checked ?? false;
        _syslogServerIpField!.Enabled = enabled;
        _syslogServerPortField!.Enabled = enabled;
        _syslogSeverityRadioGroup!.Enabled = enabled;
        _syslogAsyncCheckBox!.Enabled = enabled;
        _syslogTimestampCheckBox!.Enabled = enabled;
        _syslogSeverityCheckBox!.Enabled = enabled;
        _syslogHostnameCheckBox!.Enabled = enabled;
        _syslogThreadIdCheckBox!.Enabled = enabled;
    }

    private void SaveSyslogSettings()
    {
        if (_syslogEnabledCheckBox == null) return;

        _workingSyslogConfig.SyslogEnabled = _syslogEnabledCheckBox.Checked;
        _workingSyslogConfig.SyslogServerIp = _syslogServerIpField?.Text?.ToString();
        if (int.TryParse(_syslogServerPortField?.Text?.ToString(), out var port))
        {
            _workingSyslogConfig.SyslogServerPort = port;
        }

        var severities = new[] { "Debug", "Info", "Warn", "Error" };
        var severityIndex = _syslogSeverityRadioGroup?.SelectedItem ?? 0;
        _workingSyslogConfig.SyslogMinimumSeverity = severityIndex >= 0 && severityIndex < severities.Length
            ? severities[severityIndex]
            : "Info";

        _workingSyslogConfig.SyslogAsyncLogging = _syslogAsyncCheckBox?.Checked ?? true;
        _workingSyslogConfig.SyslogIncludeTimestamp = _syslogTimestampCheckBox?.Checked ?? true;
        _workingSyslogConfig.SyslogIncludeSeverity = _syslogSeverityCheckBox?.Checked ?? true;
        _workingSyslogConfig.SyslogIncludeHostname = _syslogHostnameCheckBox?.Checked ?? true;
        _workingSyslogConfig.SyslogIncludeThreadId = _syslogThreadIdCheckBox?.Checked ?? true;

        _syslogStatusLabel!.Text = _workingSyslogConfig.SyslogEnabled
            ? $"Logging to {_workingSyslogConfig.SyslogServerIp}:{_workingSyslogConfig.SyslogServerPort}"
            : "Syslog disabled";
    }

    private void SaveAndClose()
    {
        SaveProvider();
        SaveRemoteSettings();
        SaveSyslogSettings();
        SaveDeviceSettings();

        _saved = true;
        _mainStatusLabel!.Text = "Settings saved. Restart may be required for all changes to take effect.";
        Result = new SettingsDialogResult(true, _workingAppConfig, _workingConnectionConfig, _workingSyslogConfig, _workingDeviceIdentity);
        Closed?.Invoke();
    }

    private void LoadDeviceSettings()
    {
        if (_workingDeviceIdentity == null)
        {
            _deviceNameField!.Text = string.Empty;
            _deviceIdLabel!.Text = "Device id: unknown";
            _devicePlatformLabel!.Text = string.Empty;
            _deviceOverrideNote!.Text = string.Empty;
            return;
        }

        _deviceNameField!.Text = _workingDeviceIdentity.DeviceName ?? string.Empty;
        _deviceNameField.ReadOnly = DeviceIdentityService.HasIdentityOverride;
        _deviceIdLabel!.Text = $"Device id: {_workingDeviceIdentity.DeviceId}";
        _devicePlatformLabel!.Text = $"Platform: {_workingDeviceIdentity.Platform}";
        _deviceOverrideNote!.Text = DeviceIdentityService.HasIdentityOverride
            ? "Note: running with an ephemeral identity (AUTOMATON_DEVICE_NAME) — the name is not persisted."
            : "This name is what peers see for this device.";
    }

    private void SaveDeviceSettings()
    {
        if (_workingDeviceIdentity == null || _deviceNameField == null || DeviceIdentityService.HasIdentityOverride)
        {
            return;
        }

        var newName = _deviceNameField.Text?.ToString()?.Trim();
        if (string.IsNullOrWhiteSpace(newName))
        {
            newName = new DeviceIdentityService().CreateDefault().DeviceName;
        }

        _workingDeviceIdentity.DeviceName = newName;
    }

    private static DeviceIdentity? CloneDeviceIdentity(DeviceIdentity? identity)
    {
        if (identity == null)
        {
            return null;
        }

        return new DeviceIdentity
        {
            DeviceId = identity.DeviceId,
            DeviceName = identity.DeviceName,
            Platform = identity.Platform
        };
    }

    private static AppConfig CloneAppConfig(AppConfig config)
    {
        return new AppConfig
        {
            EnableDirectorFullToolAccess = config.EnableDirectorFullToolAccess,
            Theme = config.Theme,
            DefaultProvider = config.DefaultProvider,
            Llm = config.Llm,
            Providers = config.Providers.ToDictionary(kvp => kvp.Key, kvp => new ProviderConfig
            {
                Type = kvp.Value.Type,
                ApiKey = kvp.Value.ApiKey,
                BaseUrl = kvp.Value.BaseUrl,
                DefaultModel = kvp.Value.DefaultModel,
                MaxContextTokens = kvp.Value.MaxContextTokens,
                Enabled = kvp.Value.Enabled,
                RequestParameters = kvp.Value.RequestParameters.ToDictionary(param => param.Key, param => param.Value)
            })
        };
    }

    private static ConnectionConfig CloneConnectionConfig(ConnectionConfig config)
    {
        return new ConnectionConfig
        {
            Mode = config.Mode,
            Auth = new SharedAuthSettings
            {
                SharedKey = config.Auth.SharedKey
            },
            Master = new MasterConnectionSettings
            {
                ListenPort = config.Master.ListenPort,
                CertificateThumbprint = config.Master.CertificateThumbprint,
                CertificatePath = config.Master.CertificatePath
            },
            Slave = new SlaveConnectionSettings
            {
                Server = config.Slave.Server,
                Port = config.Slave.Port
            }
        };
    }

    private static SyslogConfig CloneSyslogConfig(SyslogConfig settings)
    {
        return new SyslogConfig
        {
            SyslogEnabled = settings.SyslogEnabled,
            SyslogServerIp = settings.SyslogServerIp,
            SyslogServerPort = settings.SyslogServerPort,
            SyslogMinimumSeverity = settings.SyslogMinimumSeverity,
            SyslogAsyncLogging = settings.SyslogAsyncLogging,
            SyslogIncludeTimestamp = settings.SyslogIncludeTimestamp,
            SyslogIncludeSeverity = settings.SyslogIncludeSeverity,
            SyslogIncludeHostname = settings.SyslogIncludeHostname,
            SyslogIncludeThreadId = settings.SyslogIncludeThreadId
        };
    }

    private class ProviderDraft
    {
        public string? Name { get; set; }
        public string? Type { get; set; }
        public string? ApiKey { get; set; }
        public string? BaseUrl { get; set; }
        public string? Model { get; set; }
        public int MaxContextTokens { get; set; }
        public bool IsEnabled { get; set; } = true;
        public bool IsDefault { get; set; }
    }
}

public sealed record SettingsDialogResult(
    bool Saved,
    AppConfig? Config,
    ConnectionConfig? ConnectionConfig,
    SyslogConfig? SyslogConfig,
    DeviceIdentity? DeviceIdentity = null);
