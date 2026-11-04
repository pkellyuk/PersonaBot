using Automaton.AI.Interfaces;
using Automaton.Cli.Pages;
using Automaton.Core.Interfaces;
using Automaton.Core.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Automaton.Cli.Services;

public partial class Application
{
    private CliReplySuggestionRequest? _replySuggestionRequest;
    private (string Id, string Role, string Content)[]? _replySuggestionContext;
    private (string Provider, string Model, string? Effort)? _replySuggestionSelection;

    internal void StartReplySuggestion(ChatPage chat, ToolContext context)
    {
        Func<CancellationToken, Task<Automaton.Core.Models.ReplySuggestionBody>> generate;
        Func<bool> current;
        if (_activeRemoteConversation is { } peer && _remoteConversations != null)
        {
            if (peer.Transcript?.IsProcessing != false || ReplySuggestions.SkipReason(CliRemoteConversationClient.Messages(peer.Transcript)) != null) return;
            var revision = peer.Transcript.Revision;
            current = () => _activeRemoteConversation is { } active && active.BindingId == peer.BindingId &&
                active.Transcript?.Revision == revision && active.Transcript.IsProcessing == false;
            generate = token => _remoteConversations.SuggestAsync(peer.DeviceId, peer.DeviceName, peer.StateId, peer.DisplayName, peer.WorkingDirectory, token);
        }
        else
        {
            var request = _replySuggestionRequest; var signature = _replySuggestionContext;
            var selection = _replySuggestionSelection;
            _replySuggestionRequest = null; _replySuggestionContext = null; _replySuggestionSelection = null;
            var persistence = _persistenceService;
            if (request == null || signature == null || selection == null || persistence == null || _activeRemoteSession != null) return;
            bool SameContext()
            {
                try { return selection == (_llmConfig.Provider, _llmConfig.Model, _reasoningEffort) && signature.SequenceEqual(context.Messages.Select(message => (message.Id, message.Role, message.Content))); }
                catch (InvalidOperationException) { return false; }
            }
            if (!SameContext()) return;
            current = () => ReferenceEquals(_persistenceService, persistence) && _activeRemoteConversation == null && _activeRemoteSession == null && SameContext();
            generate = token => request.GenerateAsync(_serviceProvider.GetRequiredService<IProviderFactory>(), token);
        }
        _hostedWork.TryRun("CLI reply suggestion", token => Task.Run(() => chat.GenerateReplySuggestionAsync(generate, token, current)));
    }
}
