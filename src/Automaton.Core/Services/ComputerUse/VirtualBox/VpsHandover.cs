using System.Runtime.Versioning;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;

namespace Automaton.Core.Services.ComputerUse.VirtualBox;

/// <summary>
/// Take control / Give back (XVPS.md §4.4), between Operator and the chat working on the VPS.
///
/// Operator takes control from the Computer pane: the model's input on the VPS is refused and it is
/// told to end its turn. When he gives it back, the chat that was driving the VPS is sent a short
/// message - as a background worker reports back - so the model picks up where it left off
/// instead of waiting for someone to prod it.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class VpsHandover
{
    private readonly VirtualBoxVps _vps;
    private readonly ComputerUseSession _session;
    private readonly Func<IRemoteConversationService?> _runner;
    private readonly object _gate = new();
    private string? _drivingChat;
    private string? _drivingDirectory;
    private bool _modelWaiting;

    public VpsHandover(VirtualBoxVps vps, ComputerUseSession session, Func<IRemoteConversationService?> runner)
    {
        _vps = vps ?? throw new ArgumentNullException(nameof(vps));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));

        _vps.OperatorControlRefusedInput += (_, _) => OnModelRefused();
        _vps.OperatorControlChanged += (_, _) => OnControlChanged();
    }

    public VirtualBoxVps Vps => _vps;

    /// <summary>Operator has the VPS.</summary>
    public bool OperatorHasControl => _vps.OperatorHasControl;

    /// <summary>
    /// Records the chat working on the VPS - from cu_begin machine=vps and the vps tool - so Give
    /// back knows whom to tell. The latest one wins: there is one VPS and one session.
    /// </summary>
    public void NoteDrivingChat(ToolContext? context)
    {
        if (context == null || string.IsNullOrWhiteSpace(context.ConversationStateId))
        {
            AutomatonDebug.Log("[VBOX] VpsHandover.NoteDrivingChat: no chat id on this call; keeping the last one");
            return;
        }

        lock (_gate)
        {
            if (!string.Equals(_drivingChat, context.ConversationStateId, StringComparison.Ordinal))
            {
                AutomatonDebug.Log($"[VBOX] VpsHandover.NoteDrivingChat: '{_drivingChat ?? "(none)"}' -> '{context.ConversationStateId}'");
            }

            _drivingChat = context.ConversationStateId;
            _drivingDirectory = context.Directory;
        }
    }

    /// <summary>The model was turned away while Operator had control; it is now waiting on him.</summary>
    public void NoteModelWaiting()
    {
        OnModelRefused();
    }

    // Who has control while Operator has it: the desk (null id) or a Director client such as his phone
    // (XADVPS.md §3.2). One at a time; taking it from the other side just moves it.
    private string? _holderDeviceId;
    private string _holderName = string.Empty;

    /// <summary>Raised when Operator takes control, gives it back, or it moves between the desk and a phone.</summary>
    public event EventHandler? HolderChanged;

    /// <summary>The Director client in control, or null when it is the desk (or nobody).</summary>
    public string? HolderDeviceId
    {
        get
        {
            lock (_gate)
            {
                return _vps.OperatorHasControl ? _holderDeviceId : null;
            }
        }
    }

    /// <summary>The name of the client in control ("Pixel 9"); empty when it is the desk or nobody.</summary>
    public string HolderName
    {
        get
        {
            lock (_gate)
            {
                return _vps.OperatorHasControl ? _holderName : string.Empty;
            }
        }
    }

    /// <summary>True while Operator has control at the desk itself.</summary>
    public bool DeskHasControl => _vps.OperatorHasControl && HolderDeviceId == null;

    /// <summary>
    /// Operator takes control - at the desk (no device id) or from a Director client. When the other
    /// side already has it, control just moves: the model stays locked out and is not told anything.
    /// </summary>
    public void TakeControl(CancellationToken cancellationToken = default, string? holderDeviceId = null, string? holderName = null)
    {
        AutomatonDebug.Log($"[VBOX] VpsHandover.TakeControl: Entry - by {(holderDeviceId == null ? "the desk" : $"'{holderName}' ({holderDeviceId})")}, driving chat '{_drivingChat ?? "(none)"}'");
        string? previous;
        bool moved;
        lock (_gate)
        {
            previous = _vps.OperatorHasControl ? _holderDeviceId ?? "the desk" : null;
            moved = _vps.OperatorHasControl && !string.Equals(_holderDeviceId, holderDeviceId, StringComparison.Ordinal);
            _holderDeviceId = string.IsNullOrWhiteSpace(holderDeviceId) ? null : holderDeviceId;
            _holderName = _holderDeviceId == null ? string.Empty : (holderName ?? string.Empty).Trim();
        }

        _vps.TakeControlForOperator(cancellationToken);
        if (moved)
        {
            AutomatonDebug.Log($"[VBOX] VpsHandover.TakeControl: control moved from {previous} to {(holderDeviceId == null ? "the desk" : $"'{holderName}'")}");
        }

        RaiseHolderChanged();
        AutomatonDebug.Log("[VBOX] VpsHandover.TakeControl: Exit");
    }

    public void GiveBack()
    {
        AutomatonDebug.Log($"[VBOX] VpsHandover.GiveBack: Entry - holder {(HolderDeviceId == null ? "the desk" : $"'{HolderName}'")}");
        _vps.ReturnControlFromOperator("Operator gave it back");
        ClearHolder();
        AutomatonDebug.Log("[VBOX] VpsHandover.GiveBack: Exit");
    }

    private void ClearHolder()
    {
        lock (_gate)
        {
            _holderDeviceId = null;
            _holderName = string.Empty;
        }

        RaiseHolderChanged();
    }

    private void RaiseHolderChanged()
    {
        try
        {
            HolderChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[VBOX] VpsHandover.RaiseHolderChanged: a subscriber threw, ignoring: {ex.Message}");
        }
    }

    /// <summary>
    /// Ends Operator's control without telling the chat anything - for Stop and Reset from the pane,
    /// where "the VPS is yours again" would be wrong a second before it goes off or is wiped.
    /// </summary>
    public void ReleaseQuietly(string why)
    {
        AutomatonDebug.Log($"[VBOX] VpsHandover.ReleaseQuietly: Entry - {why}");
        lock (_gate)
        {
            _quiet = true;
            _modelWaiting = false;
        }

        try
        {
            _vps.ReturnControlFromOperator(why);
        }
        finally
        {
            lock (_gate)
            {
                _quiet = false;
            }
        }

        ClearHolder();
        AutomatonDebug.Log("[VBOX] VpsHandover.ReleaseQuietly: Exit");
    }

    private bool _quiet;

    private void OnModelRefused()
    {
        lock (_gate)
        {
            if (!_modelWaiting)
            {
                AutomatonDebug.Log($"[VBOX] VpsHandover.OnModelRefused: chat '{_drivingChat ?? "(none)"}' is now waiting for the VPS");
            }

            _modelWaiting = true;
        }
    }

    private void OnControlChanged()
    {
        if (_vps.OperatorHasControl)
        {
            AutomatonDebug.Log("[VBOX] VpsHandover.OnControlChanged: Operator took the VPS");
            return;
        }

        string? chat;
        string? directory;
        bool waiting;
        lock (_gate)
        {
            if (_quiet)
            {
                AutomatonDebug.Log("[VBOX] VpsHandover.OnControlChanged: released quietly; telling nobody");
                _modelWaiting = false;
                return;
            }

            chat = _drivingChat;
            directory = _drivingDirectory;
            waiting = _modelWaiting;
            _modelWaiting = false;
        }

        // Tell the chat only when the model was turned away or still holds the VPS's screen;
        // a chat that finished with the VPS long ago would be woken for nothing.
        var holdsScreen = _session.IsActive && _session.IsOnVps;
        if (chat == null || (!waiting && !holdsScreen))
        {
            AutomatonDebug.Log($"[VBOX] VpsHandover.OnControlChanged: Operator gave the VPS back; nobody to tell (chat='{chat ?? "(none)"}', waiting={waiting}, holdsScreen={holdsScreen})");
            return;
        }

        var message =
            "[VPS] Operator has given the VPS back to you" + (waiting ? " - your mouse and keyboard work there again" : string.Empty) + ". " +
            "Look before you act (cu_grid): he may have changed things. If computer use says it is not active, call cu_begin machine=vps again. " +
            "(This is a notice from Automaton, not a message from the user.)";

        _ = Task.Run(() => TellChatAsync(chat, directory, message));
    }

    private async Task TellChatAsync(string chat, string? directory, string message)
    {
        AutomatonDebug.Log($"[VBOX] VpsHandover.TellChatAsync: Entry - telling '{chat}' the VPS is back");
        var runner = _runner();
        if (runner == null)
        {
            AutomatonDebug.LogError("[VBOX] VpsHandover.TellChatAsync: Exit - no conversation service to send it with");
            return;
        }

        // A message sent here, not typed, has to say for itself that the chat is busy, as a
        // background worker's report does; otherwise the chat looks idle while it works.
        SystemEvents.RaiseConversationGenerationStatusChanged(new ConversationGenerationStatusEventInfo(chat, true, "LLM busy"));
        try
        {
            var state = await new ConversationPersistenceService(chat).LoadStateAsync().ConfigureAwait(false);
            var name = string.IsNullOrWhiteSpace(state?.DisplayName) ? "Chat" : state!.DisplayName!;
            var folder = !string.IsNullOrWhiteSpace(state?.Directory) ? state!.Directory : directory ?? Environment.CurrentDirectory;

            await runner.SendMessageWithStreamingAsync(
                chat,
                name,
                folder,
                message,
                onStreamEvent: streamEvent => SystemEvents.RaiseConversationStreamEvent(new ConversationStreamEventInfo(chat, streamEvent)),
                askPermission: request =>
                {
                    AutomatonDebug.Log($"[VBOX] VpsHandover.TellChatAsync: turn allowed '{request?.Permission}' without asking");
                    return Task.CompletedTask;
                },
                askQuestion: _ => Task.FromResult(QuestionResponse.Unanswered())).ConfigureAwait(false);

            AutomatonDebug.Log($"[VBOX] VpsHandover.TellChatAsync: Exit - '{chat}' told");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[VBOX] VpsHandover.TellChatAsync: could not tell '{chat}' - {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            SystemEvents.RaiseConversationGenerationStatusChanged(new ConversationGenerationStatusEventInfo(chat, false, "Ready"));
        }
    }
}
