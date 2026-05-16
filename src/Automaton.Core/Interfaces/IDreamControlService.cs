namespace Automaton.Core.Interfaces;

/// <summary>
/// Service for controlling the Dream loop. The Dream loop is structurally identical
/// to the Automaton loop — same start/stop/iteration cadence — but injects a different
/// prompt that asks the LLM to curate dream mirrors of past conversations.
///
/// The shape mirrors <see cref="IAutomatonControlService"/> deliberately, so the UI
/// can use them with the same pattern.
/// </summary>
public interface IDreamControlService
{
    Task<DreamControlResult> StartAsync(ToolContext context, CancellationToken cancellationToken = default);
    Task<DreamControlResult> StopAsync(CancellationToken cancellationToken = default);
    DreamStatusSnapshot GetStatus();
    TimeSpan? GetDelayUntilNextIteration(string directory, DateTimeOffset now);
    DreamInjectedTurn? TryBeginIteration(string directory, DateTimeOffset now);
    void CompleteIteration(DateTimeOffset completedAt, string? error = null);
}

public class DreamControlResult
{
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
    public DreamStatusSnapshot Status { get; set; } = new();
}

public class DreamStatusSnapshot
{
    public bool IsRunning { get; set; }
    public string Directory { get; set; } = string.Empty;
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? LastIterationAt { get; set; }
    public DateTimeOffset? NextIterationAt { get; set; }
    public string? LastError { get; set; }
    public bool IsIterationInFlight { get; set; }
}

public class DreamInjectedTurn
{
    public string SystemMessage { get; set; } = string.Empty;
    public string Prompt { get; set; } = string.Empty;
}
