using System;
using Android.Content;
using Automaton.Core.Services;
using Automaton.Core.Director;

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
    private const string KeyChatDeviceId = "chat_device_id";
    private const string KeyChatStateId = "chat_state_id";
    private const string KeyChatName = "chat_name";
    private const string KeyChatDirector = "chat_director";
    private const string KeyChatShowTools = "chat_show_tools";
    private const string KeyChatShowThinking = "chat_show_thinking";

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

    /// <summary>The Chat screen shows each tool call as a bubble of its own. Off unless ticked.</summary>
    public bool ChatShowTools
    {
        get => _preferences.GetBoolean(KeyChatShowTools, false);
        set
        {
            var editor = _preferences.Edit();
            editor?.PutBoolean(KeyChatShowTools, value);
            Commit(editor);
            AutomatonDebug.LogInfo($"DirectorSettings.ChatShowTools: set to {value}");
        }
    }

    /// <summary>The Chat screen shows the model's thinking as bubbles of its own. Off unless ticked.</summary>
    public bool ChatShowThinking
    {
        get => _preferences.GetBoolean(KeyChatShowThinking, false);
        set
        {
            var editor = _preferences.Edit();
            editor?.PutBoolean(KeyChatShowThinking, value);
            Commit(editor);
            AutomatonDebug.LogInfo($"DirectorSettings.ChatShowThinking: set to {value}");
        }
    }

    /// <summary>
    /// The Chat screen's Director toggle (XADVPS.md §0f): what is typed or said goes to the open
    /// chat's Director rather than the chat's model. Remembered; off unless turned on.
    /// </summary>
    public bool ChatDirector
    {
        get => _preferences.GetBoolean(KeyChatDirector, false);
        set
        {
            var editor = _preferences.Edit();
            editor?.PutBoolean(KeyChatDirector, value);
            Commit(editor);
            AutomatonDebug.LogInfo($"DirectorSettings.ChatDirector: set to {value}");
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
