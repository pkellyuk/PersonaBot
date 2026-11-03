using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia;
using Avalonia.Styling;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.UI.Models;
using Automaton.UI.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SyslogSeverity = Automaton.Core.Services.Syslog.Severity;

namespace Automaton.UI.ViewModels;

public partial class ProviderItem : ObservableObject
{
    [ObservableProperty]
    private string _key = string.Empty;

    [ObservableProperty]
    private string _name = string.Empty;

    [ObservableProperty]
    private string _type = "openai-compatible";

    [ObservableProperty]
    private string _apiKey = string.Empty;

    [ObservableProperty]
    private string _baseUrl = string.Empty;

    [ObservableProperty]
    private string _defaultModel = string.Empty;

    [ObservableProperty]
    private bool _isEnabled = true;

    [ObservableProperty]
    private bool _isDefault;

    [ObservableProperty]
    private int? _maxContextTokens;

    [ObservableProperty]
    private int? _maxOutputTokens;

    /// <summary>Comma separated, e.g. "none, low, high, max". Blank uses the default ladder.</summary>
    [ObservableProperty]
    private string _reasoningEffortLevels = string.Empty;

    /// <summary>Predict the next reply after each turn (SUGGESTREPLY.md). One extra request per reply.</summary>
    [ObservableProperty]
    private bool _suggestReplies;

    /// <summary>A hosted model: its chats may start background workers (ProviderConfig.IsCloud).</summary>
    [ObservableProperty]
    private bool _isCloud;

    public ObservableCollection<ProviderRequestParameterItem> RequestParameters { get; } = new();

    // Reference to notify ViewModel of changes
    public Action<ProviderItem>? OnPropertyChange { get; set; }

    // Override OnPropertyChanged to notify ViewModel and sync Key with Name
    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        
        // When Name changes, also update the Key so it persists
        if (e.PropertyName == nameof(Name) && !string.IsNullOrWhiteSpace(Name))
        {
            Key = Name;
        }
        
        OnPropertyChange?.Invoke(this);
    }
}

public partial class ProviderRequestParameterItem : ObservableObject
{
    public static IReadOnlyList<string> ValueTypes { get; } = ["string", "number", "boolean", "json"];
    public IReadOnlyList<string> AvailableValueTypes => ValueTypes;

    [ObservableProperty]
    private string _name = string.Empty;

    [ObservableProperty]
    private string _valueType = "string";

    [ObservableProperty]
    private string _value = string.Empty;

    public Action<ProviderRequestParameterItem>? OnPropertyChange { get; set; }

    public JsonElement ToJsonElement()
    {
        var json = ValueType switch
        {
            "string" => JsonSerializer.Serialize(Value ?? string.Empty),
            "number" => NormalizeNumber(Value),
            "boolean" => NormalizeBoolean(Value),
            "json" => string.IsNullOrWhiteSpace(Value) ? "null" : Value,
            _ => JsonSerializer.Serialize(Value ?? string.Empty)
        };

        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        OnPropertyChange?.Invoke(this);
    }

    private static string NormalizeNumber(string value)
    {
        if (!double.TryParse(
                value,
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture,
                out _))
        {
            throw new FormatException("Expected a number");
        }

        return value.Trim();
    }

    private static string NormalizeBoolean(string value)
    {
        if (!bool.TryParse(value, out var result))
        {
            throw new FormatException("Expected true or false");
        }

        return result ? "true" : "false";
    }
}

public sealed record RoleInvocationOption(string Key, string Label)
{
    public override string ToString() => Label;
}

public partial class RoleItem : ObservableObject
{
    [ObservableProperty]
    private string _key = string.Empty;

    [ObservableProperty]
    private string _name = string.Empty;

    [ObservableProperty]
    private string _description = string.Empty;

    [ObservableProperty]
    private string _systemPrompt = string.Empty;

    [ObservableProperty]
    private RoleInvocationOption? _invocationOption;

    [ObservableProperty]
    private bool _isEnabled = true;

    /// <summary>A provider key, or <see cref="SettingsViewModel.RoleSameAsChatChoice"/>.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOwnModel))]
    private string _providerChoice = SettingsViewModel.RoleSameAsChatChoice;

    /// <summary>The model id on the role's own provider; blank for that provider's default.</summary>
    [ObservableProperty]
    private string _model = string.Empty;

    /// <summary>The key this role was saved under, so a rename can still find what was saved with it.</summary>
    public string? LoadedKey { get; init; }

    public bool HasOwnModel => !string.Equals(ProviderChoice, SettingsViewModel.RoleSameAsChatChoice, StringComparison.Ordinal);

    public Action<RoleItem>? OnPropertyChange { get; set; }

    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);

        if (e.PropertyName == nameof(Name) && !string.IsNullOrWhiteSpace(Name))
        {
            Key = Name.Trim();
        }

        OnPropertyChange?.Invoke(this);
    }
}


