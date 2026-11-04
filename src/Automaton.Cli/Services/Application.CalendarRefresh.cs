using Automaton.Core.Services;
using Automaton.AI.Interfaces;
using Automaton.Cli.Pages;
using Automaton.Core.Interfaces;
using Microsoft.Data.Sqlite;

namespace Automaton.Cli.Services;

public partial class Application
{
    private readonly CliCalendarConversationRefresh _calendarRefresh = new();
    private Action<IAIProvider>? _setLocalProvider;

    private async Task<IDisposable?> BeginLocalConversationMutationAsync(ToolContext context, CancellationToken token,
        ChatPage? chat = null, Action<IAIProvider>? setProvider = null)
    {
        var persistence = _persistenceService;
        // Slash commands and final saves already run under the turn's lease.
        if (persistence == null || persistence.OwnsTurnGate) return null;
        chat ??= _permissionChat;
        var stateId = persistence.StateId;
        var revision = await _calendarRefresh.RevisionAsync(stateId, token);
        var lease = await persistence.BeginTurnAsync(token, revision, chat == null ? null : async (fresh, saved) =>
        {
            var source = new CliWorkspaceService().ResolveChat(stateId);
            var location = CliConversationLocation.Resolve(ConfigDatabase.Instance, saved, context.Directory, source.ProjectId);
            var provider = await ActivateLocalChatAsync(chat, context, new(fresh, saved, location), source, refreshSameChat: true);
            (setProvider ?? _setLocalProvider)?.Invoke(provider);
            chat.AddSystemMessage("Reloaded this chat after its scheduled run.");
        });
        if (revision.HasValue) _calendarRefresh.Consumed(stateId, revision.Value);
        return lease;
    }

    private void ObserveCalendarRun(string taskId, bool running)
    {
        try
        {
            // The run's actual target is authoritative even if its definition
            // was edited during execution. No peer or other host is contacted.
            var database = ConfigDatabase.Instance;
            var run = database.Query("SELECT Id,SessionId FROM CalendarRuns WHERE TaskId=@id ORDER BY StartedAt DESC, Id DESC LIMIT 1",
                new SqliteParameter("@id", taskId)).FirstOrDefault();
            var stateId = run?["SessionId"] as string;
            var runId = run?["Id"] as string;
            var active = stateId != null && _activeRemoteConversation == null && _activeRemoteSession == null && _persistenceService?.StateId == stateId;
            if (running)
            {
                if (active && runId != null) _calendarRefresh.Started(taskId, stateId!, runId);
            }
            else
            {
                var revision = active ? database.ExecuteScalar<long>("SELECT Revision FROM ConversationState WHERE Id=@id", new SqliteParameter("@id", stateId)) : (long?)null;
                _calendarRefresh.Finished(taskId, stateId, runId, revision, active);
            }
        }
        catch (Exception error)
        {
            _calendarRefresh.Finished(taskId, null, null, null, false);
            AutomatonDebug.LogWarning($"CLI calendar refresh could not observe the run: {error.Message}");
        }
    }
}
