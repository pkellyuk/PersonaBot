using Automaton.Core.Models.Goals;
using Automaton.Core.Services.Goals;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;

namespace Automaton.Core.Services;

/// <summary>
/// Dispatches Director goals to workers and tracks what they are doing.
///
/// A worker is not a new execution engine - it is an ordinary conversation identified
/// by a stateId, driven through <see cref="IRemoteConversationService"/>. That call
/// returns only when the whole agentic turn is finished (tool round-trips included),
/// persists the session, and reports progress through callbacks. The session is a
/// normal chat session, so any goal can be opened and read in the chat UI afterwards.
///
/// Sibling of <see cref="CalendarSchedulerService"/>, which dispatches the same way on
/// a timer. This one dispatches from a queue.
///
/// Deliberately knows nothing about the project being worked on: it starts goals,
/// watches them, and records what happened.
/// </summary>
public sealed class VoiceDirectorService
{
    private static readonly TimeSpan WorkerDispatchGracePeriod = TimeSpan.FromMilliseconds(500);

    private readonly DirectorGoalService _goals;
    private readonly IRemoteConversationService? _conversations;

    private readonly object _lock = new();

    /// <summary>Cancellation for each running goal, keyed by goal id. Also the single-flight set.</summary>
    private readonly Dictionary<string, CancellationTokenSource> _running = new(StringComparer.OrdinalIgnoreCase);
    private int _stopAllRequested;

    /// <summary>
    /// How many goals may run at once. Two is enough to keep things moving without
    /// making the spoken status report unfollowable; the Director page's Max workers
    /// (<see cref="Models.DirectorConfig.MaxWorkers"/>) changes it through
    /// <see cref="SetMaxConcurrentWorkers"/>.
    /// </summary>
    public int MaxConcurrentWorkers { get; set; } = 2;

    /// <summary>
    /// Changes how many workers may run at once (held to 1..10). Raising it starts queued goals
    /// in the new slots straight away; lowering it stops nothing - running workers finish, and
    /// no more start until the count is under the new limit.
    /// </summary>
    public void SetMaxConcurrentWorkers(int value)
    {
        var limit = Models.DirectorConfig.ClampWorkers(value);
        var previous = MaxConcurrentWorkers;
        AutomatonDebug.Log($"VoiceDirectorService.SetMaxConcurrentWorkers: Entry - {previous} -> {limit} (asked {value}), running={RunningCount}");
        if (limit == previous)
        {
            AutomatonDebug.Log("VoiceDirectorService.SetMaxConcurrentWorkers: Exit - unchanged");
            return;
        }

        MaxConcurrentWorkers = limit;
        if (limit < previous)
        {
            AutomatonDebug.Log($"VoiceDirectorService.SetMaxConcurrentWorkers: Exit - lowered; {RunningCount} running worker(s) carry on");
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await FillAvailableSlotsAsync().ConfigureAwait(false);
                AutomatonDebug.Log($"VoiceDirectorService.SetMaxConcurrentWorkers: filled the new slots - {RunningCount} running");
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"VoiceDirectorService.SetMaxConcurrentWorkers: starting queued goals failed - {ex.GetType().Name}: {ex.Message}");
            }
        });
        AutomatonDebug.Log("VoiceDirectorService.SetMaxConcurrentWorkers: Exit - raised; starting queued goals");
    }

    /// <summary>
    /// Raised when a goal's stored state changes (dispatched, finished, failed).
    /// Fired from a background thread - marshal before touching UI state.
    /// </summary>
    public event Action<DirectorGoal>? WorkerStateChanged;

    /// <summary>
    /// Raised as a running worker makes progress, with a short one-line status.
    /// Coalesced, so a worker streaming tokens does not fire this per token.
    /// Fired from a background thread.
    /// </summary>
    public event Action<string, string>? WorkerStatusChanged;

    /// <summary>
    /// Raised when a worker stops to ask something only the human can answer.
    /// Argument: (goal, the worker's question). The Director turns this into a spoken
    /// question in its own words.
    /// Fired from a background thread.
    /// </summary>
    public event Action<DirectorGoal, string>? WorkerBlocked;

    /// <summary>
    /// Raised when a worker reaches a terminal state, so the Director can volunteer
    /// the news rather than waiting to be asked.
    /// Fired from a background thread.
    /// </summary>
    public event Action<DirectorGoal>? WorkerFinished;

    /// <summary>
    /// Raised once when a running worker produces no stream or tool activity for the
    /// configured interval. A later activity report rearms the notification.
    /// </summary>
    public event Action<DirectorGoal, TimeSpan>? WorkerInactive;

    /// <summary>How long a silent running worker may go before the Director checks it.</summary>
    public TimeSpan WorkerInactivityThreshold { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>The message sent once to a worker whose turn ended without report_outcome.</summary>
    public const string ReportReminder =
        "You stopped without calling report_outcome. Call it now: result=done with a summary if the goal is finished, " +
        "result=blocked with your question if you need a decision only the human can make, or result=failed with what went wrong.";

    private readonly Func<GoalTrackingService> _goalTracking;
    private readonly Func<DirectorGoal, string, Task<(string StateId, string SessionId)>> _ensureWorkerSession;

    public VoiceDirectorService(DirectorGoalService goals, IRemoteConversationService? conversations)
        : this(goals, conversations, null, null)
    {
    }

    /// <param name="goalTracking">Where project goals live. Defaults to the real database.</param>
    /// <param name="ensureWorkerSession">
    /// Creates the worker's conversation if it does not exist and returns its state id and
    /// session id. Defaults to the real conversation store; tests supply their own.
    /// </param>
    public VoiceDirectorService(
        DirectorGoalService goals,
        IRemoteConversationService? conversations,
        Func<GoalTrackingService>? goalTracking,
        Func<DirectorGoal, string, Task<(string StateId, string SessionId)>>? ensureWorkerSession)
    {
        AutomatonDebug.Log("VoiceDirectorService: Constructor entered");

        _goals = goals ?? throw new ArgumentNullException(nameof(goals));
        _conversations = conversations;
        _goalTracking = goalTracking ?? (() => new GoalTrackingService());
        _ensureWorkerSession = ensureWorkerSession ?? EnsureWorkerSessionAsync;

        AutomatonDebug.Log($"VoiceDirectorService: Constructor exiting - conversations={(_conversations == null ? "null" : "present")}");
    }

    /// <summary>Goal ids with a live worker right now.</summary>
    public IReadOnlyList<string> RunningGoalIds
    {
        get
        {
            lock (_lock)
            {
                return _running.Keys.ToList();
            }
        }
    }

    public int RunningCount
    {
        get
        {
            lock (_lock)
            {
                return _running.Count;
            }
        }
    }

    public bool HasFreeSlot => RunningCount < MaxConcurrentWorkers;

    /// <summary>
    /// Dispatches the front of the queue if a worker slot is free. Returns the goal
    /// that was started, or null when the queue is empty or every slot is busy.
    /// </summary>
    public async Task<DirectorGoal?> DispatchNextAsync(CancellationToken cancellationToken = default)
    {
        AutomatonDebug.Log("VoiceDirectorService.DispatchNextAsync: Entry");

        if (!HasFreeSlot)
        {
            AutomatonDebug.Log($"VoiceDirectorService.DispatchNextAsync: Exit - all {MaxConcurrentWorkers} slot(s) busy");
            return null;
        }

        var queued = await _goals.ListQueuedInOrderAsync().ConfigureAwait(false);
        if (queued.Count == 0)
        {
            AutomatonDebug.Log("VoiceDirectorService.DispatchNextAsync: Exit - queue is empty");
            return null;
        }

        // In order, but not only the front: a goal whose project task someone else is working
        // on cannot start yet, and must not hold up the goals behind it.
        foreach (var candidate in queued)
        {
            if (!HasFreeSlot)
            {
                break;
            }

            var started = await StartGoalAsync(candidate.Id, cancellationToken).ConfigureAwait(false);
            if (started != null)
            {
                AutomatonDebug.Log($"VoiceDirectorService.DispatchNextAsync: Exit - started={started.Id}");
                return started;
            }
        }

        AutomatonDebug.Log($"VoiceDirectorService.DispatchNextAsync: Exit - none of {queued.Count} queued goal(s) could start");
        return null;
    }

    /// <summary>
    /// Dispatches a specific goal, whatever its position in the queue. Returns the
    /// goal once its worker is running, or null if it could not be started - already
    /// running, already finished, no free slot, or no conversation service.
    ///
    /// The worker runs in the background; this returns as soon as it is under way.
    /// </summary>
    public async Task<DirectorGoal?> StartGoalAsync(string goalId, CancellationToken cancellationToken = default)
    {
        AutomatonDebug.Log($"VoiceDirectorService.StartGoalAsync: Entry - goalId={goalId}");

        if (string.IsNullOrWhiteSpace(goalId))
        {
            AutomatonDebug.LogWarning("VoiceDirectorService.StartGoalAsync: Exit - goalId is empty");
            return null;
        }

        if (_conversations == null)
        {
            AutomatonDebug.LogWarning("VoiceDirectorService.StartGoalAsync: Exit - no conversation service; cannot dispatch");
            return null;
        }

        var goal = await _goals.GetAsync(goalId).ConfigureAwait(false);
        if (goal == null)
        {
            AutomatonDebug.LogWarning($"VoiceDirectorService.StartGoalAsync: Exit - goal {goalId} does not exist");
            return null;
        }

        if (goal.IsTerminal)
        {
            AutomatonDebug.LogWarning($"VoiceDirectorService.StartGoalAsync: Exit - goal {goalId} already finished ({goal.Status})");
            return null;
        }

        CancellationTokenSource cts;

        lock (_lock)
        {
            if (_running.ContainsKey(goalId))
            {
                AutomatonDebug.LogWarning($"VoiceDirectorService.StartGoalAsync: Exit - goal {goalId} is already running");
                return null;
            }

            if (_running.Count >= MaxConcurrentWorkers)
            {
                AutomatonDebug.Log($"VoiceDirectorService.StartGoalAsync: Exit - all {MaxConcurrentWorkers} slot(s) busy");
                return null;
            }

            // Claim the slot inside the lock so two callers cannot both pass the cap check.
            cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _running[goalId] = cts;
        }

        try
        {
            var goalContext = DescribeLinkedGoal(goal);
            var (workerStateId, workerSessionId) = await _ensureWorkerSession(goal, BuildWorkerSystemPrompt(goal, goalContext)).ConfigureAwait(false);
            var runId = Guid.NewGuid().ToString("N");

            DirectorGoal dispatched;
            if (IsLinked(goal))
            {
                // Claim and dispatch are one transaction: the task becomes Doing in this run's
                // name and the goal becomes Running, or neither.
                try
                {
                    await Task.Run(() => _goalTracking().DispatchWorkerOnTask(goal, runId, workerStateId, workerSessionId)).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is GoalRuleException || ex is GoalNotFoundException)
                {
                    // Not a failure. The task is held by someone else, or waits on another; the
                    // goal stays queued, the slot is given back, and the next goal is tried.
                    ReleaseSlot(goal.Id);
                    await _goals.UpdateStatusLineAsync(goal.Id, $"Waiting: {ex.Message}").ConfigureAwait(false);
                    AutomatonDebug.Log($"VoiceDirectorService.StartGoalAsync: Exit - {goal.Id} stays queued: {ex.Message}");
                    return null;
                }

                dispatched = await _goals.GetAsync(goal.Id).ConfigureAwait(false) ?? goal;
            }
            else
            {
                dispatched = await _goals.MarkRunningAsync(goal.Id, workerStateId, runId, workerSessionId).ConfigureAwait(false) ?? goal;
            }

            var brief = BuildWorkerBrief(dispatched, goalContext);

            WorkerStateChanged?.Invoke(dispatched);
            ReportStatus(goal.Id, "Starting…");

            // Fire-and-forget: goals run concurrently up to the cap, each single-flight.
            _ = Task.Run(() => RunWorkerAsync(dispatched, workerStateId, brief, cts), CancellationToken.None);

            AutomatonDebug.Log($"VoiceDirectorService.StartGoalAsync: Exit - dispatched {goal.Id} to {workerStateId}");
            return dispatched;
        }
        catch (Exception ex)
        {
            // Never leave the slot claimed if dispatch itself blew up.
            ReleaseSlot(goal.Id);

            AutomatonDebug.LogError($"VoiceDirectorService.StartGoalAsync: Failed to dispatch {goal.Id} - {ex.Message}");
            var failed = await _goals.MarkFinishedAsync(goal.Id, DirectorGoalStatus.Failed, $"Could not start: {ex.Message}").ConfigureAwait(false);
            if (failed != null)
            {
                WorkerStateChanged?.Invoke(failed);
            }

            return null;
        }
    }

    /// <summary>
    /// Cancels a running worker. The goal lands in
    /// <see cref="DirectorGoalStatus.Cancelled"/> once the worker unwinds. Returns
    /// false if the goal was not running.
    /// </summary>
    public bool StopGoal(string goalId)
    {
        AutomatonDebug.Log($"VoiceDirectorService.StopGoal: Entry - goalId={goalId}");

        if (string.IsNullOrWhiteSpace(goalId))
        {
            AutomatonDebug.LogWarning("VoiceDirectorService.StopGoal: Exit - goalId is empty");
            return false;
        }

        CancellationTokenSource? cts;

        lock (_lock)
        {
            if (!_running.TryGetValue(goalId, out cts))
            {
                AutomatonDebug.LogWarning($"VoiceDirectorService.StopGoal: Exit - goal {goalId} is not running");
                return false;
            }
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The worker finished between the lookup and the cancel. Nothing to stop.
            AutomatonDebug.Log($"VoiceDirectorService.StopGoal: goal {goalId} had already finished");
            return false;
        }

        AutomatonDebug.Log($"VoiceDirectorService.StopGoal: Exit - cancellation requested for {goalId}");
        return true;
    }

    /// <summary>
    /// Cancels every running worker, e.g. on shutdown.
    /// </summary>
    public void StopAll()
    {
        AutomatonDebug.Log("VoiceDirectorService.StopAll: Entry");
        Interlocked.Exchange(ref _stopAllRequested, 1);

        List<string> ids;
        lock (_lock)
        {
            ids = _running.Keys.ToList();
        }

        foreach (var id in ids)
        {
            StopGoal(id);
        }

        AutomatonDebug.Log($"VoiceDirectorService.StopAll: Exit - signalled {ids.Count} worker(s)");
    }

    /// <summary>
    /// Runs the worker turn to completion and records the outcome. Owns the slot for
    /// its whole life and always releases it.
    /// </summary>
    private async Task RunWorkerAsync(DirectorGoal goal, string workerStateId, string brief, CancellationTokenSource cts)
    {
        AutomatonDebug.Log($"VoiceDirectorService.RunWorkerAsync: Entry - goalId={goal.Id}, worker={workerStateId}");

        // Coalesce repeated statuses: text deltas fire per token, and the roster only
        // ever shows the latest line.
        string? lastStatus = null;
        var activity = new WorkerActivityTracker(() => DateTimeOffset.UtcNow);
        var answerDelivered = string.IsNullOrWhiteSpace(goal.PendingAnswer) ? 1 : 0;
        void Report(string status)
        {
            activity.RecordActivity();

            // The first sign of life means the provider accepted the brief, and with it the
            // human's answer. Cleared now, not only on success, so a run that then fails or is
            // cancelled does not deliver the same answer again as though it were new.
            if (Interlocked.Exchange(ref answerDelivered, 1) == 0)
            {
                _ = _goals.ClearPendingAnswerAsync(goal.Id);
            }

            if (status == lastStatus)
            {
                return;
            }

            lastStatus = status;
            ReportStatus(goal.Id, status);
        }

        using var inactivityCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
        var inactivityTask = WatchForInactivityAsync(goal.Id, activity, inactivityCts.Token);

        try
        {
            // start_goal is itself part of a Director model turn. Give the Director's
            // closing-response request a brief head start before a worker competes for
            // the same provider (especially important for single-slot local servers).
            await Task.Delay(WorkerDispatchGracePeriod, cts.Token).ConfigureAwait(false);

            var transcript = await SendToWorkerAsync(goal, workerStateId, brief, Report, cts.Token).ConfigureAwait(false);

            // A turn that ends cleanly says nothing about whether the goal was achieved: a
            // worker that writes "I could not do this" also ends cleanly. The worker says how
            // it ended, through report_outcome; silence gets one reminder, and then is treated
            // as a question for the human, never as Done.
            var current = await _goals.GetAsync(goal.Id).ConfigureAwait(false) ?? goal;
            if (!current.HasReportForCurrentRun)
            {
                AutomatonDebug.Log($"VoiceDirectorService.RunWorkerAsync: goal {goal.Id} ended its turn without reporting; reminding once");
                transcript = await SendToWorkerAsync(goal, workerStateId, ReportReminder, Report, cts.Token).ConfigureAwait(false);
                current = await _goals.GetAsync(goal.Id).ConfigureAwait(false) ?? goal;
            }

            await FinishFromReportAsync(current, transcript).ConfigureAwait(false);
            AutomatonDebug.Log($"VoiceDirectorService.RunWorkerAsync: Exit - goal {goal.Id}, reported={current.ReportedOutcome ?? "nothing"}");
        }
        catch (DirectorWorkerBlockedException blocked)
        {
            // Not a failure: the goal keeps its Blocked status and its question, and
            // waits for an answer. Recorded before the throw, so nothing to do here but
            // announce it.
            AutomatonDebug.Log($"VoiceDirectorService.RunWorkerAsync: goal {goal.Id} is blocked on a question");
            ReleaseLinkedTask(goal, GoalTaskStatus.Blocked, blocked.Question);

            var parked = await _goals.GetAsync(goal.Id).ConfigureAwait(false);
            if (parked != null)
            {
                WorkerStateChanged?.Invoke(parked);
                WorkerBlocked?.Invoke(parked, blocked.Question);
            }
        }
        catch (OperationCanceledException)
        {
            AutomatonDebug.Log($"VoiceDirectorService.RunWorkerAsync: goal {goal.Id} cancelled");

            // A run that had already said how it ended keeps that outcome: being stopped a
            // moment later does not turn finished work into cancelled work.
            var reported = await _goals.GetAsync(goal.Id).ConfigureAwait(false);
            if (reported != null && reported.HasReportForCurrentRun)
            {
                AutomatonDebug.Log($"VoiceDirectorService.RunWorkerAsync: goal {goal.Id} had already reported {reported.ReportedOutcome}; that stands");
                await FinishFromReportAsync(reported, null).ConfigureAwait(false);
                return;
            }

            ReleaseLinkedTask(goal, GoalTaskStatus.Todo, "the worker was stopped before it finished");

            var cancelled = await _goals
                .MarkFinishedAsync(goal.Id, DirectorGoalStatus.Cancelled, "Stopped before it finished.")
                .ConfigureAwait(false);

            if (cancelled != null)
            {
                WorkerStateChanged?.Invoke(cancelled);
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"VoiceDirectorService.RunWorkerAsync: goal {goal.Id} failed - {ex.Message}");
            ReleaseLinkedTask(goal, GoalTaskStatus.Blocked, $"the worker failed: {ex.Message}");

            var failed = await _goals
                .MarkFinishedAsync(goal.Id, DirectorGoalStatus.Failed, ex.Message)
                .ConfigureAwait(false);

            if (failed != null)
            {
                WorkerStateChanged?.Invoke(failed);
                WorkerFinished?.Invoke(failed);
            }
        }
        finally
        {
            inactivityCts.Cancel();
            try
            {
                await inactivityTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Normal worker completion stops its watchdog.
            }

            ReleaseSlot(goal.Id);
            if (Volatile.Read(ref _stopAllRequested) == 0)
            {
                try
                {
                    await FillAvailableSlotsAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    AutomatonDebug.LogError($"VoiceDirectorService: could not advance the queue - {ex.Message}");
                }
            }
        }
    }

    private Task<RemoteConversationTranscript> SendToWorkerAsync(DirectorGoal goal, string workerStateId, string message, Action<string> report, CancellationToken cancellationToken)
    {
        return _conversations!.SendMessageWithStreamingAsync(
            stateId: workerStateId,
            displayName: string.IsNullOrWhiteSpace(goal.Title) ? "Worker" : goal.Title,
            fallbackWorkingDirectory: goal.WorkingDirectory,
            userMessage: message,
            onTextDelta: _ => report("Writing response…"),
            onStreamEvent: streamEvent => report(StreamEventDescriber.Describe(streamEvent)),
            // Workers run in FullPermissionMode (set when the session is seeded), so
            // this is never consulted. It is passed anyway so that a session somehow
            // left in ASK mode cannot throw UnauthorizedAccessException and kill the
            // goal for want of a handler.
            askPermission: _ => Task.CompletedTask,
            askQuestion: request => Task.FromException<QuestionResponse>(
                BlockOnQuestion(goal, request)),
            cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Ends the goal the way its worker said it ended. With no report at all, the goal is
    /// parked as a question for the human - whether it finished is exactly what is not known.
    /// </summary>
    private async Task FinishFromReportAsync(DirectorGoal goal, RemoteConversationTranscript? transcript)
    {
        if (goal == null)
        {
            throw new ArgumentNullException(nameof(goal));
        }

        var reported = goal.HasReportForCurrentRun ? goal.ReportedOutcome : null;
        var lastWords = ExtractOutcome(transcript);

        if (string.Equals(reported, "Done", StringComparison.OrdinalIgnoreCase))
        {
            var done = await _goals.MarkFinishedAsync(goal.Id, DirectorGoalStatus.Done, goal.ReportedSummary ?? lastWords).ConfigureAwait(false);
            if (done != null)
            {
                WorkerStateChanged?.Invoke(done);
                WorkerFinished?.Invoke(done);
                await QueueNextTaskOfChainAsync(done).ConfigureAwait(false);
            }

            return;
        }

        if (string.Equals(reported, "Failed", StringComparison.OrdinalIgnoreCase))
        {
            var failed = await _goals.MarkFinishedAsync(goal.Id, DirectorGoalStatus.Failed, goal.ReportedSummary ?? lastWords).ConfigureAwait(false);
            if (failed != null)
            {
                WorkerStateChanged?.Invoke(failed);
                WorkerFinished?.Invoke(failed);
            }

            return;
        }

        string question;
        if (string.Equals(reported, "Blocked", StringComparison.OrdinalIgnoreCase))
        {
            question = string.IsNullOrWhiteSpace(goal.BlockedQuestion) ? goal.ReportedSummary ?? "The worker needs a decision." : goal.BlockedQuestion!;
        }
        else
        {
            // Never silently Done.
            question = "The worker stopped without saying whether it finished. Its last words: " +
                       (string.IsNullOrWhiteSpace(lastWords) ? "(nothing)" : Shorten(lastWords!, 400));
            AutomatonDebug.LogWarning($"VoiceDirectorService.FinishFromReportAsync: goal {goal.Id} run {goal.RunId} never reported; parked as a question");
            await Task.Run(() => _goalTracking().RecordUnreported(goal.Id, goal.RunId ?? string.Empty)).ConfigureAwait(false);
            ReleaseLinkedTask(goal, GoalTaskStatus.Blocked, question);
        }

        var parked = await _goals.MarkBlockedAsync(goal.Id, question).ConfigureAwait(false);
        if (parked != null)
        {
            WorkerStateChanged?.Invoke(parked);
            WorkerBlocked?.Invoke(parked, question);
        }
    }

    /// <summary>
    /// A goal queued with queue_project_goal carries on down the plan: when its task is done,
    /// the project goal's next runnable task is queued, until none is left or one blocks.
    /// </summary>
    private async Task QueueNextTaskOfChainAsync(DirectorGoal finished)
    {
        if (!finished.ChainProjectGoal || !IsLinked(finished))
        {
            return;
        }

        try
        {
            var (goal, task) = await Task.Run(() => _goalTracking().ResolveTaskForQueue(finished.ProjectId!, finished.ProjectGoalId!, null)).ConfigureAwait(false);
            var next = await _goals.QueueUniqueActiveAsync(ForTask(goal, task, finished.WorkingDirectory, chain: true, finished)).ConfigureAwait(false);
            AutomatonDebug.Log($"VoiceDirectorService.QueueNextTaskOfChainAsync: {task.ShortId} of {goal.Id} queued as {next.Goal.Id} (created={next.Created})");
        }
        catch (Exception ex) when (ex is GoalRuleException || ex is GoalNotFoundException)
        {
            AutomatonDebug.Log($"VoiceDirectorService.QueueNextTaskOfChainAsync: chain for {finished.ProjectGoalId} ends here - {ex.Message}");
        }
    }

    /// <summary>A Director goal for one task of a project goal.</summary>
    public static DirectorGoal ForTask(TrackedGoal goal, GoalTask task, string workingDirectory, bool chain, DirectorGoal? origin = null)
    {
        if (goal == null)
        {
            throw new ArgumentNullException(nameof(goal));
        }

        if (task == null)
        {
            throw new ArgumentNullException(nameof(task));
        }

        var firstLine = task.Description.Split('\n')[0].Trim();
        return new DirectorGoal
        {
            Title = $"{task.ShortId}: {Shorten(firstLine, 70)}",
            Detail = task.Description,
            WorkingDirectory = string.IsNullOrWhiteSpace(goal.WorkingFolder) ? workingDirectory : goal.WorkingFolder,
            ProjectId = goal.ProjectId,
            ProjectGoalId = goal.Id,
            GoalTaskId = task.Id,
            ChainProjectGoal = chain,
            OriginatingThreadId = origin?.OriginatingThreadId,
            OriginatingSessionKey = origin?.OriginatingSessionKey
        };
    }

    private static bool IsLinked(DirectorGoal goal)
    {
        return !string.IsNullOrWhiteSpace(goal.ProjectId) && !string.IsNullOrWhiteSpace(goal.ProjectGoalId) && !string.IsNullOrWhiteSpace(goal.GoalTaskId);
    }

    private string? DescribeLinkedGoal(DirectorGoal goal)
    {
        if (!IsLinked(goal))
        {
            return null;
        }

        try
        {
            return _goalTracking().DescribeForWorker(goal);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"VoiceDirectorService.DescribeLinkedGoal: could not describe project goal {goal.ProjectGoalId} - {ex.Message}");
            return null;
        }
    }

    private void ReleaseLinkedTask(DirectorGoal goal, GoalTaskStatus status, string reason)
    {
        if (!IsLinked(goal))
        {
            return;
        }

        try
        {
            _goalTracking().ReleaseWorkerTask(goal, status, reason);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"VoiceDirectorService.ReleaseLinkedTask: could not release the task of {goal.Id} - {ex.Message}");
        }
    }

    private static string Shorten(string text, int max)
    {
        var single = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return single.Length <= max ? single : single.Substring(0, max - 1).TrimEnd() + "…";
    }

    private async Task WatchForInactivityAsync(
        string goalId,
        WorkerActivityTracker activity,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var threshold = WorkerInactivityThreshold <= TimeSpan.Zero
                ? TimeSpan.FromMinutes(2)
                : WorkerInactivityThreshold;
            var pollInterval = threshold < TimeSpan.FromSeconds(30)
                ? threshold
                : TimeSpan.FromSeconds(30);

            await Task.Delay(pollInterval, cancellationToken).ConfigureAwait(false);
            if (!activity.TryClaimInactive(threshold, out var inactiveFor))
            {
                continue;
            }

            var current = await _goals.GetAsync(goalId).ConfigureAwait(false);
            if (current?.Status == DirectorGoalStatus.Running)
            {
                WorkerInactive?.Invoke(current, inactiveFor);
            }
        }
    }

    /// <summary>Fills newly free slots from the queue without waiting for another human turn.</summary>
    private async Task FillAvailableSlotsAsync()
    {
        while (HasFreeSlot)
        {
            var started = await DispatchNextAsync().ConfigureAwait(false);
            if (started == null)
            {
                return;
            }
        }
    }

    /// <summary>
    /// Records a worker's question against its goal and produces the exception that
    /// unwinds its turn. Called from the worker's tool thread.
    ///
    /// Deliberately does not wait for an answer: the human is not watching the worker's
    /// session, and a turn parked on a dialog would hold a worker slot indefinitely.
    /// </summary>
    private Exception BlockOnQuestion(DirectorGoal goal, QuestionRequest? request)
    {
        var question = string.IsNullOrWhiteSpace(request?.Question)
            ? "The worker asked something but did not say what."
            : request!.Question.Trim();

        AutomatonDebug.Log($"VoiceDirectorService.BlockOnQuestion: goal {goal.Id} asked: {question}");

        try
        {
            // Synchronous on purpose: the status must be stored before the exception
            // unwinds the turn, or a fast failure path could report the goal as running.
            _goals.MarkBlockedAsync(goal.Id, question).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"VoiceDirectorService.BlockOnQuestion: could not record the question - {ex.Message}");
        }

        return new DirectorWorkerBlockedException(goal.Id, question);
    }

    private void ReleaseSlot(string goalId)
    {
        CancellationTokenSource? cts = null;

        lock (_lock)
        {
            if (_running.Remove(goalId, out var found))
            {
                cts = found;
            }
        }

        cts?.Dispose();
    }

    private void ReportStatus(string goalId, string status)
    {
        // Stored as well as announced, so the roster still reads correctly after a
        // restart or when a UI attaches midway through a goal.
        _ = _goals.UpdateStatusLineAsync(goalId, status);
        WorkerStatusChanged?.Invoke(goalId, status);
    }

    /// <summary>
    /// The message that starts the worker off. Deliberately plain: the Director is a
    /// manager relaying a brief, not a prompt engineer.
    /// </summary>
    private static string BuildWorkerBrief(DirectorGoal goal, string? goalContext)
    {
        var detail = string.IsNullOrWhiteSpace(goal.Detail) ? "(no further detail)" : goal.Detail;

        // A goal that stopped to ask something resumes with the answer, rather than
        // being handed the brief it has already read.
        var answer = string.IsNullOrWhiteSpace(goal.PendingAnswer)
            ? string.Empty
            : "\n\nYou stopped to ask a question, and the human has answered: " +
              $"{goal.PendingAnswer}\nCarry on from where you left off.";

        var context = string.IsNullOrWhiteSpace(goalContext) ? string.Empty : "\n\n" + goalContext;

        return "You have been assigned a goal. Work on it autonomously using the available tools.\n\n" +
               $"Goal: {goal.Title}\n" +
               $"Detail: {detail}" +
               context +
               answer +
               "\n\nWhen you stop, call report_outcome to say how it ended: result=done with a short plain-English summary of what you did " +
               "and anything the human should know; result=blocked with your question if you cannot go on without a decision only they can make; " +
               "result=failed with what went wrong. The summary is read back to them, so keep it to a sentence or two and do not include code or file listings. " +
               "A turn that ends without report_outcome is not treated as finished.";
    }

    private static string BuildWorkerSystemPrompt(DirectorGoal goal, string? goalContext)
    {
        var directory = string.IsNullOrWhiteSpace(goal.WorkingDirectory) ? Environment.CurrentDirectory : goal.WorkingDirectory;
        return
            "You are an autonomous worker executing one goal on behalf of a human, dispatched by a " +
            "manager (the \"Director\") who is relaying their instructions.\n\n" +
            $"Goal: {goal.Title}\n" +
            $"Detail: {(string.IsNullOrWhiteSpace(goal.Detail) ? "(none)" : goal.Detail)}\n" +
            $"Working directory: {directory}\n\n" +
            "Work autonomously and use the tools available to you. The human is not watching this " +
            "session directly - they are being given spoken status updates - so do not ask them " +
            "questions you could answer yourself by reading the code. If you genuinely cannot " +
            "proceed without a decision only they can make, call report_outcome with result=blocked and your question. " +
            "When the work is finished call report_outcome with result=done; if it cannot be done, result=failed. " +
            "Always end by calling report_outcome: a run that simply stops is not counted as finished." +
            (string.IsNullOrWhiteSpace(goalContext) ? string.Empty : "\n\n" + goalContext);
    }

    /// <summary>
    /// Creates the worker's conversation if it does not exist yet, and returns its
    /// stateId. Existing sessions are left alone so a re-dispatched goal keeps its
    /// history rather than starting over.
    /// </summary>
    private static async Task<(string StateId, string SessionId)> EnsureWorkerSessionAsync(DirectorGoal goal, string systemPrompt)
    {
        var workerStateId = string.IsNullOrWhiteSpace(goal.WorkerStateId)
            ? $"director/{goal.Id}"
            : goal.WorkerStateId;

        var persistence = new ConversationPersistenceService(workerStateId);
        var existing = await persistence.LoadStateAsync().ConfigureAwait(false);

        if (existing != null)
        {
            AutomatonDebug.Log($"VoiceDirectorService.EnsureWorkerSessionAsync: reusing session {workerStateId}");
            if (string.IsNullOrWhiteSpace(existing.SessionId))
            {
                existing.SessionId = Guid.NewGuid().ToString();
                await persistence.SaveStateAsync(existing).ConfigureAwait(false);
            }

            return (workerStateId, existing.SessionId);
        }

        AutomatonDebug.Log($"VoiceDirectorService.EnsureWorkerSessionAsync: seeding session {workerStateId} for goal {goal.Id}");

        var directory = string.IsNullOrWhiteSpace(goal.WorkingDirectory)
            ? Environment.CurrentDirectory
            : goal.WorkingDirectory;

        var state = new ConversationState
        {
            SessionId = Guid.NewGuid().ToString(),
            Agent = "director-worker",
            Directory = directory,
            Worktree = directory,
            ProjectId = goal.ProjectId,
            DisplayName = goal.Title,

            // Workers run headless: there is no UI attached to answer a permission
            // prompt, and in ASK mode without a handler the turn dies on an
            // UnauthorizedAccessException. The Director announces destructive-looking
            // tools instead of blocking on them.
            FullPermissionMode = true,

            Messages = new List<Message>
            {
                new()
                {
                    Id = Guid.NewGuid().ToString(),
                    Role = "system",
                    Content = systemPrompt
                }
            }
        };

        await persistence.SaveStateAsync(state).ConfigureAwait(false);
        return (workerStateId, state.SessionId);
    }

    /// <summary>
    /// The worker's closing words - its last assistant message with any text in it.
    /// Tool-only turns at the end of a run carry no summary, so they are skipped.
    /// </summary>
    private static string? ExtractOutcome(RemoteConversationTranscript? transcript)
    {
        if (transcript?.Messages == null || transcript.Messages.Count == 0)
        {
            return null;
        }

        for (int i = transcript.Messages.Count - 1; i >= 0; i--)
        {
            var message = transcript.Messages[i];
            if (!string.Equals(message.Role, "assistant", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(message.Content))
            {
                return message.Content.Trim();
            }
        }

        return null;
    }
}

/// <summary>Thread-safe inactivity edge detector used by worker watchdogs.</summary>
internal sealed class WorkerActivityTracker
{
    private readonly Func<DateTimeOffset> _now;
    private readonly object _lock = new();
    private DateTimeOffset _lastActivity;
    private bool _alerted;

    public WorkerActivityTracker(Func<DateTimeOffset> now)
    {
        _now = now ?? throw new ArgumentNullException(nameof(now));
        _lastActivity = _now();
    }

    public void RecordActivity()
    {
        lock (_lock)
        {
            _lastActivity = _now();
            _alerted = false;
        }
    }

    public bool TryClaimInactive(TimeSpan threshold, out TimeSpan inactiveFor)
    {
        lock (_lock)
        {
            inactiveFor = _now() - _lastActivity;
            if (_alerted || inactiveFor < threshold)
            {
                return false;
            }

            _alerted = true;
            return true;
        }
    }
}
