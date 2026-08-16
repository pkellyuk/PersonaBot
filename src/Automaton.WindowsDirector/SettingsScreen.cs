using Automaton.Core.Director;
using Automaton.Core.Services;
using Automaton.Core.Voice;

namespace Automaton.WindowsDirector;

/// <summary>What a settings row is, which decides how it is edited and how it is drawn.</summary>
public enum SettingsFieldKind
{
    /// <summary>Free text.</summary>
    Text,

    /// <summary>Free text, shown as dots. The shared key is the only one.</summary>
    Secret,

    /// <summary>Digits only.</summary>
    Number,

    /// <summary>On or off, flipped with Space.</summary>
    Toggle,

    /// <summary>One of a list, stepped with the arrow keys.</summary>
    Choice
}

/// <summary>One row on the settings screen.</summary>
public sealed class SettingsField
{
    public required string Label { get; init; }
    public required SettingsFieldKind Kind { get; init; }

    /// <summary>The current value, as it should be displayed.</summary>
    public required Func<string> Read { get; init; }

    /// <summary>Applies an edited value. Text, Secret and Number rows only.</summary>
    public Action<string>? Commit { get; init; }

    /// <summary>Flips a Toggle row.</summary>
    public Action? Flip { get; init; }

    /// <summary>Steps a Choice row by +1 or -1.</summary>
    public Action<int>? Step { get; init; }

    /// <summary>A line under the row explaining what it is for, when that is not obvious.</summary>
    public string? Hint { get; init; }

    /// <summary>True when changing this row means the connection has to be rebuilt.</summary>
    public bool AffectsConnection { get; init; }

    public bool IsEditable => Kind is SettingsFieldKind.Text or SettingsFieldKind.Secret or SettingsFieldKind.Number;
}

/// <summary>
/// The settings screen's model: the rows, which one has focus, and the edit in progress.
///
/// Deliberately separate from drawing and from key codes. What it exposes is "move down",
/// "type a character", "flip this" - so the rules about what may be edited and when a
/// change is written back are in one place and are checkable without a window.
///
/// Values are committed as focus leaves a row, or when the screen closes. That is why the
/// screen owns a <see cref="TextComposer"/> rather than writing every keystroke straight
/// through to the settings file: typing "8443" one digit at a time would otherwise write
/// the file four times and briefly set the port to 8, then 84, then 844.
/// </summary>
public sealed class SettingsScreen
{
    private readonly WindowsDirectorSettings _settings;
    private readonly List<SettingsField> _fields = [];
    private readonly TextComposer _editor = new();
    private readonly Func<IReadOnlyList<(int Index, string Name)>> _inputDevices;

    private int _focus;
    private bool _editing;

    /// <summary>Set when a committed change means the connection must be rebuilt.</summary>
    public bool ConnectionSettingsChanged { get; private set; }

    /// <summary>Set when a committed change means the wake listener must be reconfigured.</summary>
    public bool WakeSettingsChanged { get; private set; }

    public SettingsScreen(
        WindowsDirectorSettings settings,
        Func<IReadOnlyList<(int Index, string Name)>> inputDevices)
    {
        AutomatonDebug.LogInfo("SettingsScreen: Constructor entry");

        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _inputDevices = inputDevices ?? throw new ArgumentNullException(nameof(inputDevices));

        BuildFields();
        LoadFocusedIntoEditor();

        AutomatonDebug.LogInfo($"SettingsScreen: Constructor exit - {_fields.Count} field(s)");
    }

    public IReadOnlyList<SettingsField> Fields => _fields;

    public int Focus => _focus;

    /// <summary>True while the focused row is being typed into.</summary>
    public bool IsEditing => _editing;

    /// <summary>Where the settings live, shown at the foot of the screen.</summary>
    public string FilePath => _settings.FilePath;

    /// <summary>
    /// What to draw for a row: the edit in progress for the focused row, the stored value
    /// for the rest. Secrets are dotted at the point of display so the real value is never
    /// put on screen.
    /// </summary>
    public string DisplayValue(int index)
    {
        if (index < 0 || index >= _fields.Count)
        {
            return string.Empty;
        }

        var field = _fields[index];
        var value = _editing && index == _focus ? _editor.Text : field.Read();

        return field.Kind == SettingsFieldKind.Secret ? new string('•', value.Length) : value;
    }

    public void MoveDown() => MoveFocus(1);

    public void MoveUp() => MoveFocus(-1);

    private void MoveFocus(int delta)
    {
        // Leaving a row is what writes it. Committing on every keystroke would rewrite the
        // settings file per character and briefly store half-typed values.
        CommitFocused();

        _focus = (_focus + delta + _fields.Count) % _fields.Count;
        LoadFocusedIntoEditor();
    }

    /// <summary>A typed character. Ignored on rows that are not text.</summary>
    public void Type(char character)
    {
        var field = _fields[_focus];
        if (!field.IsEditable)
        {
            return;
        }

        // A port with letters in it is not a port. Rejecting the keystroke is clearer than
        // accepting it and silently discarding the value at commit.
        if (field.Kind == SettingsFieldKind.Number && !char.IsDigit(character))
        {
            return;
        }

        _editing = true;
        _editor.Insert(character);
    }

    public void Backspace()
    {
        if (!_fields[_focus].IsEditable)
        {
            return;
        }

        _editing = true;
        _editor.Backspace();
    }

    /// <summary>Space on a toggle, and the only thing Space does here.</summary>
    public void FlipFocused()
    {
        var field = _fields[_focus];
        if (field.Kind != SettingsFieldKind.Toggle || field.Flip == null)
        {
            return;
        }

        field.Flip();
        Note(field);

        AutomatonDebug.LogInfo($"SettingsScreen.FlipFocused: '{field.Label}' is now {field.Read()}");
    }

    /// <summary>Left and right on a choice row.</summary>
    public void StepFocused(int delta)
    {
        var field = _fields[_focus];
        if (field.Kind != SettingsFieldKind.Choice || field.Step == null)
        {
            return;
        }

        field.Step(delta);
        Note(field);

        AutomatonDebug.LogInfo($"SettingsScreen.StepFocused: '{field.Label}' is now {field.Read()}");
    }

    /// <summary>Writes the row being edited, if any. Called on close as well as on move.</summary>
    public void CommitFocused()
    {
        if (!_editing)
        {
            return;
        }

        var field = _fields[_focus];
        _editing = false;

        if (field.Commit == null)
        {
            return;
        }

        var value = _editor.Text;
        if (string.Equals(value, field.Read(), StringComparison.Ordinal))
        {
            return;
        }

        AutomatonDebug.LogInfo($"SettingsScreen.CommitFocused: writing '{field.Label}'");
        field.Commit(value);
        Note(field);
    }

    private void Note(SettingsField field)
    {
        if (field.AffectsConnection)
        {
            ConnectionSettingsChanged = true;
        }

        if (ReferenceEquals(field, _wakePhraseField) || ReferenceEquals(field, _wakeEnabledField))
        {
            WakeSettingsChanged = true;
        }
    }

    /// <summary>Clears the change flags once the caller has acted on them.</summary>
    public void AcknowledgeChanges()
    {
        ConnectionSettingsChanged = false;
        WakeSettingsChanged = false;
    }

    private void LoadFocusedIntoEditor()
    {
        var field = _fields[_focus];
        _editor.SetText(field.IsEditable ? field.Read() : string.Empty);
        _editing = false;
    }

    private SettingsField? _wakePhraseField;
    private SettingsField? _wakeEnabledField;

    private void BuildFields()
    {
        _fields.Add(new SettingsField
        {
            Label = "Master address",
            Kind = SettingsFieldKind.Text,
            AffectsConnection = true,
            Read = () => _settings.Server,
            Commit = value => _settings.Server = value,
            Hint = "Host name or IP of the machine running the Automaton master."
        });

        _fields.Add(new SettingsField
        {
            Label = "Master port",
            Kind = SettingsFieldKind.Number,
            AffectsConnection = true,
            Read = () => _settings.Port == 0 ? string.Empty : _settings.Port.ToString(),
            Commit = value => _settings.Port = int.TryParse(value, out var port) ? port : 0,
            Hint = "The master's listening port. 8443 unless it was changed."
        });

        _fields.Add(new SettingsField
        {
            Label = "Shared key",
            Kind = SettingsFieldKind.Secret,
            AffectsConnection = true,
            Read = () => _settings.SharedKey,
            Commit = value => _settings.SharedKey = value,
            Hint = "Must match the master's shared key exactly, or the handshake is refused."
        });

        _fields.Add(new SettingsField
        {
            Label = "Device name",
            Kind = SettingsFieldKind.Text,
            AffectsConnection = true,
            Read = () => _settings.DeviceName,
            Commit = value => _settings.DeviceName = value,
            Hint = "How this client appears in the topology."
        });

        _fields.Add(new SettingsField
        {
            Label = "Microphone",
            Kind = SettingsFieldKind.Choice,
            Read = DescribeInputDevice,
            Step = StepInputDevice,
            Hint = "The default recording device is not always the one that works."
        });

        _wakeEnabledField = new SettingsField
        {
            Label = "Wake word",
            Kind = SettingsFieldKind.Toggle,
            Read = () => _settings.WakeWordEnabled ? "On" : "Off",
            Flip = () => _settings.WakeWordEnabled = !_settings.WakeWordEnabled,
            Hint = "Off by default: it holds the microphone open while it listens."
        };
        _fields.Add(_wakeEnabledField);

        _wakePhraseField = new SettingsField
        {
            Label = "Wake phrase",
            Kind = SettingsFieldKind.Text,
            Read = () => _settings.WakePhrase,
            Commit = value => _settings.WakePhrase = value,
            Hint = $"Emptying it restores “{VoiceActivationDefaults.WakePhrase}”."
        };
        _fields.Add(_wakePhraseField);

        _fields.Add(new SettingsField
        {
            Label = "Auto-send",
            Kind = SettingsFieldKind.Toggle,
            Read = () => _settings.AutoSendEnabled ? "On" : "Off",
            Flip = () => _settings.AutoSendEnabled = !_settings.AutoSendEnabled,
            Hint = "Sends the composed message by itself after a pause."
        });

        _fields.Add(new SettingsField
        {
            Label = "Auto-send pause",
            Kind = SettingsFieldKind.Number,
            Read = () => _settings.AutoSendPauseMs.ToString(),
            Commit = value => _settings.AutoSendPauseMs = int.TryParse(value, out var pause)
                ? pause
                : DirectorAutoSend.PauseDefaultMs,
            Hint = $"Milliseconds, between {DirectorAutoSend.PauseMinimumMs} and {DirectorAutoSend.PauseMaximumMs}. " +
                   "Anything outside that is brought inside it."
        });

        _fields.Add(new SettingsField
        {
            Label = "Verbose logging",
            Kind = SettingsFieldKind.Toggle,
            Read = () => _settings.VerboseLogging ? "On" : "Off",
            Flip = () => _settings.VerboseLogging = !_settings.VerboseLogging,
            Hint = "Logs every envelope. Useful when a connection will not come up."
        });
    }

    private string DescribeInputDevice()
    {
        var configured = _settings.InputDeviceIndex;
        foreach (var (index, name) in _inputDevices())
        {
            if (index == configured)
            {
                return index < 0 ? name : $"{index}: {name}";
            }
        }

        // Configured to a device that is no longer present. Saying so beats showing a bare
        // number that looks like a working choice.
        return $"{configured}: not present";
    }

    private void StepInputDevice(int delta)
    {
        var devices = _inputDevices();
        if (devices.Count == 0)
        {
            return;
        }

        var current = 0;
        for (var candidate = 0; candidate < devices.Count; candidate++)
        {
            if (devices[candidate].Index == _settings.InputDeviceIndex)
            {
                current = candidate;
                break;
            }
        }

        var next = (current + delta + devices.Count) % devices.Count;
        _settings.InputDeviceIndex = devices[next].Index;
    }
}
