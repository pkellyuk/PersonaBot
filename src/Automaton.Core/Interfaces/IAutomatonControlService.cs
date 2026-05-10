namespace Automaton.Core.Interfaces;

public interface IAutomatonControlService
{
    Task<AutomatonControlResult> StartAsync(ToolContext context, CancellationToken cancellationToken = default);
    Task<AutomatonControlResult> StopAsync(CancellationToken cancellationToken = default);
    AutomatonStatusSnapshot GetStatus();
    TimeSpan? GetDelayUntilNextIteration(string directory, DateTimeOffset now);
    AutomatonInjectedTurn? TryBeginIteration(string directory, DateTimeOffset now);
    void CompleteIteration(DateTimeOffset completedAt, string? error = null);
}

public class AutomatonControlResult
{
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
    public AutomatonStatusSnapshot Status { get; set; } = new();
}

public class AutomatonStatusSnapshot
{
    public bool IsRunning { get; set; }
    public string Directory { get; set; } = string.Empty;
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? LastIterationAt { get; set; }
    public DateTimeOffset? NextIterationAt { get; set; }
    public string? LastError { get; set; }
    public bool IsIterationInFlight { get; set; }
}

public class AutomatonInjectedTurn
{
    public string SystemMessage { get; set; } = string.Empty;
    public string Prompt { get; set; } = string.Empty;
}
