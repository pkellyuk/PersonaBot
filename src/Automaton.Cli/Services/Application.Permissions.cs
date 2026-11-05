using Automaton.Cli.Pages;
using Automaton.Core.Interfaces;

namespace Automaton.Cli.Services;

public partial class Application
{
    private ChatPage? _permissionChat;
    // Read from this CLI profile at each request, rather than using the startup
    // AppConfig snapshot. Forwarded peer prompts explicitly disable approval.
    internal void ConfigurePermissionPolicy(ChatPage chat)
    {
        _permissionChat = chat;
        chat.ConfigurePermissionPolicy(() =>
        {
            var policy = _configService.LoadConfig().PermissionOverride;
            // Keep the next settings form's baseline in step with a policy
            // changed by another process; its later save still uses the normal
            // conflict-aware configuration merge.
            _appConfig.PermissionOverride = policy;
            return policy;
        });
    }

    internal void ConfigurePermissionPersistence(ChatPage chat, ToolContext context)
    {
        _permissionChat = chat;
        chat.SetPermissionModeSaveHandler(full =>
        {
            var persistence = _persistenceService;
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!_hostedWork.TryRun("CLI permission mode save", token => Task.Run(async () =>
            {
                try
                {
                    if (!await _turns.TryActivateAsync(async () =>
                    {
                        if (persistence == null || !ReferenceEquals(persistence, _persistenceService) ||
                            _activeRemoteConversation != null || _activeRemoteSession != null)
                            throw new InvalidOperationException("Reopen the local chat before changing its permission mode.");
                        using var lease = await BeginLocalConversationMutationAsync(context, token, chat);
                        token.ThrowIfCancellationRequested();
                        var state = CreateConversationState(context); state.FullPermissionMode = full;
                        if (!await _persistenceService!.SaveStateAsync(state)) throw new IOException("The chat permission mode could not be saved.");
                        // Commit the visible flag before releasing the switch/turn
                        // gate, so the next chat/turn cannot observe a stale flag.
                        chat.RestoreLocalPermissionMode(full);
                        chat.AddSystemMessage(full ? "Permission mode: FULL (auto-approve)." : "Permission mode: ASK (confirmation required).");
                    }, token)) throw new InvalidOperationException("Stop the current turn and wait before changing permission mode.");
                    completion.TrySetResult();
                }
                catch (Exception ex) { completion.TrySetException(ex); }
            }))) completion.TrySetException(new InvalidOperationException("The CLI is closing."));
            return completion.Task;
        });
    }
}
