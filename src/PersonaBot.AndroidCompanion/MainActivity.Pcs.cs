using System.Text.Json;
using Android.App;
using Android.Content;
using Android.Widget;

namespace PersonaBot;

public sealed partial class MainActivity
{
    private SavedPcPairings _pairings = new([], null);
    private CompanionDirectoryAccess? _savedDirectory;
    private bool _addingPc;
    private CompanionChatKey? _restorePcChat;
    private bool InDemo => _client is CompanionDemo;
    private string PcName => InDemo ? Loc.Text("Demo workspace") :
        _pairings.Active?.Name is { Length: > 0 } name ? name : Loc.Text("Paired PC");

    private sealed class PcChatState
    {
        internal readonly Dictionary<CompanionChatKey, string> Drafts = [];
        internal readonly Dictionary<CompanionChatKey, (string Text, Guid Id, CompanionUpload? Upload)> Pending = [];
        internal readonly Dictionary<CompanionChatKey, CompanionUpload> Attachments = [];
        internal readonly Dictionary<(string Machine, string Persona), Guid> NewChatRequests = [];
        internal bool CreatingChat;
    }

    private readonly Dictionary<string, PcChatState> _pcChatStates = [];
    private PcChatState _pcChatState = new();
    private Dictionary<CompanionChatKey, string> _drafts => _pcChatState.Drafts;
    private Dictionary<CompanionChatKey, (string Text, Guid Id, CompanionUpload? Upload)> _pending => _pcChatState.Pending;
    private Dictionary<CompanionChatKey, CompanionUpload> _attachments => _pcChatState.Attachments;

    private void LoadPairings()
    {
        try { _pairings = PcPairingPreferences.Load(_preferences, _vault); }
        catch (Exception ex) when (ex is ArgumentException or FormatException or Java.Lang.Exception or InvalidOperationException)
        { global::Android.Util.Log.Warn("PersonaBot", "Could not migrate the previous PC pairing."); }
        LoadActivePc();
    }

    private void LoadActivePc(ICompanionClient? client = null, CompanionDirectoryAccess? directory = null)
    {
        _client = null;
        _savedDirectory = null;
        _botId = null;
        _restorePcChat = null;
        if (_pairings.Active is not { } pc) { _pcChatState = new(); return; }
        if (!_pcChatStates.TryGetValue(pc.Id, out var chatState)) _pcChatStates[pc.Id] = chatState = new();
        _pcChatState = chatState;
        try
        {
            _savedDirectory = client == null ? pc.ReadDirectory(_vault) : directory;
            _client = client ?? new CompanionClient(_vault.Unprotect(pc.Device), _savedDirectory);
            _botId = ReadPcPreference("selected-bot");
            _restorePcChat = ReadPcChat("last-open-chat") ?? (_botId == null ? null : ReadPcChat("last-chat-" + _botId));
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or Java.Lang.Exception or InvalidOperationException)
        { global::Android.Util.Log.Warn("PersonaBot", "Could not open the saved PC pairing."); }
    }

    private void UpdatePcPicker(string? status = null)
    {
        var label = _pairings.Active == null && !InDemo ? Loc.Text("Add PC") : PcName;
        if (status != null && !InDemo) label += " · " + status;
        _connection.Text = label + " ▾";
        _connection.ContentDescription = label;
    }

    private void ShowPcPicker()
    {
        if (InDemo) { Show(Tab.Settings); return; }
        var pcs = _pairings.Pcs;
        if (pcs.Length == 0) { BeginPairingPc(); return; }
        using var dialog = Dialog();
        dialog.SetTitle(Loc.Text("Choose a PC"));
        var labels = pcs.Select(pc =>
        {
            var name = pc.Name is { Length: > 0 } savedName ? savedName : Loc.Text("Paired PC");
            return pcs.Length > 1 && pcs.Count(other => string.Equals(pc.Name, other.Name, StringComparison.OrdinalIgnoreCase)) > 1
                ? $"{name} · {pc.Id[^Math.Min(6, pc.Id.Length)..]}" : name;
        }).ToArray();
        dialog.SetSingleChoiceItems(labels, Array.FindIndex(pcs, pc => pc.Id == _pairings.ActiveId), (sender, choice) =>
        {
            (sender as Dialog)?.Dismiss();
            var pc = pcs[choice.Which];
            if (pc.Id != _pairings.ActiveId) SwitchPc(_pairings with { ActiveId = pc.Id });
        });
        dialog.SetPositiveButton(Loc.Text("Add PC"), (_, _) => BeginPairingPc());
        dialog.SetNegativeButton(Loc.Text("Cancel"), (_, _) => { });
        if (_pairings.Active != null) dialog.SetNeutralButton(Loc.Text("Forget this PC"), (_, _) => ConfirmForgetPc());
        dialog.Show();
    }

    private void BeginPairingPc()
    {
        _addingPc = true;
        _scannedCode = null;
        Show(Tab.Settings);
        if (PackageManager?.HasSystemFeature("android.hardware.camera") == true)
            StartActivityForResult(new Intent(this, typeof(PairingScannerActivity)), PairingQrPicker);
    }

    private void SavePairing(string code, string? name, CompanionDirectoryAccess? directory)
    {
        var client = new CompanionClient(code, directory);
        var pc = new SavedPc(SavedPc.IdFor(code), name, _vault.Protect(code), directory == null ? null :
            _vault.Protect(JsonSerializer.Serialize(directory)));
        if (!ActivatePairings(_pairings.SavePc(pc, activate: true), client, directory))
            throw new InvalidOperationException(Loc.Text("The pairing could not be saved."));
    }

    private void SwitchPc(SavedPcPairings pairings)
    {
        if (!ActivatePairings(pairings))
            Toast.MakeText(this, Loc.Text("The pairing could not be saved."), ToastLength.Long)?.Show();
    }

    private bool ActivatePairings(SavedPcPairings pairings, ICompanionClient? client = null, CompanionDirectoryAccess? directory = null)
    {
        if (!pairings.Save(_preferences)) return false;
        ResetWorkspace();
        _pairings = pairings;
        (GetSystemService(NotificationService) as NotificationManager)?.CancelAll();
        LoadActivePc(client, directory);
        Show(_client == null ? Tab.Settings : Tab.Chats);
        return true;
    }

    private void ResetWorkspace()
    {
        EndPhoneGuide();
        EndPage();
        _addingPc = false;
        _scannedCode = null;
        _selected = null;
        _bots = [];
        _chats = [];
        _machines = [];
        _hasOverview = _supportsNewChat = _supportsChatCommands = false;
        _lastScreen = null;
        _chatPreview = null;
        _companionCalendarWeek = null;
        _mainDisplay = null;
        _useMainDisplay = false;
        _attachmentTarget = null;
        _historyPositions.Clear();
        _chatListOffset = 0;
    }

    private void LoadDemo()
    {
        _client = new CompanionDemo();
        _botId = null;
        _restorePcChat = null;
        _pcChatState = new();
    }

    private void ToggleDemo()
    {
        var leaving = InDemo;
        ResetWorkspace();
        if (leaving)
        {
            ReplyNotificationJob.ClearDemoReply(this);
            LoadActivePc();
        }
        else LoadDemo();
        Show(leaving ? Tab.Settings : Tab.Chats);
    }

    private void ConfirmForgetPc()
    {
        if (_pairings.Active is not { } pc) return;
        using var dialog = Dialog();
        dialog.SetTitle(Loc.Text("Forget this PC?"));
        dialog.SetMessage(Loc.Text("To reconnect, pair again from PersonaBot on Windows."));
        dialog.SetNegativeButton(Loc.Text("Cancel"), (_, _) => { });
        dialog.SetPositiveButton(Loc.Text("Forget"), (_, _) =>
        {
            if (_pairings.ActiveId != pc.Id) return;
            var remaining = _pairings.Pcs.Where(candidate => candidate.Id != pc.Id).ToArray();
            if (!ActivatePairings(new(remaining, remaining.FirstOrDefault()?.Id)))
            {
                Toast.MakeText(this, Loc.Text("The pairing could not be saved."), ToastLength.Long)?.Show();
                return;
            }
            _pcChatStates.Remove(pc.Id);
            var edit = _preferences.Edit()!;
            var prefix = SavedPcPairings.ChatPreference(pc.Id, "");
            foreach (var key in _preferences.All!.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)))
                edit.Remove(key);
            edit.Apply();
            if (remaining.Length == 0) ReplyNotificationJob.Disable(this, _preferences);
        });
        dialog.Show();
    }

    private void UpdateDirectory(ICompanionClient client, CompanionDirectoryAccess? directory)
    {
        if (InDemo || !ReferenceEquals(client, _client) || _pairings.Active is not { } pc) return;
        client.SetDirectory(directory);
        if (_savedDirectory == directory) return;
        try
        {
            var updated = _pairings.SavePc(pc with { Directory = directory == null ? null :
                _vault.Protect(JsonSerializer.Serialize(directory)) }, activate: false);
            if (!updated.Save(_preferences)) return;
            _pairings = updated;
            _savedDirectory = directory;
        }
        catch (Exception ex) when (ex is Java.Lang.Exception or InvalidOperationException)
        { global::Android.Util.Log.Warn("PersonaBot", "Could not save remote address lookup settings."); }
    }

    private string? ReadPcPreference(string key) => _pairings.ActiveId is { } pc
        ? _preferences.GetString(SavedPcPairings.ChatPreference(pc, key), null) : null;

    private CompanionChatKey? ReadPcChat(string key)
    {
        try { return ReadPcPreference(key) is { } value ? JsonSerializer.Deserialize<CompanionChatKey>(value) : null; }
        catch (JsonException) { return null; }
    }

    private bool RestoreLastPcChat()
    {
        if (_restorePcChat is not { } key) return false;
        _restorePcChat = null;
        if (_chats.FirstOrDefault(chat => chat.Key == key) is not { } saved) return false;
        OpenChat(saved);
        return true;
    }
}
