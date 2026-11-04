using Automaton.Cli.Shell;
using Automaton.Core.Interfaces;

namespace Automaton.Cli.Services;

public partial class Application
{
    private readonly CliChangeReview _changeReview = new();
    private readonly SemaphoreSlim _reviewInspection = new(1, 1);
    private readonly object _reviewOwnerSync = new();
    private (string? State, string? Project)? _changeReviewOwner;

    internal void ConfigureChangeReview(AppShell shell, ToolContext context)
    {
        shell.Review.Configure((workingTree, token) => InspectOwnedAsync(linked => LoadAsync(workingTree, linked), token));
        async Task<CliReviewResult> LoadAsync(bool workingTree, CancellationToken token)
        {
            var directory = context.Directory;
            var owner = (context.ConversationStateId, context.ProjectId);
            if (_activeRemoteConversation != null || _activeRemoteSession != null)
                return new(directory, "Review changes", [], "Peer-owned folders cannot be inspected by local Git review. Select a local chat.", false);
            if (!workingTree)
            {
                lock (_reviewOwnerSync)
                return _changeReviewOwner == owner && _changeReview.Latest != null ? _changeReview.Latest :
                    new(directory, "Latest local turn", [], "No captured local turn for this chat in this CLI session. Use Actions to inspect the working tree against HEAD.", false);
            }
            var baseline = await _changeReview.CaptureAsync(directory, token);
            var result = await _changeReview.ReviewAsync(baseline, true, token);
            if (owner != (context.ConversationStateId, context.ProjectId) || directory != context.Directory || _activeRemoteConversation != null || _activeRemoteSession != null)
                return new(directory, "Review changes", [], "Chat changed during review. Refresh in the selected local chat.", false);
            return result;
        }
    }

    internal Task<CliReviewResult> InspectOwnedAsync(Func<CancellationToken, Task<CliReviewResult>> load, CancellationToken pageToken)
    {
        if (!_reviewInspection.Wait(0)) return Task.FromResult(new CliReviewResult("", "Review changes", [], "An inspection is already running. Refresh when it finishes.", false));
        var completion = new TaskCompletionSource<CliReviewResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_hostedWork.TryRun("inspect local changes", async hostToken =>
        {
            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(pageToken, hostToken);
                linked.Token.ThrowIfCancellationRequested();
                completion.TrySetResult(await load(linked.Token));
            }
            catch (Exception ex) { completion.TrySetException(ex); }
            finally { _reviewInspection.Release(); }
        }))
        {
            _reviewInspection.Release(); completion.TrySetResult(new("", "Review changes", [], "CLI shutdown has closed inspection admission.", false));
        }
        return completion.Task;
    }

    internal async Task<CliReviewBaseline?> BeginChangeReviewAsync(ToolContext context, CancellationToken token)
    {
        lock (_reviewOwnerSync)
        {
            _changeReviewOwner = (context.ConversationStateId, context.ProjectId);
            _changeReview.Starting(context.Directory);
        }
        try { return await _changeReview.CaptureAsync(context.Directory, token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) { _changeReview.Failed(context.Directory, ex); return null; }
    }

    internal async Task FinishChangeReviewAsync(CliReviewBaseline? baseline, CancellationToken token)
    {
        if (baseline == null) return;
        try { await _changeReview.FinishAsync(baseline, token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { _changeReview.Failed(baseline.Root, new OperationCanceledException("CLI shutdown interrupted change review.")); }
    }
}
