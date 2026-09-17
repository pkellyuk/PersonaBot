using Automaton.Core.Interfaces;
using Automaton.Core.Services.Goals;

namespace Automaton.Core.Services;

/// <summary>
/// The automaton loop: while a chat is idle, inject a continuation prompt so the model keeps
/// working on its goal.
///
/// <para>
/// This class owns only the timing - when the next turn is due and whether one is in flight -
/// one entry per chat. Whether there should be a next turn at all is decided by
/// <see cref="GoalTrackingService"/>, from the database: the loop stops when the goal is
/// finished or handed over for review, when turns go by without recorded progress, and when
/// its budget is spent. See GOALSUPDATE.md §8.3.
/// </para>
/// </summary>
public sealed class AutomatonLoopService : IAutomatonControlService
{
    private static readonly TimeSpan LoopInterval = TimeSpan.FromSeconds(5);

    private readonly object _lock = new();
    private readonly Dictionary<string, LoopRuntime> _loops = new(StringComparer.Ordinal);
    private readonly Func<GoalTrackingService> _goals;
    private string? _lastSessionKey;

    private sealed class LoopRuntime
    {
        public string SessionKey { get; set; } = string.Empty;
        public string Directory { get; set; } = string.Empty;
        public string? GoalId { get; set; }
        public bool IsRunning { get; set; }
        public bool IsIterationInFlight { get; set; }
        public DateTimeOffset? StartedAt { get; set; }
        public DateTimeOffset? LastIterationAt { get; set; }
        public DateTimeOffset? NextIterationAt { get; set; }
        public string? LastError { get; set; }
        public string? StopReason { get; set; }
    }

    public AutomatonLoopService() : this(null)
    {
    }

    public AutomatonLoopService(Func<GoalTrackingService>? goalServiceFactory)
    {
        AutomatonDebug.Log("AutomatonLoopService: Constructor entered");
        _goals = goalServiceFactory ?? (() => new GoalTrackingService());

        try
        {
            // Nothing is running when the process starts, whatever the table says.
            _goals().LoopReconcileAtStartup();
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"AutomatonLoopService: could not reconcile stored loops - {ex.Message}");
        }

        AutomatonDebug.Log("AutomatonLoopService: Constructor exiting");
    }

    // ── Per chat ──────────────────────────────────────────────────────────

    public Task<AutomatonControlResult> StartAsync(ToolContext context, bool startedByHuman, CancellationToken cancellationToken = default)
    {
        if (context == null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        var key = KeyFor(context);
        AutomatonDebug.Log($"AutomatonLoopService.StartAsync: Entry - session={key}, project={context.ProjectId ?? "(none)"}, directory={context.Directory}, byHuman={startedByHuman}");

        lock (_lock)
        {
            if (_loops.TryGetValue(key, out var running) && running.IsRunning)
            {
                AutomatonDebug.LogWarning($"AutomatonLoopService.StartAsync: Exit - already running for {key}");
                return Task.FromResult(new AutomatonControlResult
                {
                    Success = false,
                    Message = "Automaton is already running.",
                    Status = Snapshot(running)
                });
            }
        }

        GoalLoopDecision decision;
        try
        {
            decision = _goals().LoopStart(key, context.ProjectId, context.Directory, startedByHuman);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"AutomatonLoopService.StartAsync: Exit - could not start for {key}: {ex.Message}");
            return Task.FromResult(new AutomatonControlResult { Success = false, Message = $"The automaton loop could not start: {ex.Message}" });
        }

        if (!decision.Proceed)
        {
            AutomatonDebug.Log($"AutomatonLoopService.StartAsync: Exit - refused for {key}: {decision.StopReason}");
            return Task.FromResult(new AutomatonControlResult
            {
                Success = false,
                Message = decision.StopReason ?? "The automaton loop could not start.",
                Status = new AutomatonStatusSnapshot { SessionId = key, Directory = context.Directory ?? string.Empty, StopReason = decision.StopReason }
            });
        }

        var now = DateTimeOffset.UtcNow;
        LoopRuntime runtime;
        lock (_lock)
        {
            runtime = new LoopRuntime
            {
                SessionKey = key,
                Directory = context.Directory ?? string.Empty,
                GoalId = decision.GoalId,
                IsRunning = true,
                StartedAt = now,
                NextIterationAt = now
            };
            _loops[key] = runtime;
            _lastSessionKey = key;
        }

        AutomatonDebug.Log($"AutomatonLoopService.StartAsync: Exit - started for {key}, goal={decision.GoalId ?? "(none)"}");
        return Task.FromResult(new AutomatonControlResult
        {
            Success = true,
            Message = decision.GoalId == null
                ? "Autonomous mode enabled. The agent will now work continuously on goals."
                : "Autonomous mode enabled. The agent will keep working on this chat's goal until it is finished, handed over for review, or stops making recorded progress.",
            Status = Snapshot(runtime)
        });
    }

    public Task<AutomatonControlResult> StopAsync(ToolContext context, CancellationToken cancellationToken = default)
    {
        if (context == null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        return Task.FromResult(StopKey(KeyFor(context), "stopped on request"));
    }

    public bool IsRunningFor(ToolContext context)
    {
        if (context == null)
        {
            return false;
        }

        lock (_lock)
        {
            return _loops.TryGetValue(KeyFor(context), out var runtime) && runtime.IsRunning;
        }
    }

    public TimeSpan? GetDelayUntilNextIteration(ToolContext context, DateTimeOffset now)
    {
        if (context == null)
        {
            return null;
        }

        lock (_lock)
        {
            if (!_loops.TryGetValue(KeyFor(context), out var runtime))
            {
                return null;
            }

            return DelayFor(runtime, now);
        }
    }

    public AutomatonInjectedTurn? TryBeginIteration(ToolContext context, DateTimeOffset now)
    {
        if (context == null)
        {
            return null;
        }

        return BeginKey(KeyFor(context), now);
    }

    public void CompleteIteration(ToolContext context, DateTimeOffset completedAt, string? error = null)
    {
        if (context == null)
        {
            return;
        }

        CompleteKey(KeyFor(context), completedAt, error);
    }

    // ── By directory, for callers written before loops were per chat ──────

    public Task<AutomatonControlResult> StartAsync(ToolContext context, CancellationToken cancellationToken = default)
    {
        // This is the form the start_automaton tool calls, so it is the model asking.
        return StartAsync(context, startedByHuman: false, cancellationToken);
    }

    public Task<AutomatonControlResult> StopAsync(CancellationToken cancellationToken = default)
    {
        string? key;
        lock (_lock)
        {
            key = _loops.Values.Where(runtime => runtime.IsRunning).OrderByDescending(runtime => runtime.StartedAt).FirstOrDefault()?.SessionKey;
        }

        if (key == null)
        {
            AutomatonDebug.LogWarning("AutomatonLoopService.StopAsync: Not running, returning failure result");
            return Task.FromResult(new AutomatonControlResult { Success = false, Message = "Autonomous mode is not running.", Status = GetStatus() });
        }

        return Task.FromResult(StopKey(key, "stopped on request"));
    }

    public AutomatonStatusSnapshot GetStatus()
    {
        lock (_lock)
        {
            var runtime = _loops.Values.Where(candidate => candidate.IsRunning).OrderByDescending(candidate => candidate.StartedAt).FirstOrDefault();
            if (runtime == null && _lastSessionKey != null)
            {
                _loops.TryGetValue(_lastSessionKey, out runtime);
            }

            return runtime == null ? new AutomatonStatusSnapshot() : Snapshot(runtime);
        }
    }

    public TimeSpan? GetDelayUntilNextIteration(string directory, DateTimeOffset now)
    {
        lock (_lock)
        {
            var runtime = RunningForDirectory(directory);
            return runtime == null ? null : DelayFor(runtime, now);
        }
    }

    public AutomatonInjectedTurn? TryBeginIteration(string directory, DateTimeOffset now)
    {
        string? key;
        lock (_lock)
        {
            key = RunningForDirectory(directory)?.SessionKey;
        }

        return key == null ? null : BeginKey(key, now);
    }

    public void CompleteIteration(DateTimeOffset completedAt, string? error = null)
    {
        string? key;
        lock (_lock)
        {
            key = _loops.Values.FirstOrDefault(runtime => runtime.IsIterationInFlight)?.SessionKey;
        }

        if (key == null)
        {
            AutomatonDebug.Log("AutomatonLoopService.CompleteIteration: no iteration is in flight");
            return;
        }

        CompleteKey(key, completedAt, error);
    }

    // ── Shared ────────────────────────────────────────────────────────────

    private AutomatonInjectedTurn? BeginKey(string key, DateTimeOffset now)
    {
        lock (_lock)
        {
            if (!_loops.TryGetValue(key, out var runtime) || !runtime.IsRunning || runtime.IsIterationInFlight)
            {
                return null;
            }

            if (runtime.NextIterationAt != null && runtime.NextIterationAt > now)
            {
                return null;
            }

            // Claimed before the database is consulted, so two timers cannot both begin.
            runtime.IsIterationInFlight = true;
        }

        GoalLoopDecision decision;
        try
        {
            decision = _goals().LoopBeforeIteration(key);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"AutomatonLoopService.BeginKey: goal check failed for {key} - {ex.Message}");
            decision = GoalLoopDecision.Halt($"The automaton loop stopped because its goal could not be read: {ex.Message}");
        }

        lock (_lock)
        {
            if (!_loops.TryGetValue(key, out var runtime))
            {
                return null;
            }

            if (!decision.Proceed)
            {
                runtime.IsIterationInFlight = false;
                runtime.IsRunning = false;
                runtime.NextIterationAt = null;
                runtime.StopReason = decision.StopReason;
                AutomatonDebug.Log($"AutomatonLoopService.BeginKey: Exit - loop for {key} stopped before its turn: {decision.StopReason}");
                return null;
            }

            runtime.GoalId = decision.GoalId;
            runtime.LastError = null;
            AutomatonDebug.Log($"AutomatonLoopService.BeginKey: Exit - turn begun for {key}, goal={decision.GoalId ?? "(none)"}");
            return new AutomatonInjectedTurn
            {
                SystemMessage = "Automaton injected a continuation prompt.",
                Prompt = decision.Prompt ?? GoalTrackingService.LegacyLoopPrompt
            };
        }
    }

    private void CompleteKey(string key, DateTimeOffset completedAt, string? error)
    {
        AutomatonDebug.Log($"AutomatonLoopService.CompleteKey: Entry - session={key}, error={error ?? "none"}");

        lock (_lock)
        {
            if (!_loops.TryGetValue(key, out var runtime) || !runtime.IsIterationInFlight)
            {
                AutomatonDebug.Log($"AutomatonLoopService.CompleteKey: Exit - no turn in flight for {key}");
                return;
            }
        }

        GoalLoopDecision decision;
        try
        {
            decision = _goals().LoopAfterIteration(key, error);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"AutomatonLoopService.CompleteKey: progress check failed for {key} - {ex.Message}");
            decision = GoalLoopDecision.Halt($"The automaton loop stopped because its goal could not be read: {ex.Message}");
        }

        lock (_lock)
        {
            if (!_loops.TryGetValue(key, out var runtime))
            {
                return;
            }

            runtime.IsIterationInFlight = false;
            runtime.LastIterationAt = completedAt;
            runtime.LastError = error;

            if (!decision.Proceed)
            {
                runtime.IsRunning = false;
                runtime.StopReason = decision.StopReason;
            }

            runtime.NextIterationAt = runtime.IsRunning ? completedAt.Add(LoopInterval) : null;
            AutomatonDebug.Log($"AutomatonLoopService.CompleteKey: Exit - session={key}, running={runtime.IsRunning}, next={runtime.NextIterationAt?.ToString("O") ?? "-"}");
        }
    }

    private AutomatonControlResult StopKey(string key, string reason)
    {
        AutomatonDebug.Log($"AutomatonLoopService.StopKey: Entry - session={key}");

        LoopRuntime? runtime;
        lock (_lock)
        {
            if (!_loops.TryGetValue(key, out runtime) || !runtime.IsRunning)
            {
                AutomatonDebug.LogWarning($"AutomatonLoopService.StopKey: Exit - not running for {key}");
                return new AutomatonControlResult
                {
                    Success = false,
                    Message = "Autonomous mode is not running.",
                    Status = runtime == null ? new AutomatonStatusSnapshot { SessionId = key } : Snapshot(runtime)
                };
            }

            runtime.IsRunning = false;
            runtime.IsIterationInFlight = false;
            runtime.NextIterationAt = null;
        }

        try
        {
            _goals().LoopStop(key, reason);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"AutomatonLoopService.StopKey: could not record the stop for {key} - {ex.Message}");
        }

        AutomatonDebug.Log($"AutomatonLoopService.StopKey: Exit - stopped {key}");
        return new AutomatonControlResult { Success = true, Message = "Autonomous mode disabled.", Status = Snapshot(runtime) };
    }

    private LoopRuntime? RunningForDirectory(string directory)
    {
        return _loops.Values
            .Where(runtime => runtime.IsRunning && string.Equals(runtime.Directory, directory, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(runtime => runtime.StartedAt)
            .FirstOrDefault();
    }

    private static TimeSpan? DelayFor(LoopRuntime runtime, DateTimeOffset now)
    {
        if (!runtime.IsRunning || runtime.IsIterationInFlight || runtime.NextIterationAt == null)
        {
            return null;
        }

        var delay = runtime.NextIterationAt.Value - now;
        return delay <= TimeSpan.Zero ? TimeSpan.Zero : delay;
    }

    /// <summary>A chat is its session; a context without one can only be told apart by where it works.</summary>
    private static string KeyFor(ToolContext context)
    {
        return string.IsNullOrWhiteSpace(context.SessionId) ? $"dir:{context.Directory}" : context.SessionId.Trim();
    }

    private static AutomatonStatusSnapshot Snapshot(LoopRuntime runtime)
    {
        return new AutomatonStatusSnapshot
        {
            IsRunning = runtime.IsRunning,
            Directory = runtime.Directory,
            StartedAt = runtime.StartedAt,
            LastIterationAt = runtime.LastIterationAt,
            NextIterationAt = runtime.NextIterationAt,
            LastError = runtime.LastError,
            IsIterationInFlight = runtime.IsIterationInFlight,
            SessionId = runtime.SessionKey,
            GoalId = runtime.GoalId,
            StopReason = runtime.StopReason
        };
    }
}
