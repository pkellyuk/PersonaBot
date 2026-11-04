using Automaton.Cli.Pages;
using Automaton.Cli.Shell;

namespace Automaton.Cli.Services;

public partial class Application
{
    private volatile bool _readOnlyTools;
    internal bool ReadOnlyTools => _readOnlyTools;
    internal void ConfigureReadOnlyTools(AppShell shell)
    {
        shell.Chat.SetReadOnlyTools(_readOnlyTools);
        shell.LocalToolsReadOnly = () => _readOnlyTools;
        shell.ChangeLocalToolsReadOnly = enabled =>
        {
            _hostedWork.TryRun("change foreground tool policy", async _ => await SetReadOnlyToolsAsync(shell.Chat, enabled));
        };
    }
    internal async Task<bool> SetReadOnlyToolsAsync(ChatPage chat, bool enabled)
    {
        var applied = await _turns.TryActivateAsync(() =>
        {
            _readOnlyTools = enabled; chat.SetReadOnlyTools(enabled); chat.InvalidateReplySuggestion();
            chat.SetTransientStatus(enabled ? "Local foreground tools are read-only. Independent hosted/background jobs keep their own policy." : "Local foreground tools use standard permissions.");
            return Task.CompletedTask;
        }, _shutdown.Token);
        if (!applied) chat.SetTransientStatus("Stop the current turn or wait for chat switching before changing its tool policy.");
        return applied;
    }
    internal void GuardReadOnlyPeerSend()
    {
        if (_readOnlyTools && (_activeRemoteConversation != null || _activeRemoteSession != null))
            throw new CliReadOnlyViolationException("Read-only review cannot send prompts to a peer because its tool policy is owned by that host. View its history or choose a local chat.");
    }
}
