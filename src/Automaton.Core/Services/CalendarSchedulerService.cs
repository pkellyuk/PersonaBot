using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;

namespace Automaton.Core.Services;

/// <summary>
/// Background scheduler that fires AI-managed calendar watches. A third loop sibling to
/// AutomatonLoopService/DreamLoopService, but time-triggered rather than continuous:
/// on each tick it finds watches whose NextRunAt has passed, runs each watch's check
/// headlessly in its dedicated child conversation (via <see cref="IRemoteConversationService"/>),
/// then reschedules. Single-flight per watch so a slow check never double-fires.
///
/// Runs regardless of which chat is focused — started once at app startup.
/// </summary>
public sealed class CalendarSchedulerService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(30);

    private readonly CalendarService _calendarService;
    private readonly IRemoteConversationService? _remoteConversationService;
    private readonly InboxService? _inboxService;

    private readonly object _lock = new();
    private readonly HashSet<string> _inFlight = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _cts;
    private Task? _loopTask;

    public CalendarSchedulerService(
        CalendarService calendarService,
        IRemoteConversationService? remoteConversationService,
        InboxService? inboxService = null)
    {
        AutomatonDebug.Log("CalendarSchedulerService: Constructor entered");
        _calendarService = calendarService ?? throw new ArgumentNullException(nameof(calendarService));
        _remoteConversationService = remoteConversationService;
        _inboxService = inboxService;
        AutomatonDebug.Log($"CalendarSchedulerService: Constructor exiting - remoteConversationService={(_remoteConversationService == null ? "null" : "present")}, inboxService={(_inboxService == null ? "null" : "present")}");
    }

    /// <summary>
    /// Starts the polling loop. Idempotent — a second call while running is a no-op.
    /// </summary>
    public void Start()
    {
        AutomatonDebug.Log("CalendarSchedulerService.Start: Entry");

        lock (_lock)
        {
            if (_loopTask != null)
            {
                AutomatonDebug.LogWarning("CalendarSchedulerService.Start: Already running, ignoring");
                return;
            }

            if (_remoteConversationService == null && _inboxService == null)
            {
                AutomatonDebug.LogWarning("CalendarSchedulerService.Start: No remote conversation or inbox service available; scheduler will not run");
                return;
            }

            _cts = new CancellationTokenSource();
            _loopTask = Task.Run(() => RunLoopAsync(_cts.Token));
            AutomatonDebug.Log("CalendarSchedulerService.Start: Loop started");
        }
    }

    /// <summary>
    /// Signals the loop to stop. Does not wait for in-flight watch checks to finish.
    /// </summary>
    public void Stop()
    {
        AutomatonDebug.Log("CalendarSchedulerService.Stop: Entry");

        lock (_lock)
        {
            _cts?.Cancel();
            _cts = null;
            _loopTask = null;
        }

        AutomatonDebug.Log("CalendarSchedulerService.Stop: Exiting");
    }

    private async Task RunLoopAsync(CancellationToken cancellationToken)
    {
        AutomatonDebug.Log("CalendarSchedulerService.RunLoopAsync: Entry");

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await TickAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"CalendarSchedulerService.RunLoopAsync: Tick failed - {ex.Message}");
            }

            try
            {
                await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        AutomatonDebug.Log("CalendarSchedulerService.RunLoopAsync: Exiting");
    }

    private async Task TickAsync(CancellationToken cancellationToken)
    {
        await FireDueTasksAsync(cancellationToken).ConfigureAwait(false);

        var now = DateTime.UtcNow;
        var due = await _calendarService.ListDueWatchesAsync(now).ConfigureAwait(false);

        if (due.Count == 0)
        {
            return;
        }

        AutomatonDebug.Log($"CalendarSchedulerService.TickAsync: {due.Count} due watch(es)");

        foreach (var watch in due)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            lock (_lock)
            {
                if (!_inFlight.Add(watch.Id))
                {
                    // Already running from a previous tick — skip.
                    continue;
                }
            }

            // Fire-and-forget: different watches may overlap, but each is single-flight.
            _ = Task.Run(async () =>
            {
                try
                {
                    await RunWatchAsync(watch, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    lock (_lock)
                    {
                        _inFlight.Remove(watch.Id);
                    }
                }
            }, cancellationToken);
        }
    }

    private async Task FireDueTasksAsync(CancellationToken cancellationToken)
    {
        if (_remoteConversationService == null)
        {
            return;
        }

        var nowLocal = DateTime.Now;
        var tasks = await _calendarService.ListTasksAsync(
            nowLocal.Date,
            nowLocal.Date,
            CalendarTaskStatus.Pending.ToString()).ConfigureAwait(false);

        foreach (var task in tasks.Where(t => !t.IsWatch && t.TaskType == CalendarTaskType.OneOff))
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            var dueLocal = GetTaskDueLocal(task);
            if (dueLocal > nowLocal)
            {
                continue;
            }

            lock (_lock)
            {
                if (!_inFlight.Add(task.Id))
                {
                    continue;
                }
            }

            try
            {
                // Seed task session if not already created
                var taskSessionId = task.TaskSessionId;
                if (string.IsNullOrWhiteSpace(taskSessionId))
                {
                    taskSessionId = await EnsureTaskSessionAsync(task).ConfigureAwait(false);
                }

                // Run the task in its child session
                await _remoteConversationService.SendMessageWithStreamingAsync(
                    stateId: taskSessionId,
                    displayName: string.IsNullOrWhiteSpace(task.Title) ? "Task" : task.Title,
                    fallbackWorkingDirectory: Environment.CurrentDirectory,
                    userMessage: $"Your task is now due. Execute it autonomously.\n\n" +
                        $"Task: {task.Title}\n" +
                        $"Description: {(string.IsNullOrWhiteSpace(task.Description) ? "(none)" : task.Description)}\n" +
                        "Complete this task using the available tools. When done, use calendar_control to update the task status.",
                    onTextDelta: null,
                    onStreamEvent: null,
                    askPermission: _ => Task.CompletedTask,
                    calendarTaskId: task.Id,
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                AutomatonDebug.Log($"CalendarSchedulerService.FireDueTasksAsync: Fired task - taskId={task.Id}, title={task.Title}");
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"CalendarSchedulerService.FireDueTasksAsync: task {task.Id} failed - {ex.Message}");
            }
            finally
            {
                lock (_lock)
                {
                    _inFlight.Remove(task.Id);
                }
            }
        }
    }

    private async Task RunWatchAsync(CalendarTask watch, CancellationToken cancellationToken)
    {
        AutomatonDebug.Log($"CalendarSchedulerService.RunWatchAsync: Entry - taskId={watch.Id}, title={watch.Title}");

        if (_remoteConversationService == null)
        {
            AutomatonDebug.LogWarning("CalendarSchedulerService.RunWatchAsync: No remote conversation service; skipping");
            return;
        }

        // A watch created via the calendar_control tool already has a seeded child session.
        // One created another way (e.g. directly via script) may not — seed it lazily so the
        // watch runs regardless of how it was created.
        var watchSessionId = watch.WatchSessionId;
        if (string.IsNullOrWhiteSpace(watchSessionId))
        {
            watchSessionId = await EnsureWatchSessionAsync(watch).ConfigureAwait(false);
        }

        if (!watch.IntervalMinutes.HasValue || watch.IntervalMinutes.Value < 1)
        {
            AutomatonDebug.LogError($"CalendarSchedulerService.RunWatchAsync: watch {watch.Id} has no valid interval; stopping it");
            await _calendarService.RecordWatchRunAsync(watch.Id, null, "Watch has no valid intervalMinutes.").ConfigureAwait(false);
            return;
        }

        var prompt = BuildCheckPrompt(watch);

        try
        {
            await _remoteConversationService.SendMessageWithStreamingAsync(
                stateId: watchSessionId,
                displayName: string.IsNullOrWhiteSpace(watch.Title) ? "Watch" : watch.Title,
                fallbackWorkingDirectory: Environment.CurrentDirectory,
                userMessage: prompt,
                onTextDelta: null,
                onStreamEvent: null,
                askPermission: _ => Task.CompletedTask, // headless: auto-approve so reads never hang
                calendarTaskId: watch.Id,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            // The AI may have updated LastObservation or marked the watch complete via
            // calendar_control during the run — reload to decide whether to reschedule.
            var latest = await _calendarService.GetTaskAsync(watch.Id).ConfigureAwait(false);
            if (latest == null)
            {
                AutomatonDebug.LogWarning($"CalendarSchedulerService.RunWatchAsync: watch {watch.Id} no longer exists; not rescheduling");
                return;
            }

            if (latest.Status != CalendarTaskStatus.Pending)
            {
                AutomatonDebug.Log($"CalendarSchedulerService.RunWatchAsync: watch {watch.Id} status={latest.Status}; stopping");
                await _calendarService.RecordWatchRunAsync(watch.Id, null, null).ConfigureAwait(false);
                return;
            }

            var next = ComputeNextRunAt(latest, DateTime.UtcNow);
            await _calendarService.RecordWatchRunAsync(watch.Id, next, null).ConfigureAwait(false);
            AutomatonDebug.Log($"CalendarSchedulerService.RunWatchAsync: Exit - taskId={watch.Id}, nextRunAt={(next?.ToString("O") ?? "stopped")}");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            AutomatonDebug.Log($"CalendarSchedulerService.RunWatchAsync: cancelled for watch {watch.Id}");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"CalendarSchedulerService.RunWatchAsync: watch {watch.Id} failed - {ex.Message}");
            // Reschedule for the next interval so a transient failure doesn't kill the watch.
            await _calendarService.RecordWatchRunAsync(watch.Id, ComputeNextRunAt(watch, DateTime.UtcNow), ex.Message).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Creates and persists a dedicated child conversation for a watch that doesn't have one
    /// yet (e.g. created outside the calendar_control tool), then records its id on the watch.
    /// Mirrors the seeding the tool does, so a watch runs regardless of how it was created.
    /// </summary>
    private async Task<string> EnsureWatchSessionAsync(CalendarTask watch)
    {
        var childStateId = $"watch/{watch.Id}";

        AutomatonDebug.Log($"CalendarSchedulerService.EnsureWatchSessionAsync: seeding child session {childStateId} for watch {watch.Id}");

        var systemMessage =
            "You are an autonomous calendar watch running headlessly on a schedule — there is no human present in this " +
            "conversation. Your job is to CONTINUE RUNNING on your interval until your stop condition is met. " +
            "NEVER mark the task as complete yourself — the scheduler handles that based on your stop condition. " +
            "Each turn: " +
            "1. Check the current state (compare to your LastObservation if set) " +
            "2. Take action if needed (append to file, check condition, etc.) " +
            "3. Update your LastObservation via calendar_control tool " +
            "4. If notify criteria is met, raise an inbox alert (question tool with broadcast=true) " +
            "5. STOP and wait for next fire — do NOT mark complete, do NOT stop yourself. " +
            "The scheduler will stop running you when your stop condition is satisfied. " +
            "IMPORTANT: In broadcast alerts, include a clear message about what happened but do NOT include " +
            "interactive options (buttons) — just a message. The human will check the inbox.";

        var childState = new ConversationState
        {
            SessionId = Guid.NewGuid().ToString(),
            Agent = "watch",
            Directory = Environment.CurrentDirectory,
            Worktree = Environment.CurrentDirectory,
            FullPermissionMode = true,
            Messages = new List<Message>
            {
                new()
                {
                    Id = Guid.NewGuid().ToString(),
                    Role = "system",
                    Content = systemMessage
                }
            }
        };

        await new ConversationPersistenceService(childStateId).SaveStateAsync(childState).ConfigureAwait(false);

        await _calendarService.UpdateTaskAsync(new CalendarTask
        {
            Id = watch.Id,
            WatchSessionId = childStateId
        }).ConfigureAwait(false);

        return childStateId;
    }

    /// <summary>
    /// Creates and persists a dedicated child conversation for a one-off task that doesn't have one
    /// yet. The child session inherits the parent's system prompt (for role context) and adds task-specific
    /// instructions. The task can use the remember tool with sourceSessionId to query the parent conversation.
    /// </summary>
    private async Task<string> EnsureTaskSessionAsync(CalendarTask task)
    {
        var childStateId = $"task/{task.Id}";

        AutomatonDebug.Log($"CalendarSchedulerService.EnsureTaskSessionAsync: seeding child session {childStateId} for task {task.Id}");

        // Load parent session to get its system prompt
        string parentSystemPrompt = "You are an AI assistant."; // fallback
        if (!string.IsNullOrWhiteSpace(task.SourceSessionId))
        {
            try
            {
                var parentPersistence = new ConversationPersistenceService(task.SourceSessionId);
                var parentState = await parentPersistence.LoadStateAsync().ConfigureAwait(false);
                if (parentState?.Messages != null)
                {
                    var systemMsg = parentState.Messages.FirstOrDefault(m => m.Role == "system");
                    if (!string.IsNullOrWhiteSpace(systemMsg?.Content))
                    {
                        parentSystemPrompt = systemMsg.Content;
                    }
                }
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogWarning($"CalendarSchedulerService.EnsureTaskSessionAsync: Failed to load parent session {task.SourceSessionId}: {ex.Message}");
            }
        }

        // Build task system prompt: parent prompt + task context + note about adaptation
        var taskSystemPrompt =
            $"{parentSystemPrompt.Trim()}\n\n" +
            "--- TASK CONTEXT ---\n" +
            $"This is an automated task execution running autonomously. " +
            $"The originating chat is session: {task.SourceSessionId ?? "(unknown)"}. " +
            $"You can use the remember tool (deviceId=\"\", query=\"[search terms]\") to look up previous conversations if needed.\n\n" +
            $"Task: {task.Title}\n" +
            $"Description: {(string.IsNullOrWhiteSpace(task.Description) ? "(none)" : task.Description)}\n" +
            $"Due: {task.DueDate:yyyy-MM-dd}" +
            (string.IsNullOrWhiteSpace(task.DueTime) ? "" : $" at {task.DueTime}") +
            $"\n\n" +
            "You are running as an automated adaptation of the original chat. Work autonomously to complete the task. " +
            "When done, use the calendar_control tool to mark the task complete.\n";

        var childState = new ConversationState
        {
            SessionId = Guid.NewGuid().ToString(),
            Agent = "task",
            Directory = Environment.CurrentDirectory,
            Worktree = Environment.CurrentDirectory,
            FullPermissionMode = true,
            Messages = new List<Message>
            {
                new()
                {
                    Id = Guid.NewGuid().ToString(),
                    Role = "system",
                    Content = taskSystemPrompt
                }
            }
        };

        await new ConversationPersistenceService(childStateId).SaveStateAsync(childState).ConfigureAwait(false);

        await _calendarService.UpdateTaskAsync(new CalendarTask
        {
            Id = task.Id,
            TaskSessionId = childStateId
        }).ConfigureAwait(false);

        return childStateId;
    }

    /// <summary>
    /// Computes the next fire time, or null if a hard guard (EndAfter/EndDate) says stop.
    /// Note RecordWatchRunAsync increments RunCount, so the post-run count is RunCount + 1.
    /// </summary>
    private static DateTime? ComputeNextRunAt(CalendarTask watch, DateTime now)
    {
        if (!watch.IntervalMinutes.HasValue || watch.IntervalMinutes.Value < 1)
        {
            return null;
        }

        if (watch.EndAfter.HasValue && (watch.RunCount + 1) >= watch.EndAfter.Value)
        {
            return null;
        }

        var next = now.AddMinutes(watch.IntervalMinutes.Value);

        if (watch.EndDate.HasValue && next.Date > watch.EndDate.Value.Date)
        {
            return null;
        }

        return next;
    }

    private static DateTime GetTaskDueLocal(CalendarTask task)
    {
        var due = task.DueDate.Date;
        if (!string.IsNullOrWhiteSpace(task.DueTime) &&
            TimeSpan.TryParse(task.DueTime, out var dueTime))
        {
            due = due.Add(dueTime);
        }

        return DateTime.SpecifyKind(due, DateTimeKind.Local);
    }

    private static string BuildCheckPrompt(CalendarTask watch)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[SCHEDULED WATCH CHECK] This turn was triggered by the calendar scheduler, not a human. No one is watching this conversation right now.");
        sb.AppendLine();
        sb.AppendLine($"Objective: {watch.Objective}");
        sb.AppendLine($"Notify criteria: {(string.IsNullOrWhiteSpace(watch.NotifyCriteria) ? "(alert on anything noteworthy)" : watch.NotifyCriteria)}");
        sb.AppendLine($"Stop condition: {(string.IsNullOrWhiteSpace(watch.StopCondition) ? "(none — keep running until cancelled)" : watch.StopCondition)}");
        sb.AppendLine($"Last observed state: {(string.IsNullOrWhiteSpace(watch.LastObservation) ? "(none yet — this is the first check; establish a baseline)" : watch.LastObservation)}");
        sb.AppendLine();
        sb.AppendLine("Do the following now:");
        sb.AppendLine("1. Perform the check using your tools, then compare what you find against the last observed state.");
        sb.AppendLine("2. If the notify criteria is met, call the `question` tool with broadcast=true to post an inbox alert. Describe what changed and any recommended action.");
        sb.AppendLine($"3. Record the current state: call `calendar_control` with operation=update, taskId={watch.Id}, lastObservation=<a concise snapshot of what you observed>.");
        sb.AppendLine($"4. If the stop condition is met, call `calendar_control` with operation=complete, taskId={watch.Id} to stop the watch.");
        sb.AppendLine();
        sb.AppendLine("Read and inspect freely. Do NOT perform any write, update, exec, or otherwise state-changing action on external systems — if one seems warranted, broadcast an alert proposing it and leave it for the human.");
        return sb.ToString();
    }
}
