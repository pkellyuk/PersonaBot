namespace Automaton.Core.Interfaces;

public interface IAutomatonControlService
{
    Task<AutomatonControlResult> StartAsync(ToolContext context, CancellationToken cancellationToken = default);
    Task<AutomatonControlResult> StopAsync(CancellationToken cancellationToken = default);
    AutomatonStatusSnapshot GetStatus();
    TimeSpan? GetDelayUntilNextIteration(string directory, DateTimeOffset now);
    AutomatonInjectedTurn? TryBeginIteration(string directory, DateTimeOffset now);
    void CompleteIteration(DateTimeOffset completedAt, string? error = null);

    // ── Per-chat form (GOALSUPDATE.md 8.3) ──
    //
    // Two chats in one project share a directory, so a directory cannot say which chat a loop
    // belongs to; the chat's context can. These have default bodies that fall back to the
    // directory form, so an implementation written before them keeps compiling and behaving
    // exactly as it did.

    /// <summary>
    /// Starts the loop for the chat that owns <paramref name="context"/>. A human starting it
    /// gets a fresh budget; a model starting it again through a tool does not.
    /// </summary>
    Task<AutomatonControlResult> StartAsync(ToolContext context, bool startedByHuman, CancellationToken cancellationToken = default)
    {
        return StartAsync(context, cancellationToken);
    }

    Task<AutomatonControlResult> StopAsync(ToolContext context, CancellationToken cancellationToken = default)
    {
        return StopAsync(cancellationToken);
    }

    TimeSpan? GetDelayUntilNextIteration(ToolContext context, DateTimeOffset now)
    {
        return GetDelayUntilNextIteration(context?.Directory ?? string.Empty, now);
    }

    AutomatonInjectedTurn? TryBeginIteration(ToolContext context, DateTimeOffset now)
    {
        return TryBeginIteration(context?.Directory ?? string.Empty, now);
    }

    void CompleteIteration(ToolContext context, DateTimeOffset completedAt, string? error = null)
    {
        CompleteIteration(completedAt, error);
    }

    /// <summary>Whether a loop is running for this particular chat.</summary>
    bool IsRunningFor(ToolContext context)
    {
        return GetStatus().IsRunning;
    }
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

    /// <summary>The chat the loop belongs to, when the implementation tracks loops per chat.</summary>
    public string? SessionId { get; set; }

    /// <summary>The goal the loop is working on, when there is one.</summary>
    public string? GoalId { get; set; }

    /// <summary>Why the loop last stopped itself, written for the human.</summary>
    public string? StopReason { get; set; }
}

public class AutomatonInjectedTurn
{
    public string SystemMessage { get; set; } = string.Empty;
    public string Prompt { get; set; } = string.Empty;
}
