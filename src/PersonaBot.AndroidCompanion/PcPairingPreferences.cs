using System.Text.Json;
using Android.Content;

namespace PersonaBot;

internal static class PcPairingPreferences
{
    private const string PreferenceKey = "paired-pcs";

    internal static SavedPcPairings Read(ISharedPreferences preferences)
    {
        try
        {
            if (preferences.GetString(PreferenceKey, null) is { } value &&
                JsonSerializer.Deserialize<SavedPcPairings>(value) is { Pcs: not null } saved)
                return saved;
        }
        catch (JsonException) { }
        return new([], null);
    }

    internal static SavedPcPairings Load(ISharedPreferences preferences, IKeyStore vault)
    {
        if (preferences.Contains(PreferenceKey) || preferences.GetString("device", null) is not { } legacy)
            return Read(preferences);

        var pc = new SavedPc(SavedPc.IdFor(vault.Unprotect(legacy)), preferences.GetString("pc", null),
            legacy, preferences.GetString("directory", null));
        var migrated = new SavedPcPairings([pc], pc.Id);
        var edit = preferences.Edit()!.PutString(PreferenceKey, JsonSerializer.Serialize(migrated))!;
        foreach (var key in preferences.All!.Keys.Where(key => key is "selected-bot" or ReplyNotificationJob.CheckedChats ||
            key.StartsWith("last-chat-", StringComparison.Ordinal)))
            edit.PutString(SavedPcPairings.ChatPreference(pc.Id, key), preferences.GetString(key, null))!.Remove(key);
        if (!edit.Remove("device")!.Remove("pc")!.Remove("directory")!.Commit())
            throw new InvalidOperationException("The previous pairing could not be migrated.");
        return migrated;
    }

    internal static bool Save(this SavedPcPairings pairings, ISharedPreferences preferences) =>
        preferences.Edit()!.PutString(PreferenceKey, JsonSerializer.Serialize(pairings))!.Commit();

    internal static CompanionDirectoryAccess? ReadDirectory(this SavedPc pc, IKeyStore vault)
    {
        if (pc.Directory == null) return null;
        try { return JsonSerializer.Deserialize<CompanionDirectoryAccess>(vault.Unprotect(pc.Directory)); }
        catch (Exception ex) when (ex is JsonException or FormatException or ArgumentException or Java.Lang.Exception or InvalidOperationException)
        { return null; }
    }
}
