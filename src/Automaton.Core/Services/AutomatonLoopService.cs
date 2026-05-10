using Automaton.Core.Interfaces;

namespace Automaton.Core.Services;

/// <summary>
/// Service for controlling the autonomous mode (automaton loop)
/// </summary>
public sealed class AutomatonLoopService : IAutomatonControlService
{
    private static readonly TimeSpan LoopInterval = TimeSpan.FromSeconds(5);
    private const string InjectedUserPrompt =
        "[AUTOMATION] This prompt was injected by the automaton scheduler, not typed by the human user. " +
        "Please continue to implement the goals, then update each goal's status until we reach 100% completion.";

    private readonly object _lock = new();
    private AutomatonStatusSnapshot _status = new();

    public AutomatonLoopService()
    {
        AutomatonDebug.Log("AutomatonLoopService: Constructor entered");
        AutomatonDebug.Log("AutomatonLoopService: Constructor exiting");
    }

    public Task<AutomatonControlResult> StartAsync(ToolContext context, CancellationToken cancellationToken = default)
    {
        if (context == null)
        {
            throw new ArgumentNullException(nameof(context));
        }
        
        AutomatonDebug.Log($"AutomatonLoopService.StartAsync: Entry - context.Directory={context.Directory}, cancellationToken.IsCancellationRequested={cancellationToken.IsCancellationRequested}");
        
        lock (_lock)
        {
            if (_status.IsRunning)
            {
                AutomatonDebug.LogWarning("AutomatonLoopService.StartAsync: Already running, returning failure result");
                return Task.FromResult(new AutomatonControlResult
                {
                    Success = false,
                    Message = "Automaton is already running.",
                    Status = CloneStatusUnsafe()
                });
            }

            _status = new AutomatonStatusSnapshot
            {
                IsRunning = true,
                Directory = context.Directory,
                StartedAt = DateTimeOffset.UtcNow,
                LastIterationAt = null,
                NextIterationAt = DateTimeOffset.UtcNow,
                LastError = null,
                IsIterationInFlight = false
            };

            AutomatonDebug.Log("AutomatonLoopService.StartAsync: Started successfully, returning success result");
            return Task.FromResult(new AutomatonControlResult
            {
                Success = true,
                Message = "Autonomous mode enabled. The agent will now work continuously on goals.",
                Status = CloneStatusUnsafe()
            });
        }
    }

    public Task<AutomatonControlResult> StopAsync(CancellationToken cancellationToken = default)
    {
        AutomatonDebug.Log($"AutomatonLoopService.StopAsync: Entry - cancellationToken.IsCancellationRequested={cancellationToken.IsCancellationRequested}");
        
        lock (_lock)
        {
            if (!_status.IsRunning)
            {
                AutomatonDebug.LogWarning("AutomatonLoopService.StopAsync: Not running, returning failure result");
                return Task.FromResult(new AutomatonControlResult
                {
                    Success = false,
                    Message = "Autonomous mode is not running.",
                    Status = CloneStatusUnsafe()
                });
            }

            _status.IsRunning = false;
            _status.IsIterationInFlight = false;
            _status.NextIterationAt = null;

            AutomatonDebug.Log("AutomatonLoopService.StopAsync: Stopped successfully, returning success result");
            return Task.FromResult(new AutomatonControlResult
            {
                Success = true,
                Message = "Autonomous mode disabled.",
                Status = CloneStatusUnsafe()
            });
        }
    }

    public AutomatonStatusSnapshot GetStatus()
    {
        AutomatonDebug.Log("AutomatonLoopService.GetStatus: Entry");
        
        lock (_lock)
        {
            var result = CloneStatusUnsafe();
            AutomatonDebug.Log($"AutomatonLoopService.GetStatus: Exiting - IsRunning={result.IsRunning}, IsIterationInFlight={result.IsIterationInFlight}");
            return result;
        }
    }

    public TimeSpan? GetDelayUntilNextIteration(string directory, DateTimeOffset now)
    {
        AutomatonDebug.Log($"AutomatonLoopService.GetDelayUntilNextIteration: Entry - directory={directory}, now={now}");
        
        lock (_lock)
        {
            if (!IsEligibleDirectoryUnsafe(directory) || !_status.IsRunning || _status.IsIterationInFlight)
            {
                AutomatonDebug.Log("AutomatonLoopService.GetDelayUntilNextIteration: Exiting - null (not eligible or busy)");
                return null;
            }

            if (_status.NextIterationAt == null)
            {
                AutomatonDebug.Log("AutomatonLoopService.GetDelayUntilNextIteration: Exiting - null (NextIterationAt is null)");
                return null;
            }

            var delay = _status.NextIterationAt.Value - now;
            var result = delay <= TimeSpan.Zero ? TimeSpan.Zero : delay;
            AutomatonDebug.Log($"AutomatonLoopService.GetDelayUntilNextIteration: Exiting - {result}");
            return result;
        }
    }

    public AutomatonInjectedTurn? TryBeginIteration(string directory, DateTimeOffset now)
    {
        AutomatonDebug.Log($"AutomatonLoopService.TryBeginIteration: Entry - directory={directory}, now={now}");
        
        lock (_lock)
        {
            if (!IsEligibleDirectoryUnsafe(directory) || !_status.IsRunning || _status.IsIterationInFlight)
            {
                AutomatonDebug.Log("AutomatonLoopService.TryBeginIteration: Exiting - null (not eligible or iteration in flight)");
                return null;
            }

            if (_status.NextIterationAt != null && _status.NextIterationAt > now)
            {
                AutomatonDebug.Log($"AutomatonLoopService.TryBeginIteration: Exiting - null (NextIterationAt={_status.NextIterationAt} > now={now})");
                return null;
            }

            _status.IsIterationInFlight = true;
            _status.LastError = null;

            AutomatonDebug.Log("AutomatonLoopService.TryBeginIteration: Iteration started, returning injected turn");
            return new AutomatonInjectedTurn
            {
                SystemMessage = "Automaton injected a continuation prompt.",
                Prompt = InjectedUserPrompt
            };
        }
    }

    public void CompleteIteration(DateTimeOffset completedAt, string? error = null)
    {
        AutomatonDebug.Log($"AutomatonLoopService.CompleteIteration: Entry - completedAt={completedAt}, error={(error == null ? "null" : error)}");
        
        lock (_lock)
        {
            _status.IsIterationInFlight = false;
            _status.LastIterationAt = completedAt;
            _status.LastError = error;
            _status.NextIterationAt = _status.IsRunning ? completedAt.Add(LoopInterval) : null;
            AutomatonDebug.Log($"AutomatonLoopService.CompleteIteration: Exiting - IsRunning={_status.IsRunning}, NextIterationAt={_status.NextIterationAt}");
        }
    }

    private bool IsEligibleDirectoryUnsafe(string directory)
    {
        return string.Equals(_status.Directory, directory, StringComparison.OrdinalIgnoreCase);
    }

    private AutomatonStatusSnapshot CloneStatusUnsafe()
    {
        return new AutomatonStatusSnapshot
        {
            IsRunning = _status.IsRunning,
            Directory = _status.Directory,
            StartedAt = _status.StartedAt,
            LastIterationAt = _status.LastIterationAt,
            NextIterationAt = _status.NextIterationAt,
            LastError = _status.LastError,
            IsIterationInFlight = _status.IsIterationInFlight
        };
    }
}
