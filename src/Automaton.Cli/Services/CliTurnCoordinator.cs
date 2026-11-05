using Automaton.Cli.Pages;
using Automaton.Core.Interfaces;
using Automaton.Core.Services;

namespace Automaton.Cli.Services;

/// <summary>One owner for a complete turn or conversation activation, including checkpointing.</summary>
internal sealed class CliTurnCoordinator(CliExecutionLimits? limits = null)
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    internal async Task RunAsync(
        ChatPage chat,
        ToolContext context,
        CancellationToken applicationToken,
        Func<CancellationToken, Task> operation,
        Func<Task>? checkpoint = null,
        Action<string, string>? toolPolicy = null,
        Func<Action<string, string>?>? toolPolicyFactory = null)
    {
        ArgumentNullException.ThrowIfNull(chat);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(operation);
        await _gate.WaitAsync(applicationToken);
        try { await RunOwnedAsync(chat, context, applicationToken, operation, checkpoint, toolPolicy, toolPolicyFactory); }
        finally { _gate.Release(); }
    }

    private async Task RunOwnedAsync(ChatPage chat, ToolContext context, CancellationToken applicationToken,
        Func<CancellationToken, Task> operation, Func<Task>? checkpoint, Action<string, string>? toolPolicy, Func<Action<string, string>?>? toolPolicyFactory)
    {
        if (toolPolicyFactory != null) toolPolicy = toolPolicyFactory();
        using var turn = CancellationTokenSource.CreateLinkedTokenSource(applicationToken);
        CliReadOnlyViolationException? policyFailure = null;
        void EnforcePolicy(string id, string args)
        {
            if (policyFailure != null) throw policyFailure;
            try { toolPolicy?.Invoke(id, args); }
            catch (CliReadOnlyViolationException ex)
            {
                Interlocked.CompareExchange(ref policyFailure, ex, null);
                try { turn.Cancel(); } catch (AggregateException) { AutomatonDebug.Log("[CLI read-only] A cancellation callback failed; the blocked turn is draining."); }
                throw;
            }
        }
        await using var budget = new CliExecutionBudget(limits ?? CliExecutionLimits.Interactive, turn.Token)
        { ToolPolicy = toolPolicy == null ? null : EnforcePolicy };
        using var execution = ExecutionBudgetScope.Enter(budget);
        var previousToken = context.CancellationToken;
        context.CancellationToken = budget.Token;
        chat.SetModelCancellation(turn);
        chat.SetAssistantBusy(true, "Turn running");
        try
        {
            turn.Token.ThrowIfCancellationRequested();
            await operation(budget.Token);
            if (policyFailure != null) throw policyFailure;
            budget.Check();
            if (budget.HasOutstandingOperations) throw new InvalidOperationException("Managed operations were still running when the turn returned.");
        }
        catch (Exception) when (policyFailure != null) { throw policyFailure; }
        catch (Exception) when (budget.Failure != null) { throw budget.Failure; }
        finally
        {
            try
            {
                // Completed work must be saved even when Stop/quit cancelled the
                // execution token. Keep ownership until that save finishes.
                try { await budget.DisposeAsync().ConfigureAwait(false); }
                finally
                {
                    if (checkpoint != null) await checkpoint();
                }
            }
            finally
            {
                context.CancellationToken = previousToken;
                chat.SetModelCancellation(null);
                chat.SetAssistantBusy(false);
                chat.SetTransientStatus(null);
            }
        }
    }

    internal async Task<bool> TryActivateAsync(Func<Task> operation, CancellationToken applicationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        if (!await _gate.WaitAsync(0, applicationToken))
        {
            return false;
        }

        try
        {
            applicationToken.ThrowIfCancellationRequested();
            await operation();
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>After application cancellation, retain profile ownership through any active mutation/save.</summary>
    internal async Task DrainAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        _gate.Release();
    }
}
