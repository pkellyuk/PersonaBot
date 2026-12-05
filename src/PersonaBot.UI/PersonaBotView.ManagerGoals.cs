using System.Diagnostics;
using Automaton.Core.Models;
using Automaton.Core.Models.Goals;
using Automaton.Core.Services.Goals;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;

namespace PersonaBot;

public sealed partial class PersonaBotView
{
    private sealed record ManagerGoalView(GoalHeader Header, GoalRun Run, bool WorkingHere, bool NeedsHuman)
    {
        public TrackedGoal Goal => Header.Goal;
    }

    private sealed record ManagerBotState(CompanionChat Chat, ManagerGoalView[] Goals, string? Question);
    private sealed record ManagerPromptAttempt(long WorkRevision, int Count, long At);
    private sealed record WorkerRelay(bool Sent, string? Reply = null, string? Status = null);

    private readonly Dictionary<CompanionChatKey, string> _managerReports = [];
    private readonly Dictionary<string, ManagerPromptAttempt> _managerAttempts = new(StringComparer.Ordinal);
    private ManagerSupervision _managerSupervision = new();
    private string? _managerSettingsMachine;
    private bool _managerDispatching;
    private bool _managerChecking;

    private void LoadManagerSupervision()
    {
        if (_preview || _machine == null || _managerSettingsMachine == _machine.Id) return;
        try { _managerSupervision = ManagerSupervision.Load(_machine.Id); }
        catch (Exception ex)
        {
            Trace.TraceWarning($"Could not load Manager settings: {ex.GetType().Name}");
            _managerSupervision = new();
        }
        _managerSettingsMachine = _machine.Id;
        _managerReports.Clear();
        _managerAttempts.Clear();
    }

    private static string ManagerModeLabel(ManagerMode mode) => mode switch
    {
        ManagerMode.Report => Loc.Text("Report"),
        ManagerMode.GetItDone => Loc.Text("Get it done"),
        _ => Loc.Text("Check-ins off")
    };

    private void ShowManagerSettings()
    {
        LoadManagerSupervision();
        if (_managerSettingsMachine == null || _managerModeButton == null) return;
        var flyout = new Flyout { Placement = PlacementMode.Bottom };
        var interval = new Slider
        {
            Minimum = ManagerSupervision.MinimumMinutes, Maximum = ManagerSupervision.MaximumMinutes,
            Value = _managerSupervision.Minutes, TickFrequency = 1, IsSnapToTickEnabled = true
        };
        AutomationProperties.SetName(interval, Loc.Text("Check-in interval in minutes"));
        var cadence = UiKit.Hint("");
        void LabelInterval() => cadence.Text = Loc.Format("Check every {0} min", (int)interval.Value);
        LabelInterval();
        interval.PropertyChanged += (_, e) => { if (e.Property == RangeBase.ValueProperty) LabelInterval(); };
        var modes = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var mode in Enum.GetValues<ManagerMode>()) modes.Items.Add(ManagerModeLabel(mode));
        modes.SelectedIndex = (int)_managerSupervision.Mode;
        flyout.Content = new StackPanel
        {
            MinWidth = 238, Spacing = 8,
            Children =
            {
                modes, cadence, interval,
                UiKit.Hint(Loc.Text("Report shows progress. Get it done also prompts bots that need a next step.")),
                Button(Loc.Text("Apply"), () =>
                {
                    if (modes.SelectedIndex < 0 || _machine?.Id != _managerSettingsMachine) return;
                    var settings = new ManagerSupervision((ManagerMode)modes.SelectedIndex, (int)interval.Value);
                    try
                    {
                        settings.Save(_managerSettingsMachine!);
                        _managerSupervision = settings;
                        _managerReports.Clear();
                        ScheduleManagerCheck();
                    }
                    catch (Exception ex)
                    {
                        Trace.TraceWarning($"Could not save Manager settings: {ex.GetType().Name}");
                        SetStatus(Loc.Text("Check-in settings could not be saved."));
                    }
                    flyout.Hide();
                }, ButtonKind.Primary)
            }
        };
        flyout.ShowAt(_managerModeButton);
    }

    private (string Project, GoalCaller Caller) ManagerGoalScope(CompanionChatKey key)
    {
        var project = ExistingCompanionProject(key);
        var scope = ChatGoals.ScopeId(project, key.ChatId);
        return (project, GoalCaller.ForHuman(scope, scope));
    }

    private ManagerBotState ReadManagerBotState(CompanionChat chat, bool includeBacklog = false)
    {
        var (project, caller) = ManagerGoalScope(chat.Key);
        var headers = ChatGoals.Open().ListGoals(caller)
            .Where(row => row.Goal.Status != GoalStatus.Cancelled && (includeBacklog || row.Goal.Status != GoalStatus.Backlog)).ToArray();
        var live = CompanionRun(project, chat.Key.ChatId);
        string? question = null;
        if (live == null && headers.Any(row => row.Goal.IsActive))
        {
            var last = CompanionHistory(chat.Key, before: null).Messages?.LastOrDefault(message => message.Role is "PersonaBot" or "You" or "Manager");
            if (last is { Role: "PersonaBot" } && BotNewsFor(last.Text) is { Kind: BotNewsKind.NeedsYou } news)
                question = news.Line;
        }
        var liveGoals = live?.Chat.RunGoalIds;
        var goals = headers.Select(row => new ManagerGoalView(row, ChatGoals.RunOf(row.Goal.Id),
            live?.GoalId == row.Goal.Id || liveGoals?.Contains(row.Goal.Id) == true, question != null)).ToArray();
        return new ManagerBotState(chat, goals, question);
    }

    private async Task CheckOnActiveBotsAsync()
    {
        if (_closing || _booting || _vmChanging || _managerChecking || _managerDispatching ||
            _managerSupervision.Mode == ManagerMode.Off || _machine == null || _personas == null) return;
        _managerChecking = true;
        try
        {
            var persona = _personas.Get(DefaultPersonas.ManagerId);
            var managerStore = OpenChatStore(persona);
            var manager = new CompanionChatKey(_machine.Id, persona.Id, managerStore.ActiveId);
            var states = new List<ManagerBotState>();
            var reports = new List<string>();
            foreach (var chat in CompanionChats().Where(chat => chat.Key.PersonaId != DefaultPersonas.ManagerId))
            {
                try
                {
                    var state = ReadManagerBotState(chat);
                    if (chat.RunStatus == null && !state.Goals.Any(item => item.Goal.IsActive || item.Goal.Status == GoalStatus.AwaitingReview)
                        && !_managerReports.ContainsKey(chat.Key)) continue;
                    states.Add(state);
                    var lines = state.Goals.Where(item => item.Goal.IsActive || item.Goal.Status is GoalStatus.Completed or GoalStatus.AwaitingReview)
                        .Select(item => DescribeManagerGoal(item, chat.RunStatus)).ToArray();
                    var report = $"{chat.Persona} · {chat.Title}\n" +
                        (lines.Length == 0 ? Loc.Text(chat.RunStatus ?? "Idle") : string.Join("\n", lines));
                    if (state.Question != null) report += "\n" + state.Question;
                    if (_managerReports.GetValueOrDefault(chat.Key) == report) continue;
                    _managerReports[chat.Key] = report;
                    reports.Add(report);
                }
                catch (Exception ex)
                {
                    Trace.TraceWarning($"Could not read Manager check-in for {chat.Key.ChatId}: {ex.GetType().Name}");
                }
            }
            if (reports.Count > 0) AddManagerTranscript(manager, "PersonaBot", string.Join("\n\n", reports));
            if (_managerSupervision.Mode != ManagerMode.GetItDone) return;
            var candidates = states.Select(state => (State: state, Item: state.Goals.FirstOrDefault(item =>
                    (state.Chat.RunStatus == null || item.WorkingHere) &&
                    ManagerSupervision.CanPromptAutomatically(item.Goal, item.Run, item.NeedsHuman))))
                .Where(candidate => candidate.Item != null)
                .OrderBy(candidate => _managerAttempts.GetValueOrDefault(candidate.Item!.Goal.Id)?.At ?? 0)
                .ToArray();
            foreach (var (state, item) in candidates)
            {
                var goal = item!.Goal;
                if (_managerSupervision.Mode != ManagerMode.GetItDone) break;
                if (state.Chat.RunStatus != null && state.Chat.RunStatus != "Working") continue;
                var attempt = _managerAttempts.GetValueOrDefault(goal.Id);
                if (attempt?.WorkRevision == goal.WorkRevision && attempt.Count >= 2) continue;
                if (state.Chat.RunStatus != null && (attempt == null || attempt.WorkRevision != goal.WorkRevision))
                {
                    _managerAttempts[goal.Id] = new(goal.WorkRevision, 0, Environment.TickCount64);
                    continue;
                }
                var next = goal.Tasks.FirstOrDefault(task => task.Status == GoalTaskStatus.Doing) ?? item.Header.Progress.NextRunnable;
                var prompt = next == null ? "Check the remaining evidence and choose the next runnable step."
                    : $"Continue with {next.ShortId}.";
                prompt += " Record evidence as you work, change approach if a step keeps failing, and flag any decision you need from the person.";
                var result = await SendManagerInstructionAsync(state.Chat, goal.Id, prompt, manager, automatic: true, _lifetime.Token);
                if (!result.Sent) continue;
                var count = attempt?.WorkRevision == goal.WorkRevision ? attempt.Count + 1 : 1;
                _managerAttempts[goal.Id] = new(goal.WorkRevision, count, Environment.TickCount64);
                AddManagerTranscript(manager, "PersonaBot", count >= 2
                    ? Loc.Format("Prompted {0} again on {1}. The tracker hasn’t moved.", state.Chat.Persona, goal.Title)
                    : Loc.Format("Prompted {0} on {1}.", state.Chat.Persona, goal.Title));
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) { Trace.TraceWarning($"Manager sweep failed: {ex.GetType().Name}"); }
        finally { _managerChecking = false; }
    }

    private static string DescribeManagerGoal(ManagerGoalView item, string? runStatus)
    {
        var status = item.WorkingHere && runStatus != null ? runStatus :
            item.Run.State == GoalRunState.Stopped && item.Goal.IsActive ? "Stopped" : item.Goal.Status.ToString();
        return $"{item.Goal.Title} · {Loc.Text(status)} · {item.Header.Progress.Describe()}";
    }

    private async Task<WorkerRelay> SendManagerInstructionAsync(CompanionChat worker, string? goalId, string message,
        CompanionChatKey manager, bool automatic, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_managerDispatching || _closing || _booting || _vmChanging || _switchingChat || _modal != null ||
            _machine?.Id != worker.Key.MachineId || _pauseReady || _pausePending || _guiding ||
            _manualInput.CurrentCount == 0)
            return new(false, Status: Loc.Text("The workspace is busy."));
        var (project, caller) = ManagerGoalScope(worker.Key);
        var managerProject = ExistingCompanionProject(manager);
        var goal = goalId == null ? null : ChatGoals.Open().GetGoal(caller, goalId);
        if (automatic && (goal == null || !ManagerSupervision.CanPromptAutomatically(goal, ChatGoals.RunOf(goal.Id),
            ReadManagerBotState(ReadCompanionChat(worker.Key)).Question != null)))
            return new(false, Status: Loc.Text("This goal is waiting for the person."));
        var prompt = goal == null ? $"Message from the Manager: {message}"
            : $"Message from the Manager for your goal {goal.Id} ({goal.Title}): {message}";
        var live = CompanionRun(project, worker.Key.ChatId);
        if (live != null)
        {
            if (RunStatus(live).Label != "Working" || (automatic && live.GoalId != goalId))
                return new(false, Status: Loc.Text("The worker’s current run is paused or busy on another goal."));
            if (automatic)
            {
                live.Chat.QueueGoalFollowUp(goalId!, prompt);
                if (live.InBackground) live.Entries.Add(new TranscriptEntry("Manager", prompt, null, DateTimeOffset.Now));
                else AppendMessage("Manager", prompt, fromRun: true);
                return new(true);
            }
            var previousReply = live.LastReply;
            live.Chat.QueueInstruction(prompt);
            if (live.InBackground) live.Entries.Add(new TranscriptEntry("Manager", prompt, null, DateTimeOffset.Now));
            else AppendMessage("Manager", prompt, fromRun: true);
            return await RelayWorkerReplyAsync(live.Finished.Task, manager, worker.Persona,
                () => live.LastReply is { } answer && answer != previousReply ? new(true, answer)
                    : new(true, Status: Loc.Text("The worker ended the run without a new reply.")))
                .WaitAsync(token);
        }

        if (!ComposerReady || _run != null && _current?.Persona.Id != DefaultPersonas.ManagerId ||
            CompanionQueue(worker.Key.ChatId, IsCompanionChatOpen(project, worker.Key.ChatId), null).Count != 0)
            return new(false, Status: Loc.Text("The worker is busy or has messages queued."));
        var returnToManager = IsCompanionChatOpen(managerProject, manager.ChatId);
        _managerDispatching = true;
        Task? work = null;
        var outcome = BookingOutcome.Failed;
        string? reply = null;
        string? error = null;
        try
        {
            var store = await OpenCompanionChatAsync(worker.Key, token);
            if (_closing || _vmChanging || _run != null || !ComposerReady || !IsCompanionChatOpen(project, worker.Key.ChatId))
                return new(false, Status: Loc.Text("The worker chat couldn’t start."));
            void Ended(BookingOutcome how, string? text) { outcome = how; reply = text; }
            work = automatic
                ? StartChatGoalAsync(store, worker.Key.ChatId, prompt, message => error = message, goalId, managedRunEnded: Ended)
                : StartRunAsync(prompt, null, ended: Ended, managedGoal: true);
            if (returnToManager && IsCompanionChatOpen(project, worker.Key.ChatId))
                await OpenCompanionChatAsync(manager, token);
        }
        finally { _managerDispatching = false; }
        if (work == null) return new(false, Status: Loc.Text("The worker chat couldn’t start."));
        if (automatic)
        {
            _ = ObserveAutomaticManagerReplyAsync(work, manager, worker.Persona, () => error);
            return error == null ? new(true) : new(false, Status: error);
        }
        return await RelayWorkerReplyAsync(work, manager, worker.Persona, () => outcome switch
        {
            BookingOutcome.Succeeded or BookingOutcome.NeedsAttention when !string.IsNullOrWhiteSpace(reply) => new(true, reply),
            BookingOutcome.Stopped => new(true, Status: Loc.Text("The worker run was stopped.")),
            _ => new(true, Status: reply ?? error ?? Loc.Text("The worker returned no reply."))
        }).WaitAsync(token);
    }

    // Once dispatched, the worker owns its turn. A later message can replace the Manager's model turn.
    private async Task<WorkerRelay> RelayWorkerReplyAsync(Task work, CompanionChatKey manager, string worker,
        Func<WorkerRelay> result)
    {
        try
        {
            await work.WaitAsync(_lifetime.Token);
            var relay = result();
            if (relay.Reply is { Length: > 0 } reply) AddManagerTranscript(manager, worker, reply);
            else if (relay.Status is { Length: > 0 } status)
                AddManagerTranscript(manager, "PersonaBot", Loc.Format("{0}: {1}", worker, status));
            return relay;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return new(false); }
        catch (Exception ex)
        {
            Trace.TraceWarning($"Could not relay the worker reply: {ex.GetType().Name}");
            return new(true, Status: Loc.Text("The Manager couldn’t retrieve the worker’s reply."));
        }
    }

    private async Task ObserveAutomaticManagerReplyAsync(Task work, CompanionChatKey manager, string worker, Func<string?> getError)
    {
        try
        {
            await work;
            if (getError() is { } error) AddManagerTranscript(manager, "PersonaBot", Loc.Format("{0}: {1}", worker, error));
        }
        catch (Exception ex) { Trace.TraceWarning($"Manager check-in failed for {worker}: {ex.GetType().Name}"); }
    }
}
