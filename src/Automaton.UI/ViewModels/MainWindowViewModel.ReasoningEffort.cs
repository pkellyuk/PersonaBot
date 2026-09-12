using System.Threading.Tasks;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.UI.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Automaton.UI.ViewModels;

public partial class MainWindowViewModel
{
    // ============================================================================
    // PER-CHAT REASONING EFFORT
    //
    // One button in the composer, cycling low -> medium -> high -> xhigh -> off. The level
    // belongs to the chat, not the app, so two threads against the same model can
    // think at different depths, and a thread remembers its depth across restarts.
    // ============================================================================

    /// <summary>
    /// The active chat's stored level, or empty when it has never been set and the
    /// provider's own configuration decides.
    /// </summary>
    [ObservableProperty]
    private string _activeChatReasoningEffort = string.Empty;

    /// <summary>
    /// Button face. Deliberately short - it sits in a crowded composer row.
    /// </summary>
    public string ActiveChatReasoningEffortLabel =>
        string.IsNullOrEmpty(ActiveChatReasoningEffort)
            ? "Effort auto"
            : $"Effort {ActiveChatReasoningEffort}";

    /// <summary>
    /// Names the rungs this model actually has rather than a fixed list, since the ladder
    /// is now per model — DeepSeek's is none/low/high/max, llama.cpp's is whatever its chat
    /// template branches on.
    /// </summary>
    public string ActiveChatReasoningEffortTooltip
    {
        get
        {
            var ladder = string.Join(", ", LevelsForSession(_currentChatSession));

            return string.IsNullOrEmpty(ActiveChatReasoningEffort)
                ? $"Thinking effort: whatever this provider is configured with. Click to cycle {ladder}."
                : $"Thinking effort for this chat: {ActiveChatReasoningEffort}. Click to cycle {ladder}.";
        }
    }

    partial void OnActiveChatReasoningEffortChanged(string value)
    {
        OnPropertyChanged(nameof(ActiveChatReasoningEffortLabel));
        OnPropertyChanged(nameof(ActiveChatReasoningEffortTooltip));
    }

    /// <summary>
    /// The thinking ladder configured for whatever model this chat is pointed at, falling
    /// back to the default when the chat, the config or the provider cannot be resolved —
    /// the button must still cycle something.
    /// </summary>
    private IReadOnlyList<string> LevelsForSession(ChatSessionState? session)
    {
        try
        {
            var config = LoadCurrentAppConfig();
            if (config == null || session == null)
            {
                return ReasoningEffortSettings.CycleOrder;
            }

            var selection = ResolveSessionChatModelSelection(config, session, out _);
            return ReasoningEffortSettings.LevelsFor(selection.ProviderConfig);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"[MainWindowViewModel] {nameof(LevelsForSession)} - falling back to the default ladder: {ex.Message}");
            return ReasoningEffortSettings.CycleOrder;
        }
    }

    /// <summary>
    /// Pushes the session's stored level onto the button without writing anything back,
    /// for use when the active chat changes or a saved state is reloaded.
    /// </summary>
    private void SyncActiveChatReasoningEffort(ChatSessionState? session)
    {
        var effort = ReasoningEffortSettings.Normalize(session?.ReasoningEffort);
        AutomatonDebug.Log($"[MainWindowViewModel] {nameof(SyncActiveChatReasoningEffort)} - sessionKey={session?.Key ?? "(none)"}, effort={effort ?? "(provider default)"}");
        ActiveChatReasoningEffort = effort ?? string.Empty;
    }

    /// <summary>
    /// Steps the active chat to the next level, applies it to the provider used for the
    /// next request, and persists it with the chat.
    /// </summary>
    [RelayCommand]
    private async Task CycleActiveChatReasoningEffortAsync()
    {
        var session = _currentChatSession;
        AutomatonDebug.Log($"[MainWindowViewModel] Enter {nameof(CycleActiveChatReasoningEffortAsync)} - sessionKey={session?.Key ?? "(none)"}, current={session?.ReasoningEffort ?? "(provider default)"}");

        if (session == null)
        {
            AutomatonDebug.LogWarning($"[MainWindowViewModel] Exit {nameof(CycleActiveChatReasoningEffortAsync)} - no active chat");
            return;
        }

        // Transcript-only sessions (a Director worker opened from the roster) show the
        // level their owner set, but must not write chat settings back to it.
        if (session.IsReadOnly)
        {
            AutomatonDebug.Log($"[MainWindowViewModel] Exit {nameof(CycleActiveChatReasoningEffortAsync)} - session is read-only");
            return;
        }

        // Cycle the ladder the selected model actually understands. Sending it a level it
        // does not define is silently ignored rather than rejected, so a button offering
        // rungs the model has never heard of looks like it works and does nothing.
        var next = ReasoningEffortSettings.Next(session.ReasoningEffort, LevelsForSession(session));
        session.ReasoningEffort = next;
        SyncActiveChatReasoningEffort(session);
        AutomatonDebug.Log($"[MainWindowViewModel] {nameof(CycleActiveChatReasoningEffortAsync)} - level is now {next}, remote={session.IsRemoteConversation}");

        // A local chat holds its own provider instance, built from the config plus this
        // level; rebuild it so the very next request carries the change. A remote chat is
        // answered on the other device, which reads the level off the state it saves.
        if (!session.IsRemoteConversation)
        {
            await EnsureChatModelAppliedAsync(session);
        }

        await SaveConversationStateAsync(session, updateMetadata: false);

        StatusText = string.IsNullOrEmpty(ActiveChatReasoningEffort)
            ? "Thinking effort: provider default"
            : $"Thinking effort: {ActiveChatReasoningEffort}";

        AutomatonDebug.Log($"[MainWindowViewModel] Exit {nameof(CycleActiveChatReasoningEffortAsync)} - saved level={next}");
    }
}
