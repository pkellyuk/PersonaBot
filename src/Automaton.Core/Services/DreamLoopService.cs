using Automaton.Core.Interfaces;

namespace Automaton.Core.Services;

/// <summary>
/// Loop service for the Dream feature. Structurally identical to
/// <see cref="AutomatonLoopService"/> — same lock-based eligibility check, same 5-second
/// iteration cadence — but injects the dream prompt that asks the LLM to curate mirrors
/// of past conversations using remember / get_conversation / dream_read / dream_write.
/// </summary>
public sealed class DreamLoopService : IDreamControlService
{
    private static readonly TimeSpan LoopInterval = TimeSpan.FromSeconds(5);

    private const string DreamSystemMessage = "Dream injected a curation prompt.";

    /// <summary>
    /// Default dream prompt. The user can override this in Settings → Dream Prompt,
    /// and TryInjectDreamPromptAsync substitutes the user's template when present.
    /// Exposed as <c>public</c> so the Settings UI can show the same default the
    /// runtime would otherwise fall back to.
    /// </summary>
    public const string DefaultDreamPrompt =
        "[DREAM] This prompt was injected by the dream scheduler, not typed by the human user. " +
        "Pick a conversation from chat history that has not yet been curated, or pick one that would benefit from refinement. " +
        "Use `dream_list` to see which mirrors already exist along with their IterationCount and LastDreamedAt — prefer mirrors with " +
        "iterationCount=0 (never curated) or with stale LastDreamedAt timestamps; spend less time re-touching mirrors you refined recently. " +
        "Then `remember` (source=\"chats\") to find candidate source conversations, and `get_conversation` to read the full source. " +
        "Cross-reference related conversations with further `remember` calls. " +
        "If a mirror already exists for the chosen SessionId, call `dream_read` first and refine it instead of starting fresh. " +
        "Consolidate the facts, reconcile contradictions, forget what's stale, reflect on patterns. " +
        "Then call `dream_write` with the source SessionId, a short title, and the curated messages. IterationCount auto-increments. " +
        "After writing one mirror, pick another conversation and continue. The user can stop you at any time by flipping the Dream toggle off.";

    private readonly object _lock = new();
    private DreamStatusSnapshot _status = new();

    public DreamLoopService()
    {
        AutomatonDebug.Log("DreamLoopService: Constructor entered");
        AutomatonDebug.Log("DreamLoopService: Constructor exiting");
    }

    public Task<DreamControlResult> StartAsync(ToolContext context, CancellationToken cancellationToken = default)
    {
        if (context == null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        AutomatonDebug.Log($"DreamLoopService.StartAsync: Entry - context.Directory={context.Directory}, cancellationToken.IsCancellationRequested={cancellationToken.IsCancellationRequested}");

        lock (_lock)
        {
            if (_status.IsRunning)
            {
                AutomatonDebug.LogWarning("DreamLoopService.StartAsync: Already running, returning failure result");
                return Task.FromResult(new DreamControlResult
                {
                    Success = false,
                    Message = "Dream loop is already running.",
                    Status = CloneStatusUnsafe()
                });
            }

            _status = new DreamStatusSnapshot
            {
                IsRunning = true,
                Directory = context.Directory,
                StartedAt = DateTimeOffset.UtcNow,
                LastIterationAt = null,
                NextIterationAt = DateTimeOffset.UtcNow,
                LastError = null,
                IsIterationInFlight = false
            };

            AutomatonDebug.Log("DreamLoopService.StartAsync: Started successfully");
            return Task.FromResult(new DreamControlResult
            {
                Success = true,
                Message = "Dream mode enabled. The agent will iterate over past conversations and write curated mirrors.",
                Status = CloneStatusUnsafe()
            });
        }
    }

    public Task<DreamControlResult> StopAsync(CancellationToken cancellationToken = default)
    {
        AutomatonDebug.Log($"DreamLoopService.StopAsync: Entry - cancellationToken.IsCancellationRequested={cancellationToken.IsCancellationRequested}");

        lock (_lock)
        {
            if (!_status.IsRunning)
            {
                AutomatonDebug.LogWarning("DreamLoopService.StopAsync: Not running, returning failure result");
                return Task.FromResult(new DreamControlResult
                {
                    Success = false,
                    Message = "Dream loop is not running.",
                    Status = CloneStatusUnsafe()
                });
            }

            _status.IsRunning = false;
            _status.IsIterationInFlight = false;
            _status.NextIterationAt = null;

            AutomatonDebug.Log("DreamLoopService.StopAsync: Stopped successfully");
            return Task.FromResult(new DreamControlResult
            {
                Success = true,
                Message = "Dream mode disabled.",
                Status = CloneStatusUnsafe()
            });
        }
    }

    public DreamStatusSnapshot GetStatus()
    {
        AutomatonDebug.Log("DreamLoopService.GetStatus: Entry");

        lock (_lock)
        {
            var result = CloneStatusUnsafe();
            AutomatonDebug.Log($"DreamLoopService.GetStatus: Exiting - IsRunning={result.IsRunning}, IsIterationInFlight={result.IsIterationInFlight}");
            return result;
        }
    }

    public TimeSpan? GetDelayUntilNextIteration(string directory, DateTimeOffset now)
    {
        AutomatonDebug.Log($"DreamLoopService.GetDelayUntilNextIteration: Entry - directory={directory}, now={now}");

        lock (_lock)
        {
            if (!IsEligibleDirectoryUnsafe(directory) || !_status.IsRunning || _status.IsIterationInFlight)
            {
                AutomatonDebug.Log("DreamLoopService.GetDelayUntilNextIteration: Exiting - null (not eligible or busy)");
                return null;
            }

            if (_status.NextIterationAt == null)
            {
                AutomatonDebug.Log("DreamLoopService.GetDelayUntilNextIteration: Exiting - null (NextIterationAt is null)");
                return null;
            }

            var delay = _status.NextIterationAt.Value - now;
            var result = delay <= TimeSpan.Zero ? TimeSpan.Zero : delay;
            AutomatonDebug.Log($"DreamLoopService.GetDelayUntilNextIteration: Exiting - {result}");
            return result;
        }
    }

    public DreamInjectedTurn? TryBeginIteration(string directory, DateTimeOffset now)
    {
        AutomatonDebug.Log($"DreamLoopService.TryBeginIteration: Entry - directory={directory}, now={now}");

        lock (_lock)
        {
            if (!IsEligibleDirectoryUnsafe(directory) || !_status.IsRunning || _status.IsIterationInFlight)
            {
                AutomatonDebug.Log("DreamLoopService.TryBeginIteration: Exiting - null (not eligible or iteration in flight)");
                return null;
            }

            if (_status.NextIterationAt != null && _status.NextIterationAt > now)
            {
                AutomatonDebug.Log($"DreamLoopService.TryBeginIteration: Exiting - null (NextIterationAt={_status.NextIterationAt} > now={now})");
                return null;
            }

            _status.IsIterationInFlight = true;
            _status.LastError = null;

            AutomatonDebug.Log("DreamLoopService.TryBeginIteration: Iteration started, returning injected turn");
            return new DreamInjectedTurn
            {
                SystemMessage = DreamSystemMessage,
                Prompt = DefaultDreamPrompt
            };
        }
    }

    public void CompleteIteration(DateTimeOffset completedAt, string? error = null)
    {
        AutomatonDebug.Log($"DreamLoopService.CompleteIteration: Entry - completedAt={completedAt}, error={(error == null ? "null" : error)}");

        lock (_lock)
        {
            _status.IsIterationInFlight = false;
            _status.LastIterationAt = completedAt;
            _status.LastError = error;
            _status.NextIterationAt = _status.IsRunning ? completedAt.Add(LoopInterval) : null;
            AutomatonDebug.Log($"DreamLoopService.CompleteIteration: Exiting - IsRunning={_status.IsRunning}, NextIterationAt={_status.NextIterationAt}");
        }
    }

    private bool IsEligibleDirectoryUnsafe(string directory)
    {
        return string.Equals(_status.Directory, directory, StringComparison.OrdinalIgnoreCase);
    }

    private DreamStatusSnapshot CloneStatusUnsafe()
    {
        return new DreamStatusSnapshot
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
