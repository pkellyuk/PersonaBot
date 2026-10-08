using System.Collections.Generic;
using System.Threading.Tasks;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.UI.Models;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Automaton.UI.ViewModels;

public partial class MainWindowViewModel
{
    // ============================================================================
    // PER-CHAT REPLY LENGTH
    //
    // One dropdown in the chat's status bar: terse, normal or verbose. Like thinking effort
    // the level belongs to the chat, is saved with it, and travels with a remote chat to the
    // device that answers it. See ResponseVerbosity for what each level sends.
    // ============================================================================

    /// <summary>The dropdown's choices.</summary>
    public IReadOnlyList<string> VerbosityOptions => ResponseVerbosity.Options;

    /// <summary>The active chat's level as the dropdown shows it; never empty.</summary>
    [ObservableProperty]
    private string _activeChatVerbosity = ResponseVerbosity.Normal;

    /// <summary>Set while the dropdown is being pointed at a chat, so that is not taken for a choice.</summary>
    private bool _syncingActiveChatVerbosity;

    /// <summary>
    /// Shows the session's stored level in the dropdown without writing anything back, for
    /// when the active chat changes or a saved state is reloaded.
    /// </summary>
    private void SyncActiveChatVerbosity(ChatSessionState? session)
    {
        var level = ResponseVerbosity.Display(session?.Verbosity);
        AutomatonDebug.Log($"[MainWindowViewModel] {nameof(SyncActiveChatVerbosity)} - sessionKey={session?.Key ?? "(none)"}, verbosity={level}");

        _syncingActiveChatVerbosity = true;
        try
        {
            ActiveChatVerbosity = level;
        }
        finally
        {
            _syncingActiveChatVerbosity = false;
        }
    }

    partial void OnActiveChatVerbosityChanged(string value)
    {
        if (_syncingActiveChatVerbosity)
        {
            return;
        }

        // A ComboBox clears its selection while its items are rebuilt; that is not a choice.
        if (string.IsNullOrWhiteSpace(value))
        {
            AutomatonDebug.Log($"[MainWindowViewModel] {nameof(OnActiveChatVerbosityChanged)} - empty selection ignored");
            return;
        }

        _ = ApplyActiveChatVerbosityAsync(value);
    }

    /// <summary>Stores the chosen level on the active chat and saves it with the chat.</summary>
    private async Task ApplyActiveChatVerbosityAsync(string value)
    {
        var session = _currentChatSession;
        AutomatonDebug.Log($"[MainWindowViewModel] Enter {nameof(ApplyActiveChatVerbosityAsync)} - sessionKey={session?.Key ?? "(none)"}, chosen={value}, current={ResponseVerbosity.Display(session?.Verbosity)}");

        if (session == null)
        {
            AutomatonDebug.LogWarning($"[MainWindowViewModel] Exit {nameof(ApplyActiveChatVerbosityAsync)} - no active chat");
            return;
        }

        // A transcript-only session shows its owner's level but must not write settings back.
        if (session.IsReadOnly)
        {
            AutomatonDebug.Log($"[MainWindowViewModel] Exit {nameof(ApplyActiveChatVerbosityAsync)} - session is read-only");
            SyncActiveChatVerbosity(session);
            return;
        }

        var level = ResponseVerbosity.Normalize(value);
        if (string.Equals(level, ResponseVerbosity.Normalize(session.Verbosity), System.StringComparison.Ordinal))
        {
            AutomatonDebug.Log($"[MainWindowViewModel] Exit {nameof(ApplyActiveChatVerbosityAsync)} - unchanged");
            return;
        }

        session.Verbosity = level;

        try
        {
            await SaveConversationStateAsync(session, updateMetadata: false);

            // A remote chat is answered by another device, which sends back the settings it
            // holds. One on a build from before this existed ignores the level and reports
            // none, and the dropdown follows it back to normal - say why, or the control just
            // looks broken.
            if (!string.Equals(ResponseVerbosity.Normalize(session.Verbosity), level, System.StringComparison.Ordinal))
            {
                var device = session.RemoteDevice?.DeviceName ?? "the device answering this chat";
                StatusText = $"Reply length not changed: {device} needs a newer Automaton build to support it";
                AutomatonDebug.LogWarning($"[MainWindowViewModel] Exit {nameof(ApplyActiveChatVerbosityAsync)} - {device} did not keep verbosity={ResponseVerbosity.Display(level)} (it reported {ResponseVerbosity.Display(session.Verbosity)}); it is on an older build");
                return;
            }

            StatusText = $"Reply length: {ResponseVerbosity.Display(level)}";
            AutomatonDebug.Log($"[MainWindowViewModel] Exit {nameof(ApplyActiveChatVerbosityAsync)} - saved verbosity={ResponseVerbosity.Display(level)}, remote={session.IsRemoteConversation}");
        }
        catch (System.Exception ex)
        {
            AutomatonDebug.LogError($"[MainWindowViewModel] {nameof(ApplyActiveChatVerbosityAsync)} - could not save: {ex.Message}");
        }
    }
}
