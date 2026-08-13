using System;
using Android.Content;
using Automaton.Core.Services;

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
public sealed class DirectorSettings
{
    private const string PreferencesName = "automaton_director";
    private const string KeyServer = "server";
    private const string KeyPort = "port";
    private const string KeySharedKey = "shared_key";
    private const string KeyDeviceName = "device_name";
    private const string KeyDeviceId = "device_id";
    private const string KeyTargetDeviceId = "target_device_id";
    private const string KeyVerboseLogging = "verbose_logging";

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
            editor?.Apply();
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

    /// <summary>The device whose Director we are talking to. Empty means "the master".</summary>
    public string TargetDeviceId
    {
        get => _preferences.GetString(KeyTargetDeviceId, string.Empty) ?? string.Empty;
        set => Put(KeyTargetDeviceId, value ?? string.Empty);
    }

    public bool VerboseLogging
    {
        get => _preferences.GetBoolean(KeyVerboseLogging, false);
        set
        {
            var editor = _preferences.Edit();
            editor?.PutBoolean(KeyVerboseLogging, value);
            editor?.Apply();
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
        editor.Apply();
    }
}
