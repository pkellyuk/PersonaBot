using Automaton.Core.Models;
using Automaton.Core.Models.Goals;
using Automaton.Core.Services.Goals;

namespace PersonaBot;

public sealed partial class PersonaBotView
{
    public CompanionReply CompanionPreferences(CompanionChatKey key, string? field, string? value)
    {
        var project = ExistingCompanionProject(key);
        if (field == "verbosity" && value != null && ReplyVerbosity.Options.Contains(value))
        {
            _settings.Verbosity = value;
            SaveChatPreferences();
        }
        else if (field == "effort" && (value == null || _settings.ThinkingLevels.Contains(value)))
        {
            _settings.ReasoningEffort = value;
            UpdateThinkingButton();
            SaveChatPreferences();
        }
        else if (field == "safe-mode" && value is "on" or "confirmed-off")
        {
            _settings.SetChatSafeMode(project, key.ChatId, enabled: value == "on");
            _refreshSafeMode?.Invoke();
        }
        else if (field != null) return new(Error: Loc.Text("That setting is unavailable on the PC."));
        return new(ChatPreferences: new(_settings.Model ?? "", ReplyVerbosity.Display(_settings.Verbosity),
            _settings.EffectiveThinkingEffort, ReplyVerbosity.Options, _settings.ThinkingLevels,
            _settings.IsChatSafeModeEnabled(project, key.ChatId)));
    }

    public async Task<CompanionReply> ManageCompanionChatAsync(CompanionChatKey key, string action, string? value,
        CancellationToken token)
    {
        var project = ExistingCompanionProject(key);
        if (_closing || _vmChanging || _switchingChat)
            return new(Error: Loc.Text("The PC is switching chats or VMs. Try again."));
        var persona = CompanionPersona(key);
        var store = _chatStore?.ProjectId == project ? _chatStore : OpenChatStore(persona);
        var chat = store.Chats.FirstOrDefault(item => item.Id == key.ChatId);
        if (chat == null) return new(Error: Loc.Text("This chat is no longer available."));
        if (action == "delete-chat")
        {
            if (BackgroundRunFor(store, chat.Id) != null)
                return new(Error: Loc.Text("Stop this chat’s background run before deleting it."));
            if (ReferenceEquals(store, _chatStore) && store.ActiveId == chat.Id)
                await SwitchChatAsync(null, chat.Id);
            else
            {
                await ReleaseChatScreenAsync(chat.Id);
                token.ThrowIfCancellationRequested();
                if (IsCompanionChatOpen(project, chat.Id) || CompanionRun(project, chat.Id) != null)
                    return new(Error: Loc.Text("This chat was opened on the PC. Try again."));
                DeleteChat(store, chat.Id);
            }
            if (ChatStore.ExistingChat(project, chat.Id)) return new(Error: Loc.Text("The PC could not delete this chat."));
            RefreshChatList();
            return new(Notice: Loc.Text("Chat deleted"));
        }

        switch (action)
        {
            case "rename-chat" when value is { Length: > 0 and <= 140 } && !string.IsNullOrWhiteSpace(value):
                store.Rename(chat.Id, value);
                break;
            case "pin-chat" when value is "pin" or "unpin":
                store.Pin(chat.Id, value == "pin");
                break;
            case "move-chat" when value is "up" or "down":
                var chats = store.Chats.Where(item => item.Pinned == chat.Pinned).ToList();
                var next = chats.FindIndex(item => item.Id == chat.Id) + (value == "up" ? -1 : 1);
                if (next < 0 || next >= chats.Count) return new(Error: Loc.Text("The chat is already at the end of its group."));
                store.Move(chat.Id, chats[next].Id, after: value == "down");
                break;
            default:
                return new(Error: Loc.Text("That chat action is unavailable."));
        }
        if (ReferenceEquals(store, _chatStore)) RefreshChatList();
        return new(Chats: CompanionChats().Take(500).ToArray());
    }

    public async Task<CompanionReply> RunCompanionCommandAsync(CompanionChatKey key, string text, string? goalId,
        Guid requestId, CancellationToken token)
    {
        var project = ExistingCompanionProject(key);
        if (ComposerCommands.Parse(text) is not { } parsed) return new(Error: Loc.Text("Enter a slash command."));
        try
        {
            return await ExecuteAsync(parsed.Command, parsed.Argument);
        }
        catch (Exception ex) when (ex is GoalRuleException or GoalNotFoundException or Microsoft.Data.Sqlite.SqliteException)
        {
            return new(Error: ex.Message);
        }

        async Task<CompanionReply> ExecuteAsync(ComposerCommand command, string argument)
        {
            if (command == ComposerCommand.Stop)
            {
                StopFromCompanion(key);
                return new(Notice: Loc.Text("Stop requested"));
            }
            if (command is ComposerCommand.Goals or ComposerCommand.GoalStatus)
                return ReadCompanionWork(project, key.ChatId);
            if (command is not (ComposerCommand.Clear or ComposerCommand.AchieveGoal or ComposerCommand.PauseGoal or ComposerCommand.ResumeGoal))
                return new(Error: Loc.Text("This command is unavailable on the PC."));

            if (_companionMessages.Contains(requestId)) return new();
            var store = await OpenCompanionChatAsync(key, token);
            if (_companionMessages.Contains(requestId)) return new();
            if (command == ComposerCommand.Clear)
            {
                RememberCompanionMessage(requestId);
                await SwitchChatAsync(null, clear: true);
                return new(Notice: Loc.Text("Chat cleared"));
            }
            var run = _current;
            var runningGoal = run is { GoalId: not null } && !run.Cancel.IsCancellationRequested ? run : null;
            if (command == ComposerCommand.PauseGoal)
            {
                if (runningGoal == null) return new(Error: Loc.Text("There’s no running goal to pause."));
                RememberCompanionMessage(requestId);
                _ = PauseDesktopAsync();
                return new(Notice: Loc.Text("Pause requested"));
            }
            if (command == ComposerCommand.ResumeGoal && runningGoal != null)
            {
                if (goalId != null && goalId != runningGoal.GoalId) return new(Error: Loc.Text("Another goal is already running."));
                if (_pauseReady) ResumeDesktop();
                RememberCompanionMessage(requestId);
                return new(Notice: Loc.Text("Goal resumed"));
            }
            if (command == ComposerCommand.ResumeGoal)
            {
                var scope = ChatGoals.ScopeId(project, key.ChatId);
                var service = ChatGoals.Open();
                var choices = service.ListGoals(GoalCaller.ForHuman(scope, scope))
                    .Where(row => row.Goal.Status is GoalStatus.Active or GoalStatus.Blocked or GoalStatus.Backlog)
                    .ToArray();
                var focus = goalId ?? service.GetBinding(scope);
                var next = choices.FirstOrDefault(row => row.Goal.Id == focus)
                    ?? (goalId == null && choices.Length == 1 ? choices[0] : null);
                if (next == null)
                {
                    if (goalId != null || choices.Length == 0) return new(Error: Loc.Text("There’s no matching goal to resume."));
                    var work = ReadCompanionWork(project, key.ChatId, choices.Select(row => row.Goal.Id).ToHashSet());
                    return work with { Notice = Loc.Text("Choose a goal to resume") };
                }
                goalId = next.Goal.Id;
                argument = $"Work toward goal: {next.Goal.Title}";
            }
            string? error = null;
            _ = StartChatGoalAsync(store, key.ChatId, argument, message => { error = message; SetStatus(message); }, goalId);
            if (error != null) return new(Error: error);
            RememberCompanionMessage(requestId);
            return new(Notice: command == ComposerCommand.ResumeGoal ? Loc.Text("Goal resumed") : Loc.Text("Goal started"));
        }
    }

    private CompanionReply ReadCompanionWork(string project, string chatId, IReadOnlySet<string>? selected = null)
    {
        var service = ChatGoals.Open();
        var scope = ChatGoals.ScopeId(project, chatId);
        var caller = GoalCaller.ForHuman(scope, scope);
        var live = CompanionRun(project, chatId);
        var goals = service.ListGoals(caller).Where(row => selected == null || selected.Contains(row.Goal.Id)).Take(20).Select(row =>
        {
            var goal = service.GetGoal(caller, row.Goal.Id);
            var status = live?.GoalId == goal.Id ? RunStatus(live).Label : goal.Status.ToString();
            var tasks = goal.Tasks.OrderBy(task => task.Ordinal).Take(25).Select(task => new CompanionWorkItem(
                TaskPreview(task.Description, 360) ?? "", task.Status.ToString(),
                TaskPreview(string.Join("\n", new[] { task.BlockedReason, task.Evidence, task.Note }.Where(value => !string.IsNullOrWhiteSpace(value))), 300)))
                .ToArray();
            var criteria = goal.Criteria.OrderBy(criterion => criterion.Ordinal).Take(12)
                .Select(criterion => new CompanionWorkItem(TaskPreview(criterion.Description, 300) ?? "",
                    criterion.Status.ToString(), TaskPreview(criterion.Evidence, 230))).ToArray();
            return new CompanionGoal(goal.Id, TaskPreview(goal.Title, 300) ?? "", status, row.Progress.Describe(),
                tasks, TaskPreview(row.Progress.WhyNothingRunnable, 450), TaskPreview(goal.Description, 800), criteria);
        }).ToArray();
        var checklist = _tools?.TaskLists?.Get(chatId).Take(80).Select(item =>
            new CompanionWorkItem(TaskPreview(item.Text, 500) ?? "", item.Status)).ToArray();
        return new(Goals: goals, Tasks: checklist ?? []);
    }

    private static string? TaskPreview(string? value, int limit) =>
        value == null || value.Length <= limit ? value : value[..limit] + "…";
}
