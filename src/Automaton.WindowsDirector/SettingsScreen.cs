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

    /// <summary>
    /// The cameras Windows can currently see.
    ///
    /// Synchronous like the microphone list, even though WinRT enumerates cameras
    /// asynchronously: the settings screen is redrawn every frame and cannot await
    /// anything. The game refreshes a cached list when the screen opens and this reads it.
    /// </summary>
    private readonly Func<IReadOnlyList<RoomCameraDevice>> _cameras;

    private int _focus;
    private bool _editing;

    /// <summary>Set when a committed change means the connection must be rebuilt.</summary>
    public bool ConnectionSettingsChanged { get; private set; }

    /// <summary>Set when a committed change means the wake listener must be reconfigured.</summary>
    public bool WakeSettingsChanged { get; private set; }

    /// <summary>
    /// Set when a committed change means the room watch must be reconfigured - which for
    /// a camera change means the open capture pipeline has to be torn down, not nudged.
    /// This is defect 5 in WINDOWSDIRECTOR.md applied to a second device: an already-open
    /// camera keeps being the old camera until something closes it.
    /// </summary>
    public bool RoomSettingsChanged { get; private set; }

    public SettingsScreen(
        WindowsDirectorSettings settings,
        Func<IReadOnlyList<(int Index, string Name)>> inputDevices,
        Func<IReadOnlyList<RoomCameraDevice>> cameras)
    {
        AutomatonDebug.LogInfo("SettingsScreen: Constructor entry");

        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _inputDevices = inputDevices ?? throw new ArgumentNullException(nameof(inputDevices));
        _cameras = cameras ?? throw new ArgumentNullException(nameof(cameras));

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

        if (_roomFields.Contains(field))
        {
            RoomSettingsChanged = true;
        }
    }

    /// <summary>Clears the change flags once the caller has acted on them.</summary>
    public void AcknowledgeChanges()
    {
        ConnectionSettingsChanged = false;
        WakeSettingsChanged = false;
        RoomSettingsChanged = false;
    }

    private void LoadFocusedIntoEditor()
    {
        var field = _fields[_focus];
        _editor.SetText(field.IsEditable ? field.Read() : string.Empty);
        _editing = false;
    }

    private SettingsField? _wakePhraseField;
    private SettingsField? _wakeEnabledField;

    /// <summary>
    /// The room-watch rows, so <see cref="Note"/> can recognise one without comparing
    /// labels. A set rather than a chain of reference comparisons because there are six
    /// of them and a seventh should not need a seventh <c>||</c>.
    /// </summary>
    private readonly HashSet<SettingsField> _roomFields = [];

    /// <summary>Adds a room-watch row, and remembers that it is one.</summary>
    private void AddRoomField(SettingsField field)
    {
        if (field == null)
        {
            AutomatonDebug.LogError("SettingsScreen.AddRoomField: field is null");
            return;
        }

        _fields.Add(field);
        _roomFields.Add(field);
    }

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

        AddRoomField(new SettingsField
        {
            Label = "Room camera",
            Kind = SettingsFieldKind.Choice,
            Read = DescribeCamera,
            Step = StepCamera,
            Hint = "Off unless you pick one. The Director watches the room through it."
        });

        AddRoomField(new SettingsField
        {
            Label = "Snapshot every",
            Kind = SettingsFieldKind.Number,
            Read = () => $"{_settings.RoomSnapshotSeconds}s",
            Commit = value => _settings.RoomSnapshotSeconds = int.TryParse(value, out var seconds)
                ? seconds
                : RoomWatchDefaults.SnapshotSecondsDefault,
            Hint = $"Seconds, between {RoomWatchDefaults.SnapshotSecondsMinimum} and " +
                   $"{RoomWatchDefaults.SnapshotSecondsMaximum}. A frame that has not changed is never sent, " +
                   "so a short interval notices sooner without costing more."
        });

        AddRoomField(new SettingsField
        {
            Label = "Change threshold",
            Kind = SettingsFieldKind.Number,
            Read = () => _settings.RoomChangeThreshold.ToString(),
            Commit = value => _settings.RoomChangeThreshold = int.TryParse(value, out var threshold)
                ? threshold
                : RoomWatchDefaults.ChangeThresholdDefault,
            Hint = "How much the picture must move to be worth looking at. Raise it if a " +
                   "screen or a window in shot keeps setting it off."
        });

        AddRoomField(new SettingsField
        {
            Label = "Look again every",
            Kind = SettingsFieldKind.Number,
            Read = () => $"{_settings.RoomReanchorMinutes}m",
            Commit = value => _settings.RoomReanchorMinutes = int.TryParse(value, out var minutes)
                ? minutes
                : RoomWatchDefaults.ReanchorMinutesDefault,
            Hint = "Minutes after which a frame is sent anyway, so what it remembers of the " +
                   "room cannot drift away from the room."
        });

        AddRoomField(new SettingsField
        {
            Label = "Recognise faces",
            Kind = SettingsFieldKind.Toggle,
            Read = DescribeFaceRecognition,
            Flip = () => _settings.RecogniseFaces = !_settings.RecogniseFaces,
            Hint = "Learns who it keeps seeing, on this machine only. Delete faces.json " +
                   "beside the settings file to forget everyone."
        });

        AddRoomField(new SettingsField
        {
            Label = "Speak room changes",
            Kind = SettingsFieldKind.Toggle,
            Read = () => _settings.RoomSpeakComments ? "On" : "Off",
            Flip = () => _settings.RoomSpeakComments = !_settings.RoomSpeakComments,
            Hint = "Off still writes the remark to the transcript; it just does not say it out loud."
        });

        AddRoomField(new SettingsField
        {
            Label = "Mouse look",
            Kind = SettingsFieldKind.Number,
            Read = () => $"{_settings.MouseLookSensitivity}%",
            Commit = value => _settings.MouseLookSensitivity = int.TryParse(value, out var sensitivity)
                ? sensitivity
                : RoomWatchDefaults.MouseLookSensitivityDefault,
            Hint = "How fast the view turns while you are walking around the scene."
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

    /// <summary>
    /// Whether faces are being recognised, and if not, whether that is a choice or a
    /// missing model. "Off" and "cannot" look identical otherwise, and the fix differs.
    /// </summary>
    private string DescribeFaceRecognition()
    {
        if (!_settings.RecogniseFaces)
        {
            return "Off";
        }

        return Directory.Exists(_settings.FaceModelDirectory) &&
               Directory.EnumerateFiles(_settings.FaceModelDirectory, "*.onnx").Any()
            ? "On"
            : "On, but the models are not installed";
    }

    /// <summary>The chosen camera, or why there is not one.</summary>
    private string DescribeCamera()
    {
        var configured = _settings.RoomCameraName;
        if (string.IsNullOrWhiteSpace(configured))
        {
            return "Off";
        }

        foreach (var camera in _cameras())
        {
            if (string.Equals(camera.Name, configured, StringComparison.OrdinalIgnoreCase))
            {
                return camera.Name;
            }
        }

        // Named and missing, exactly as the microphone row reports a stale index. The
        // stored name is kept rather than reset: unplugging a camera for an afternoon
        // should not lose the choice.
        return $"{configured}: not present";
    }

    /// <summary>
    /// Steps through "off" and then every camera present.
    ///
    /// Off is a real position in the ring rather than a separate control, so there is
    /// always a way back to it with the same two keys that chose the camera - and on a
    /// machine with one webcam, left and right are then the whole interaction.
    /// </summary>
    private void StepCamera(int delta)
    {
        var cameras = _cameras();

        // Index 0 is off; a camera occupies index 1 upwards.
        var names = new List<string> { string.Empty };
        foreach (var camera in cameras)
        {
            if (camera != null && !string.IsNullOrWhiteSpace(camera.Name))
            {
                names.Add(camera.Name);
            }
        }

        var configured = _settings.RoomCameraName;

        // A configured-but-absent camera joins the ring at the end, so stepping off it is
        // possible without the list silently forgetting what was chosen.
        if (!string.IsNullOrWhiteSpace(configured) &&
            !names.Any(name => string.Equals(name, configured, StringComparison.OrdinalIgnoreCase)))
        {
            names.Add(configured);
        }

        if (names.Count <= 1)
        {
            AutomatonDebug.LogInfo("SettingsScreen.StepCamera: no cameras are present, so there is nothing to step to");
            return;
        }

        var current = 0;
        for (var candidate = 0; candidate < names.Count; candidate++)
        {
            if (string.Equals(names[candidate], configured, StringComparison.OrdinalIgnoreCase))
            {
                current = candidate;
                break;
            }
        }

        var next = (current + delta + names.Count) % names.Count;
        _settings.RoomCameraName = names[next];
    }
}
