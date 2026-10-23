using System;
using Android.Content;
using Automaton.Core.Services;
using Automaton.Core.Director;
using Automaton.Core.Voice;

namespace AndroidHelper;

/// <summary>
/// Everything this app needs to remember, in SharedPreferences.
///
/// Deliberately not Core's <c>DeviceIdentityService</c>/<c>ConnectionConfigService</c>:
/// those exist to put a GUID and a few strings in SQLite, which is not worth a database
/// engine on a phone. The device id is generated once on first run and must stay stable
/// - the master rejects a duplicate identity, and a new id on every launch would look
/// like a new device each time.
/// </summary>
public sealed class DirectorSettings : IDirectorClientSettings
{
    private const string PreferencesName = "automaton_director";
    private const string KeyServer = "server";
    private const string KeyPort = "port";
    private const string KeySharedKey = "shared_key";
    private const string KeyDeviceName = "device_name";
    private const string KeyDeviceId = "device_id";
    private const string KeyTargetDeviceId = "target_device_id";
    private const string KeyVerboseLogging = "verbose_logging";
    private const string KeyAutoSendEnabled = "auto_send_enabled";
    private const string KeyAutoSendPauseMs = "auto_send_pause_ms";
    private const string KeyWakeWordEnabled = "wake_word_enabled";
    private const string KeyWakePhrase = "wake_phrase";
    private const string KeyChatMode = "chat_mode";
    private const string KeyChatDeviceId = "chat_device_id";
    private const string KeyChatStateId = "chat_state_id";
    private const string KeyChatName = "chat_name";

    // The auto-send bounds are the shared ones. Named here as well because the settings
    // screen reads them, but defined once, in the class that enforces them.

    /// <summary>How long a silence has to last before the composed message goes by itself.</summary>
    public const int AutoSendPauseDefaultMs = DirectorAutoSend.PauseDefaultMs;

    /// <summary>
    /// Below this the timer fires between two dictated phrases and sends half a sentence;
    /// there is no useful value under a second.
    /// </summary>
    public const int AutoSendPauseMinimumMs = DirectorAutoSend.PauseMinimumMs;

    /// <summary>Above this it is not an auto-send, it is a forgotten message.</summary>
    public const int AutoSendPauseMaximumMs = DirectorAutoSend.PauseMaximumMs;

    private readonly ISharedPreferences _preferences;

    public DirectorSettings(Context context)
    {
        AutomatonDebug.LogInfo("DirectorSettings: Constructor entry");

        if (context == null)
        {
            AutomatonDebug.LogError("DirectorSettings: context is null");
            throw new ArgumentNullException(nameof(context));
        }

        _preferences = context.GetSharedPreferences(PreferencesName, FileCreationMode.Private)
            ?? throw new InvalidOperationException("SharedPreferences unavailable.");

        EnsureDeviceIdentity();

        AutomatonDebug.LogInfo($"DirectorSettings: Constructor exit - deviceId={DeviceId}, server={Server}:{Port}");
    }

    public string Server
    {
        get => _preferences.GetString(KeyServer, string.Empty) ?? string.Empty;
        set => Put(KeyServer, value?.Trim() ?? string.Empty);
    }

    public int Port
    {
        get => _preferences.GetInt(KeyPort, 0);
        set
        {
            var editor = _preferences.Edit();
            editor?.PutInt(KeyPort, value);
            Commit(editor);
        }
    }

    public string SharedKey
    {
        get => _preferences.GetString(KeySharedKey, string.Empty) ?? string.Empty;
        set => Put(KeySharedKey, value ?? string.Empty);
    }

    public string DeviceName
    {
        get
        {
            var stored = _preferences.GetString(KeyDeviceName, string.Empty);
            if (!string.IsNullOrWhiteSpace(stored))
            {
                return stored;
            }

            return string.IsNullOrWhiteSpace(Android.OS.Build.Model)
                ? "Android Helper"
                : Android.OS.Build.Model;
        }
        set => Put(KeyDeviceName, value?.Trim() ?? string.Empty);
    }

    /// <summary>Stable per-install identity. Created once; never reassigned.</summary>
    public string DeviceId => _preferences.GetString(KeyDeviceId, string.Empty) ?? string.Empty;

    /// <summary>What this client reports itself to be running on.</summary>
    public string Platform => "android";

    /// <summary>The device whose Director we are talking to. Empty means "the master".</summary>
    public string TargetDeviceId
    {
        get => _preferences.GetString(KeyTargetDeviceId, string.Empty) ?? string.Empty;
        set => Put(KeyTargetDeviceId, value ?? string.Empty);
    }

    /// <summary>Chat mode (XADVPS.md §2): talking straight to one chat rather than to the Director. Remembered.</summary>
    public bool ChatMode
    {
        get => _preferences.GetBoolean(KeyChatMode, false);
        set
        {
            var editor = _preferences.Edit();
            editor?.PutBoolean(KeyChatMode, value);
            Commit(editor);
            AutomatonDebug.LogInfo($"DirectorSettings.ChatMode: set to {value}");
        }
    }

    /// <summary>The device the chosen chat lives on.</summary>
    public string ChatDeviceId
    {
        get => _preferences.GetString(KeyChatDeviceId, string.Empty) ?? string.Empty;
        set => Put(KeyChatDeviceId, value ?? string.Empty);
    }

    /// <summary>The chosen chat's state id (its thread id in the device's tree).</summary>
    public string ChatStateId
    {
        get => _preferences.GetString(KeyChatStateId, string.Empty) ?? string.Empty;
        set => Put(KeyChatStateId, value ?? string.Empty);
    }

    /// <summary>The chosen chat's name, for the header before the chat has loaded.</summary>
    public string ChatName
    {
        get => _preferences.GetString(KeyChatName, string.Empty) ?? string.Empty;
        set => Put(KeyChatName, value ?? string.Empty);
    }

    /// <summary>
    /// Whether a pause in the composing sends the message by itself.
    ///
    /// Off by default. Sending is the one irreversible thing this app does, and a timer
    /// that does it without being asked is not something to opt a new install into.
    /// </summary>
    public bool AutoSendEnabled
    {
        get => _preferences.GetBoolean(KeyAutoSendEnabled, false);
        set
        {
            var editor = _preferences.Edit();
            editor?.PutBoolean(KeyAutoSendEnabled, value);
            Commit(editor);
            AutomatonDebug.LogInfo($"DirectorSettings.AutoSendEnabled: set to {value}");
        }
    }

    /// <summary>
    /// Whether the foreground Director screen listens for the local wake phrase.
    /// Off by default because it keeps the microphone active while the screen is open.
    /// </summary>
    public bool WakeWordEnabled
    {
        get => _preferences.GetBoolean(KeyWakeWordEnabled, false);
        set
        {
            var editor = _preferences.Edit();
            editor?.PutBoolean(KeyWakeWordEnabled, value);
            Commit(editor);
            AutomatonDebug.LogInfo($"DirectorSettings.WakeWordEnabled: set to {value}");
        }
    }

    /// <summary>The normalized local phrase that arms request capture.</summary>
    public string WakePhrase
    {
        get => VoiceActivationDefaults.NormalizeWakePhrase(_preferences.GetString(KeyWakePhrase, null));
        set
        {
            var normalized = VoiceActivationDefaults.NormalizeWakePhrase(value);
            var editor = _preferences.Edit();
            editor?.PutString(KeyWakePhrase, normalized);
            Commit(editor);
            AutomatonDebug.LogInfo($"DirectorSettings.WakePhrase: set to '{normalized}'");
        }
    }

    /// <summary>
    /// The silence that counts as "finished talking", in milliseconds. Always returned
    /// inside the supported range, so a value written by an older build - or by hand -
    /// cannot produce a timer that fires instantly or never.
    /// </summary>
    public int AutoSendPauseMs
    {
        get
        {
            var stored = _preferences.GetInt(KeyAutoSendPauseMs, AutoSendPauseDefaultMs);
            return Math.Clamp(stored, AutoSendPauseMinimumMs, AutoSendPauseMaximumMs);
        }
        set
        {
            var clamped = Math.Clamp(value, AutoSendPauseMinimumMs, AutoSendPauseMaximumMs);
            var editor = _preferences.Edit();
            editor?.PutInt(KeyAutoSendPauseMs, clamped);
            Commit(editor);
            AutomatonDebug.LogInfo($"DirectorSettings.AutoSendPauseMs: set to {clamped} (asked for {value})");
        }
    }

    public bool VerboseLogging
    {
        get => _preferences.GetBoolean(KeyVerboseLogging, false);
        set
        {
            var editor = _preferences.Edit();
            editor?.PutBoolean(KeyVerboseLogging, value);
            Commit(editor);
            AutomatonDebug.VerboseEnabled = value;
        }
    }

    /// <summary>True when there is enough here to attempt a connection.</summary>
    public bool IsComplete =>
        !string.IsNullOrWhiteSpace(Server) &&
        Port > 0 &&
        !string.IsNullOrWhiteSpace(SharedKey);

    private void EnsureDeviceIdentity()
    {
        AutomatonDebug.Log("DirectorSettings.EnsureDeviceIdentity: Entry");

        var existing = _preferences.GetString(KeyDeviceId, string.Empty);
        if (!string.IsNullOrWhiteSpace(existing))
        {
            AutomatonDebug.Log($"DirectorSettings.EnsureDeviceIdentity: Exit - existing id {existing}");
            return;
        }

        var created = Guid.NewGuid().ToString();
        Put(KeyDeviceId, created);
        AutomatonDebug.LogInfo($"DirectorSettings.EnsureDeviceIdentity: Exit - created id {created}");
    }

    private void Put(string key, string value)
    {
        var editor = _preferences.Edit();
        if (editor == null)
        {
            AutomatonDebug.LogError($"DirectorSettings.Put: editor unavailable for key={key}");
            return;
        }

        editor.PutString(key, value);
        Commit(editor);
    }

    /// <summary>
    /// Writes the edit out before returning.
    ///
    /// Deliberately not <c>Apply</c>. Apply queues the write to a background thread, and
    /// a process killed before that thread runs loses the change - which is exactly what
    /// happens to a phone app that is swiped away or reclaimed moments after a toggle was
    /// pressed. These are a handful of values written when a human presses something, so
    /// the synchronous cost is irrelevant and the guarantee is worth having.
    /// </summary>
    private static void Commit(ISharedPreferencesEditor? editor)
    {
        if (editor == null)
        {
            AutomatonDebug.LogError("DirectorSettings.Commit: editor is null");
            return;
        }

        if (!editor.Commit())
        {
            AutomatonDebug.LogError("DirectorSettings.Commit: the write was refused");
        }
    }
}
