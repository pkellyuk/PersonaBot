using Automaton.Core.Interfaces;
using Automaton.Core.Services;

namespace Automaton.Headless;

/// <summary>
/// Status-only automaton control for a headless host.
///
/// The automaton loop is a head-level behaviour: it injects prompts into a chat the human
/// is watching. A host process runs conversations on behalf of whoever asked, so it has no
/// loop of its own to start. This exists because <c>DefaultRemoteCommandHandler</c> and the
/// start/stop tools both require the interface, and refusing clearly beats a null.
/// </summary>
internal sealed class HeadlessAutomatonControlService : IAutomatonControlService
{
    private const string NotSupportedMessage =
        "The automaton loop cannot be started from inside a headless host. It is driven by the head that owns the chat window: " +
        "the human turns on Auto for this chat there, and each automated turn is then sent to this host like any other message. " +
        "Carry on with the current task; do not try to start it again.";

    private readonly object _lock = new();
    private AutomatonStatusSnapshot _status = new();

    public Task<AutomatonControlResult> StartAsync(ToolContext context, CancellationToken cancellationToken = default)
    {
        AutomatonDebug.LogWarning("HeadlessAutomatonControlService.StartAsync: refused - not supported in a headless host");
        return Task.FromResult(new AutomatonControlResult
        {
            Success = false,
            Message = NotSupportedMessage,
            Status = GetStatus()
        });
    }

    public Task<AutomatonControlResult> StopAsync(CancellationToken cancellationToken = default)
    {
        AutomatonDebug.Log("HeadlessAutomatonControlService.StopAsync: nothing running to stop");
        return Task.FromResult(new AutomatonControlResult
        {
            Success = true,
            Message = "Nothing to stop: the automaton loop does not run in a headless host.",
            Status = GetStatus()
        });
    }

    public AutomatonStatusSnapshot GetStatus()
    {
        lock (_lock)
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

    public TimeSpan? GetDelayUntilNextIteration(string directory, DateTimeOffset now)
    {
        return null;
    }

    public AutomatonInjectedTurn? TryBeginIteration(string directory, DateTimeOffset now)
    {
        return null;
    }

    public void CompleteIteration(DateTimeOffset completedAt, string? error = null)
    {
        if (string.IsNullOrWhiteSpace(error))
        {
            return;
        }

        lock (_lock)
        {
            _status.LastError = error;
        }
    }
}
