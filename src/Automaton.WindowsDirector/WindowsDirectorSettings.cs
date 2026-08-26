using System.Text.Json;
using System.Text.Json.Serialization;
using Automaton.Core.Director;
using Automaton.Core.Services;
using Automaton.Core.Voice;

namespace Automaton.WindowsDirector;

/// <summary>
/// Everything the Windows Director needs to remember, in one JSON file under
/// <c>%APPDATA%\Automaton\WindowsDirector</c>.
///
/// Deliberately not Core's SQLite-backed <c>DeviceIdentityService</c>/
/// <c>ConnectionConfigService</c>, for the same reason the phone does not use them:
/// this is a GUID and a handful of strings, which is not worth a database engine. It is
/// also not the desktop app's settings - this is a separate process that connects to a
/// master like any other slave, and sharing a store with the app it might be talking to
/// would be a needless coupling.
///
/// Every setter writes the file out synchronously. These are values written when a human
/// presses something, so the cost is irrelevant and a process closed moments later must
/// not lose the change.
/// </summary>
public sealed class WindowsDirectorSettings : IDirectorClientSettings
{
    private const string FolderName = "Automaton";
    private const string ProductFolderName = "WindowsDirector";
    private const string FileName = "settings.json";

    /// <summary>Follow the default recording device rather than naming one.</summary>
    public const int SystemDefaultInputDevice = -1;

    private static readonly JsonSerializerOptions FileJson = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    private readonly object _fileLock = new();
    private readonly string _path;
    private StoredSettings _stored;

    private WindowsDirectorSettings(string path, StoredSettings stored)
    {
        _path = path;
        _stored = stored;
    }

    /// <summary>
    /// Loads the settings, creating the file and a stable device id on first run.
    ///
    /// Never throws for a missing, unreadable or corrupt file: a client that refuses to
    /// start because its settings file was truncated by a power cut leaves the human with
    /// no way in. A bad file is logged and replaced with defaults, which the settings
    /// screen can then fix.
    /// </summary>
    public static WindowsDirectorSettings Load()
    {
        AutomatonDebug.LogInfo("WindowsDirectorSettings.Load: Entry");

        var path = ResolvePath();
        var stored = ReadOrDefault(path);

        var settings = new WindowsDirectorSettings(path, stored);
        settings.EnsureDeviceIdentity();

        AutomatonDebug.LogInfo(
            $"WindowsDirectorSettings.Load: Exit - path={path}, deviceId={settings.DeviceId}, " +
            $"server={settings.Server}:{settings.Port}, complete={settings.IsComplete}");
        return settings;
    }

    /// <summary>Where the settings file lives. Shown on the settings screen.</summary>
    public string FilePath => _path;

    public string Server
    {
        get => _stored.Server;
        set => Update(stored => stored.Server = value?.Trim() ?? string.Empty);
    }

    public int Port
    {
        get => _stored.Port;
        set => Update(stored => stored.Port = value);
    }

    public string SharedKey
    {
        get => _stored.SharedKey;
        set => Update(stored => stored.SharedKey = value ?? string.Empty);
    }

    public string DeviceName
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(_stored.DeviceName))
            {
                return _stored.DeviceName;
            }

            // The machine name is a better default than a literal, because a topology
            // listing three devices called "Windows Director" helps nobody.
            return string.IsNullOrWhiteSpace(Environment.MachineName)
                ? "Windows Director"
                : Environment.MachineName;
        }
        set => Update(stored => stored.DeviceName = value?.Trim() ?? string.Empty);
    }

    /// <summary>Stable per-install identity. Created once; never reassigned.</summary>
    public string DeviceId => _stored.DeviceId;

    /// <summary>What this client reports itself to be running on.</summary>
    public string Platform => "windows";

    /// <summary>The device whose Director we are talking to. Empty means "the master".</summary>
    public string TargetDeviceId
    {
        get => _stored.TargetDeviceId;
        set => Update(stored => stored.TargetDeviceId = value ?? string.Empty);
    }

    /// <summary>
    /// Which recording device to capture from, or <see cref="SystemDefaultInputDevice"/>
    /// to follow the system default.
    ///
    /// Worth configuring rather than always taking the default: a machine whose default
    /// recording device is a disconnected headset records perfect silence, and a client
    /// that cannot be pointed at the working microphone is simply broken on that machine.
    /// </summary>
    public int InputDeviceIndex
    {
        get => _stored.InputDeviceIndex;
        set => Update(stored => stored.InputDeviceIndex = value < 0 ? SystemDefaultInputDevice : value);
    }

    /// <summary>
    /// Whether a pause in the composing sends the message by itself.
    ///
    /// Off by default. Sending is the one irreversible thing this client does, and a
    /// timer that does it without being asked is not something to opt a new install into.
    /// </summary>
    public bool AutoSendEnabled
    {
        get => _stored.AutoSendEnabled;
        set => Update(stored => stored.AutoSendEnabled = value);
    }

    /// <summary>
    /// The silence that counts as "finished talking", in milliseconds. Always returned
    /// inside the supported range, so a value written by an older build - or by hand -
    /// cannot produce a timer that fires instantly or never.
    /// </summary>
    public int AutoSendPauseMs
    {
        get => DirectorAutoSend.ClampPauseMs(_stored.AutoSendPauseMs);
        set => Update(stored => stored.AutoSendPauseMs = DirectorAutoSend.ClampPauseMs(value));
    }

    /// <summary>
    /// Whether the client listens for the local wake phrase. Off by default because it
    /// holds the microphone open.
    /// </summary>
    public bool WakeWordEnabled
    {
        get => _stored.WakeWordEnabled;
        set => Update(stored => stored.WakeWordEnabled = value);
    }

    /// <summary>The normalized local phrase that arms request capture.</summary>
    public string WakePhrase
    {
        get => VoiceActivationDefaults.NormalizeWakePhrase(_stored.WakePhrase);
        set => Update(stored => stored.WakePhrase = VoiceActivationDefaults.NormalizeWakePhrase(value));
    }

    public bool VerboseLogging
    {
        get => _stored.VerboseLogging;
        set => Update(stored => stored.VerboseLogging = value);
    }

    /// <summary>
    /// The camera the room watch takes its snapshots from, by name. Empty means off, and
    /// off is the default.
    ///
    /// A name rather than a device id or an index, for the reason recorded against the
    /// microphone in WINDOWSDIRECTOR.md: those move between sessions and silently open the
    /// wrong device, and a wrong camera is a good deal worse than a wrong microphone.
    ///
    /// Off by default deliberately. Pointing a camera at a room and shipping what it sees
    /// to a model is not something to opt a fresh install into without being asked.
    /// </summary>
    public string RoomCameraName
    {
        get => _stored.RoomCameraName;
        set => Update(stored => stored.RoomCameraName = value?.Trim() ?? string.Empty);
    }

    /// <summary>True when a camera has been chosen, whatever else is configured.</summary>
    public bool RoomWatchEnabled => !string.IsNullOrWhiteSpace(RoomCameraName);

    /// <summary>Seconds between snapshots, always inside the supported range.</summary>
    public int RoomSnapshotSeconds
    {
        get => RoomWatchDefaults.ClampSnapshotSeconds(_stored.RoomSnapshotSeconds);
        set => Update(stored => stored.RoomSnapshotSeconds = RoomWatchDefaults.ClampSnapshotSeconds(value));
    }

    /// <summary>How far a frame must move before it is worth sending, in greyscale levels.</summary>
    public int RoomChangeThreshold
    {
        get => RoomWatchDefaults.ClampChangeThreshold(_stored.RoomChangeThreshold);
        set => Update(stored => stored.RoomChangeThreshold = RoomWatchDefaults.ClampChangeThreshold(value));
    }

    /// <summary>Minutes after which a frame is sent even though nothing moved.</summary>
    public int RoomReanchorMinutes
    {
        get => RoomWatchDefaults.ClampReanchorMinutes(_stored.RoomReanchorMinutes);
        set => Update(stored => stored.RoomReanchorMinutes = RoomWatchDefaults.ClampReanchorMinutes(value));
    }

    /// <summary>
    /// Whether a noteworthy change is spoken as well as written to the transcript.
    ///
    /// On by default - being told is the point of the feature - but a Director that
    /// remarks on the room while you are trying to work is exactly the thing a person
    /// wants a switch for.
    /// </summary>
    public bool RoomSpeakComments
    {
        get => _stored.RoomSpeakComments;
        set => Update(stored => stored.RoomSpeakComments = value);
    }

    /// <summary>
    /// Whether the room watch tries to recognise who it sees.
    ///
    /// Separate from the camera being on, and off by default even when the models are
    /// installed. Watching a room and identifying the people in it are different things
    /// to consent to, and the second one should be asked for rather than assumed.
    /// </summary>
    public bool RecogniseFaces
    {
        get => _stored.RecogniseFaces;
        set => Update(stored => stored.RecogniseFaces = value);
    }

    /// <summary>Where the learned faces live. Shown on the settings screen so it can be deleted.</summary>
    public string FaceRosterPath => Path.Combine(
        Path.GetDirectoryName(_path) ?? AppContext.BaseDirectory,
        "faces.json");

    /// <summary>Where the face models are looked for.</summary>
    public string FaceModelDirectory => Path.Combine(
        Path.GetDirectoryName(_path) ?? AppContext.BaseDirectory,
        "Models");

    /// <summary>Mouse-look sensitivity as a percentage, always inside the supported range.</summary>
    public int MouseLookSensitivity
    {
        get => RoomWatchDefaults.ClampMouseLookSensitivity(_stored.MouseLookSensitivity);
        set => Update(stored => stored.MouseLookSensitivity = RoomWatchDefaults.ClampMouseLookSensitivity(value));
    }

    /// <summary>True when there is enough here to attempt a connection.</summary>
    public bool IsComplete =>
        !string.IsNullOrWhiteSpace(Server) &&
        Port > 0 &&
        !string.IsNullOrWhiteSpace(SharedKey);

    private void EnsureDeviceIdentity()
    {
        AutomatonDebug.Log("WindowsDirectorSettings.EnsureDeviceIdentity: Entry");

        if (!string.IsNullOrWhiteSpace(_stored.DeviceId))
        {
            AutomatonDebug.Log($"WindowsDirectorSettings.EnsureDeviceIdentity: Exit - existing id {_stored.DeviceId}");
            return;
        }

        var created = Guid.NewGuid().ToString();
        Update(stored => stored.DeviceId = created);

        AutomatonDebug.LogInfo($"WindowsDirectorSettings.EnsureDeviceIdentity: Exit - created id {created}");
    }

    /// <summary>
    /// Applies a change and writes the whole file out.
    ///
    /// The stored object is replaced rather than mutated in place, so a reader on another
    /// thread - the transport reads <see cref="Server"/> and friends from its own loop -
    /// sees either the old values or the new ones, never a half-applied pair.
    /// </summary>
    private void Update(Action<StoredSettings> change)
    {
        if (change == null)
        {
            AutomatonDebug.LogError("WindowsDirectorSettings.Update: change is null");
            return;
        }

        lock (_fileLock)
        {
            var updated = _stored.Copy();
            change(updated);
            _stored = updated;
            Save(updated);
        }
    }

    private void Save(StoredSettings stored)
    {
        try
        {
            var folder = Path.GetDirectoryName(_path);
            if (!string.IsNullOrWhiteSpace(folder))
            {
                Directory.CreateDirectory(folder);
            }

            // Written beside the real file and moved into place, so a process that dies
            // mid-write leaves the previous settings intact rather than a truncated file.
            var temporaryPath = _path + ".tmp";
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(stored, FileJson));
            File.Move(temporaryPath, _path, overwrite: true);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"WindowsDirectorSettings.Save: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static StoredSettings ReadOrDefault(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                AutomatonDebug.LogInfo($"WindowsDirectorSettings.ReadOrDefault: no file at {path}, starting from defaults");
                return new StoredSettings();
            }

            var json = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(json))
            {
                AutomatonDebug.LogWarning("WindowsDirectorSettings.ReadOrDefault: the file was empty, starting from defaults");
                return new StoredSettings();
            }

            return JsonSerializer.Deserialize<StoredSettings>(json) ?? new StoredSettings();
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"WindowsDirectorSettings.ReadOrDefault: {ex.GetType().Name}: {ex.Message}. Starting from defaults.");
            return new StoredSettings();
        }
    }

    private static string ResolvePath()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (string.IsNullOrWhiteSpace(appData))
        {
            // Roaming AppData is effectively always there; if it is not, beside the
            // executable still beats refusing to start.
            AutomatonDebug.LogWarning("WindowsDirectorSettings.ResolvePath: no ApplicationData folder, falling back to the app directory");
            return Path.Combine(AppContext.BaseDirectory, FileName);
        }

        return Path.Combine(appData, FolderName, ProductFolderName, FileName);
    }

    /// <summary>The file's shape. Kept separate so the public surface is not the schema.</summary>
    private sealed class StoredSettings
    {
        public string Server { get; set; } = string.Empty;
        public int Port { get; set; }
        public string SharedKey { get; set; } = string.Empty;
        public string DeviceName { get; set; } = string.Empty;
        public string DeviceId { get; set; } = string.Empty;
        public string TargetDeviceId { get; set; } = string.Empty;
        public int InputDeviceIndex { get; set; } = SystemDefaultInputDevice;
        public bool AutoSendEnabled { get; set; }
        public int AutoSendPauseMs { get; set; } = DirectorAutoSend.PauseDefaultMs;
        public bool WakeWordEnabled { get; set; }
        public string WakePhrase { get; set; } = VoiceActivationDefaults.WakePhrase;
        public bool VerboseLogging { get; set; }

        // The room watch. Every numeric one defaults to zero on a file written before the
        // field existed, which RoomWatchDefaults reads as "never set" and answers with the
        // real default rather than the minimum.
        public string RoomCameraName { get; set; } = string.Empty;
        public int RoomSnapshotSeconds { get; set; } = RoomWatchDefaults.SnapshotSecondsDefault;
        public int RoomChangeThreshold { get; set; } = RoomWatchDefaults.ChangeThresholdDefault;
        public int RoomReanchorMinutes { get; set; } = RoomWatchDefaults.ReanchorMinutesDefault;
        public bool RoomSpeakComments { get; set; } = true;
        public bool RecogniseFaces { get; set; }
        public int MouseLookSensitivity { get; set; } = RoomWatchDefaults.MouseLookSensitivityDefault;

        public StoredSettings Copy() => (StoredSettings)MemberwiseClone();
    }
}
