using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Automaton.AI.Interfaces;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.UI.Models;
using Automaton.UI.Services;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Automaton.UI.ViewModels;

public partial class MainWindowViewModel
{
    // ============================================================================
    // AUTOMATION AND COMPACTION METHODS
    // ============================================================================

        private async Task StopAutomationForCurrentThreadAsync(bool showErrors)
        {
            if (_automatonControlService == null)
            {
                return;
            }

            var status = _automatonControlService.GetStatus();
            if (!status.IsRunning)
            {
                if (_activeChatThread != null)
                {
                    _activeChatThread.IsAutomationEnabled = false;
                }
                SetActiveThreadAutomationToggle(false);
                UpdateAutomationLoopTimerState();
                return;
            }

            var result = await _automatonControlService.StopAsync();
            if (!result.Success && showErrors)
            {
                AddErrorMessage(result.Message);
            }

            if (_activeChatThread != null)
            {
                _activeChatThread.IsAutomationEnabled = false;
            }

            SetActiveThreadAutomationToggle(false);
            UpdateAutomationLoopTimerState();
        }

        private async Task ToggleThreadAutomationAsync(bool enable)
        {
            if (_automatonControlService == null || _context == null || _activeChatThread == null)
            {
                AddErrorMessage("Thread automation is only available for an active project thread.");
                return;
            }

            try
            {
                AutomatonControlResult result;

                if (enable)
                {
                    // Start autonomous mode
                    result = await _automatonControlService.StartAsync(_context);
                    StatusText = $"Auto mode ON - {_activeChatThread.Name}";
                }
                else
                {
                    // Stop autonomous mode
                    result = await _automatonControlService.StopAsync();
                    StatusText = $"Thread: {_activeProject?.Name ?? "Workspace"} / {_activeChatThread.Name}";
                }

                // Display the result message
                if (result.Success)
                {
                    AddSystemMessage(result.Message);
                    _activeChatThread.IsAutomationEnabled = enable;

                    // If enabling, immediately try to inject the first automaton prompt
                    if (enable)
                    {
                        UpdateAutomationLoopTimerState();
                        await TryInjectAutomatonPromptAsync();
                    }
                    else
                    {
                        UpdateAutomationLoopTimerState();
                    }
                }
                else
                {
                    AddErrorMessage(result.Message);
                    // If the operation failed, revert the switch
                    SetActiveThreadAutomationToggle(!enable);
                    _activeChatThread.IsAutomationEnabled = !enable;
                    UpdateAutomationLoopTimerState();
                }
            }
            catch (Exception ex)
            {
                AddErrorMessage($"Failed to toggle thread automaton mode: {ex.Message}");
                // Revert the switch on error
                SetActiveThreadAutomationToggle(!enable);
                _activeChatThread.IsAutomationEnabled = !enable;
                UpdateAutomationLoopTimerState();
            }
        }

        private static string BuildCompactionTranscript(IReadOnlyList<Message> messages, ConversationCompressionSettings settings)
        {
            var builder = new StringBuilder();
            var maxCharacters = Math.Max(settings.SummaryMaxCharacters * 4, 12000);

            foreach (var message in messages)
            {
                var role = string.IsNullOrWhiteSpace(message.Role) ? "message" : message.Role;
                builder.Append(role);
                builder.AppendLine(":");

                if (!string.IsNullOrWhiteSpace(message.Content))
                {
                    builder.AppendLine(message.Content.Trim());
                }

                foreach (var part in message.Parts)
                {
                    if (!string.IsNullOrWhiteSpace(part.Text))
                    {
                        builder.Append('[');
                        builder.Append(part.Type ?? "part");
                        builder.Append("] ");
                        builder.AppendLine(part.Text.Trim());
                    }

                    if (!string.IsNullOrWhiteSpace(part.Tool))
                    {
                        builder.Append("[tool] ");
                        builder.Append(part.Tool);

                        var inputSummary = CompressionSupport.SummarizeToolInput(part.State?.Input);
                        if (!string.IsNullOrWhiteSpace(inputSummary))
                        {
                            builder.Append(" ");
                            builder.Append(inputSummary);
                        }

                        if (!string.IsNullOrWhiteSpace(part.State?.Title))
                        {
                            builder.Append(" title=");
                            builder.Append(CompressionSupport.Truncate(part.State.Title, 80));
                        }

                        builder.AppendLine();

                        if (!string.IsNullOrWhiteSpace(part.State?.Output))
                        {
                            builder.AppendLine(CompressionSupport.Truncate(part.State.Output, 800));
                        }

                        if (!string.IsNullOrWhiteSpace(part.State?.Error))
                        {
                            builder.Append("[tool-error] ");
                            builder.AppendLine(CompressionSupport.Truncate(part.State.Error, 400));
                        }
                    }
                }

                builder.AppendLine();

                if (builder.Length >= maxCharacters)
                {
                    builder.AppendLine("[Transcript truncated for compaction prompt]");
                    break;
                }
            }

            return builder.ToString().Trim();
        }

        private async Task<(bool Applied, int StartingTokens, int FinalTokens, int TriggerTokens, int LimitTokens, int Passes, bool StillOverLimit)> CompactContextToFitIfNeededAsync(
            ToolContext context,
            bool force = false,
            CancellationToken cancellationToken = default)
        {
            if (_compressionSettings == null)
            {
                return (false, 0, 0, 0, 0, 0, false);
            }

            var limitTokens = _compressionSettings.ContextLimitTokens;
            var triggerTokens = _compressionSettings.GetCompressionTriggerTokens();
            var startingTokens = ConversationContextCompressor.EstimateTokens(context.Messages);
            var finalTokens = startingTokens;

            if (!force && startingTokens <= triggerTokens)
            {
                return (false, startingTokens, finalTokens, triggerTokens, limitTokens, 0, false);
            }

            var applied = false;
            var previousTokens = int.MaxValue;
            var passes = 0;

            while (passes < 8)
            {
                var result = force
                    ? await ConversationContextCompressor.ForceCompactAsync(
                        context,
                        _compressionSettings,
                        GenerateCompactionSummaryAsync,
                        cancellationToken)
                    : await ConversationContextCompressor.CompressIfNeededAsync(
                        context,
                        _compressionSettings,
                        GenerateCompactionSummaryAsync,
                        cancellationToken);

                if (!result.Applied)
                {
                    break;
                }

                applied = true;
                passes++;
                triggerTokens = result.TriggerTokens;
                finalTokens = ConversationContextCompressor.EstimateTokens(context.Messages);

                if (finalTokens <= triggerTokens)
                {
                    return (true, startingTokens, finalTokens, triggerTokens, limitTokens, passes, false);
                }

                if (finalTokens >= previousTokens)
                {
                    break;
                }

                previousTokens = finalTokens;
                force = false;
            }

            return (applied, startingTokens, finalTokens, triggerTokens, limitTokens, passes, finalTokens > triggerTokens);
        }

        private bool ShouldRunCompaction(ToolContext context, bool force = false)
        {
            if (_compressionSettings == null)
            {
                return false;
            }

            if (force)
            {
                return true;
            }

            var triggerTokens = _compressionSettings.GetCompressionTriggerTokens();
            var estimatedTokens = ConversationContextCompressor.EstimateTokens(context.Messages);
            return estimatedTokens > triggerTokens;
        }

        private async Task<RoleExecutionContext> BuildRoleExecutionContextAsync(ChatSessionState session, string latestUserMessage)
        {
            var latestAssistantMessage = session.Context.Messages
                .LastOrDefault(message => string.Equals(message.Role, "assistant", StringComparison.OrdinalIgnoreCase))
                ?.Content ?? string.Empty;

            var gitSnapshot = await CaptureGitWorkingTreeSnapshotAsync(session.Context.Directory, session.Context.CancellationToken).ConfigureAwait(false);
            return new RoleExecutionContext(latestUserMessage, latestAssistantMessage, gitSnapshot);
        }

        private void RefreshSystemPromptIfSafe(ChatSessionState session)
        {
            var systemMessage = session.Context.Messages.FirstOrDefault(message =>
                string.Equals(message.Role, "system", StringComparison.OrdinalIgnoreCase));
            if (systemMessage == null)
            {
                session.Context.Messages.Insert(0, new Message
                {
                    Id = Guid.NewGuid().ToString(),
                    Role = "system",
                    Content = GetSystemPrompt(_activeProject)
                });
                return;
            }

            if (systemMessage.Content.Contains("[Compressed", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            systemMessage.Content = GetSystemPrompt(_activeProject);
        }

        private async Task ApplySystemPromptChangeAsync()
        {
            if (_chatSessions.Count == 0)
            {
                return;
            }

            foreach (var session in _chatSessions.Values.ToList())
            {
                RefreshSystemPromptIfSafe(session);

                if (session.IsRemoteConversation || _serviceProvider != null)
                {
                    await ConfigureProtocolSystemPromptAsync(session).ConfigureAwait(false);
                }
                else
                {
                    await SaveConversationStateAsync(session, updateMetadata: false).ConfigureAwait(false);
                }
            }
        }

        private string GetSystemPrompt(Project? project = null)
        {
            return BuildBaseSystemPrompt(project);
        }

        private void UpdateAutomationLoopTimerState()
        {
            if (ShouldKeepAutomationLoopTimerRunning())
            {
                if (!_automationLoopTimer.IsEnabled)
                {
                    _automationLoopTimer.Start();
                }
            }
            else if (_automationLoopTimer.IsEnabled)
            {
                _automationLoopTimer.Stop();
            }
        }

}
