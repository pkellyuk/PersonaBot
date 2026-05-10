using Automaton.Core.Interfaces;
using Microsoft.Extensions.Logging;

namespace Automaton.Cli.Services;

internal sealed class AutomatonLoopService : IAutomatonControlService
{
    private static readonly TimeSpan LoopInterval = TimeSpan.FromSeconds(5);
    private const string InjectedUserPrompt =
        "[AUTOMATION] This prompt was injected by the automaton scheduler, not typed by the human user. " +
        "Please continue to implement the goals, then update each goal's status until we reach 100% completion.";

    private readonly object _lock = new();
    private readonly ILogger<AutomatonLoopService>? _logger;
    private AutomatonStatusSnapshot _status = new();

    public AutomatonLoopService(ILogger<AutomatonLoopService>? logger = null)
    {
        _logger = logger;
    }

    public Task<AutomatonControlResult> StartAsync(ToolContext context, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (_status.IsRunning)
            {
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

            return Task.FromResult(new AutomatonControlResult
            {
                Success = true,
                Message = "Automaton started. Future iterations will be injected into the normal chat loop.",
                Status = CloneStatusUnsafe()
            });
        }
    }

    public Task<AutomatonControlResult> StopAsync(CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (!_status.IsRunning)
            {
                return Task.FromResult(new AutomatonControlResult
                {
                    Success = false,
                    Message = "Automaton is not running.",
                    Status = CloneStatusUnsafe()
                });
            }

            _status.IsRunning = false;
            _status.IsIterationInFlight = false;
            _status.NextIterationAt = null;

            return Task.FromResult(new AutomatonControlResult
            {
                Success = true,
                Message = "Automaton stopped.",
                Status = CloneStatusUnsafe()
            });
        }
    }

    public AutomatonStatusSnapshot GetStatus()
    {
        lock (_lock)
        {
            return CloneStatusUnsafe();
        }
    }

    public TimeSpan? GetDelayUntilNextIteration(string directory, DateTimeOffset now)
    {
        lock (_lock)
        {
            if (!IsEligibleDirectoryUnsafe(directory) || !_status.IsRunning || _status.IsIterationInFlight)
            {
                return null;
            }

            if (_status.NextIterationAt == null)
            {
                return null;
            }

            var delay = _status.NextIterationAt.Value - now;
            return delay <= TimeSpan.Zero ? TimeSpan.Zero : delay;
        }
    }

    public AutomatonInjectedTurn? TryBeginIteration(string directory, DateTimeOffset now)
    {
        lock (_lock)
        {
            if (!IsEligibleDirectoryUnsafe(directory) || !_status.IsRunning || _status.IsIterationInFlight)
            {
                return null;
            }

            if (_status.NextIterationAt != null && _status.NextIterationAt > now)
            {
                return null;
            }

            _status.IsIterationInFlight = true;
            _status.LastError = null;

            _logger?.LogInformation("Injecting automaton continuation turn for {Directory}", directory);

            return new AutomatonInjectedTurn
            {
                SystemMessage = "Automaton injected a continuation prompt.",
                Prompt = InjectedUserPrompt
            };
        }
    }

    public void CompleteIteration(DateTimeOffset completedAt, string? error = null)
    {
        lock (_lock)
        {
            _status.IsIterationInFlight = false;
            _status.LastIterationAt = completedAt;
            _status.LastError = error;
            _status.NextIterationAt = _status.IsRunning ? completedAt.Add(LoopInterval) : null;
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
