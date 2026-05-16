using System;
using System.Threading.Tasks;
using Avalonia.Threading;
using Automaton.Core.Interfaces;
using Automaton.Core.Services;
using Automaton.UI.Models;

namespace Automaton.UI.ViewModels;

public partial class MainWindowViewModel
{
    // ============================================================================
    // DREAM PROMPT INJECTION
    //
    // Structurally identical to AutomatonPrompt. The dream loop drives the same
    // ProcessAutomatonPromptAsync that powers Auto mode — the only differences are:
    //   - The gate is ActiveThreadDreamEnabled, not ActiveThreadAutomationEnabled.
    //   - The injected prompt comes from DreamLoopService instead of AutomatonLoopService.
    //   - CompleteIteration is fired on the dream service after each turn.
    // ============================================================================

    private async Task ToggleThreadDreamAsync(bool enable, bool injectImmediately = true)
    {
        if (_dreamControlService == null || _context == null || _activeChatThread == null)
        {
            AddErrorMessage("Dream mode is only available for an active project thread.");
            return;
        }

        AutomatonDebug.Log($"MainWindowViewModel.ToggleThreadDreamAsync: Entry - enable={enable}, thread={_activeChatThread.Name}");

        try
        {
            DreamControlResult result;

            if (enable)
            {
                result = await _dreamControlService.StartAsync(_context);
                StatusText = $"Dream mode ON - {_activeChatThread.Name}";
            }
            else
            {
                result = await _dreamControlService.StopAsync();
                StatusText = $"Thread: {_activeProject?.Name ?? "Workspace"} / {_activeChatThread.Name}";
            }

            if (result.Success)
            {
                AddSystemMessage(result.Message);
                _activeChatThread.IsDreamEnabled = enable;

                if (enable)
                {
                    // Sticky-mark this chat so it never shows up as a curation candidate
                    // in remember(source="chats"). A dream chat is dream-loop scaffolding,
                    // not meaningful conversation content. Once marked, stays marked even
                    // if Dream is later toggled off — the injected prompts remain in history.
                    if (!string.IsNullOrWhiteSpace(_activeChatThread.StateFilePath))
                    {
                        try
                        {
                            var dreamChatPersistence = new Core.Services.ConversationPersistenceService(
                                _activeChatThread.StateFilePath,
                                _activeProject?.FolderPath);
                            dreamChatPersistence.MarkExcludedFromDream();
                            AutomatonDebug.Log($"MainWindowViewModel.ToggleThreadDreamAsync: Marked stateId={_activeChatThread.StateFilePath} ExcludeFromDream=1");
                        }
                        catch (Exception ex)
                        {
                            AutomatonDebug.LogError($"MainWindowViewModel.ToggleThreadDreamAsync: MarkExcludedFromDream failed - {ex.Message}");
                        }
                    }

                    UpdateDreamLoopTimerState();
                    if (injectImmediately)
                    {
                        await TryInjectDreamPromptAsync();
                    }
                }
                else
                {
                    UpdateDreamLoopTimerState();
                }
            }
            else
            {
                AddErrorMessage(result.Message);
                SetActiveThreadDreamToggle(!enable);
                _activeChatThread.IsDreamEnabled = !enable;
                UpdateDreamLoopTimerState();
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"MainWindowViewModel.ToggleThreadDreamAsync: Failed - {ex.Message}");
            AddErrorMessage($"Failed to toggle dream mode: {ex.Message}");
            SetActiveThreadDreamToggle(!enable);
            _activeChatThread.IsDreamEnabled = !enable;
            UpdateDreamLoopTimerState();
        }

        AutomatonDebug.Log($"MainWindowViewModel.ToggleThreadDreamAsync: Exit");
    }

    private async Task StopDreamForCurrentThreadAsync(bool showErrors)
    {
        if (_dreamControlService == null)
        {
            return;
        }

        var status = _dreamControlService.GetStatus();
        if (!status.IsRunning)
        {
            if (_activeChatThread != null)
            {
                _activeChatThread.IsDreamEnabled = false;
            }
            SetActiveThreadDreamToggle(false);
            UpdateDreamLoopTimerState();
            return;
        }

        var result = await _dreamControlService.StopAsync();
        if (!result.Success && showErrors)
        {
            AddErrorMessage(result.Message);
        }

        if (_activeChatThread != null)
        {
            _activeChatThread.IsDreamEnabled = false;
        }

        SetActiveThreadDreamToggle(false);
        UpdateDreamLoopTimerState();
    }

    private void UpdateDreamLoopTimerState()
    {
        if (ShouldKeepDreamLoopTimerRunning())
        {
            if (!_dreamLoopTimer.IsEnabled)
            {
                _dreamLoopTimer.Start();
            }
        }
        else if (_dreamLoopTimer.IsEnabled)
        {
            _dreamLoopTimer.Stop();
        }
    }

    private async Task TryInjectDreamPromptAsync()
    {
        var session = _currentChatSession;
        if (session == null || _dreamControlService == null || _toolRegistry == null)
        {
            return;
        }

        if (!IsProjectThreadActive || !ActiveThreadDreamEnabled || _activeChatThread == null)
        {
            return;
        }

        if (IsProcessing || session.GenerationCancellation != null)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var injectedTurn = _dreamControlService.TryBeginIteration(session.Context.Directory, now);

        if (injectedTurn == null)
        {
            return;
        }

        // Source the prompt from Settings first so the user's saved template wins;
        // fall back to the DreamLoopService default carried on injectedTurn.Prompt.
        var customTemplate = _settingsService?.LoadDreamPromptTemplate();
        var effectivePrompt = string.IsNullOrWhiteSpace(customTemplate)
            ? injectedTurn.Prompt
            : customTemplate;

        AutomatonDebug.Log($"MainWindowViewModel.TryInjectDreamPromptAsync: Injecting dream prompt for {_activeChatThread.Name} (customTemplate={(string.IsNullOrWhiteSpace(customTemplate) ? "no" : "yes")})");

        Dispatcher.UIThread.Post(() =>
        {
            AutomatonDebug.Log($"[UIUPDATE] Appending dream injection message: {injectedTurn.SystemMessage}");
            Messages.Add(ChatMessage.SystemMessage(injectedTurn.SystemMessage));
            if (IsAtBottom)
            {
                OnRequestScrollToBottom();
            }
        });

        await Task.Delay(500);

        try
        {
            // Reuse the same per-turn processor that drives Auto mode. The processor
            // handles tool round-trips, streaming, compaction, and role continuation —
            // dream mode wants identical behaviour, only the injected prompt differs.
            await ProcessAutomatonPromptAsync(session, effectivePrompt);
        }
        finally
        {
            // CompleteIteration on the dream service so the 5-second cadence kicks in
            // for the next dream turn. ProcessAutomatonPromptAsync already completes the
            // automaton iteration; that call is a no-op when the dream service is the
            // one driving the loop.
            _dreamControlService.CompleteIteration(DateTimeOffset.UtcNow);

            // Re-fire the dream pump after the turn — if the toggle is still on, the
            // timer will pick up the next iteration. This mirrors the Auto recursive
            // call at the end of ProcessAutomatonPromptAsync.
            if (ActiveThreadDreamEnabled && ReferenceEquals(session, _currentChatSession))
            {
                UpdateDreamLoopTimerState();
            }
        }
    }
}
