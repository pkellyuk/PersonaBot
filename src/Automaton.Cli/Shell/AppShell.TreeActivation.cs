using Automaton.Core.Interfaces;
using Automaton.Core.Services;
using Tui = Terminal.Gui.Application;

namespace Automaton.Cli.Shell;

internal sealed partial class AppShell
{
    private readonly object _treeActivationSync = new();
    private readonly CancellationTokenSource _treeActivationStop = new();
    private IHostedWork? _treeActivationHost;
    private Task _treeActivationCompletion = Task.CompletedTask;
    private string? _treeStatus;
    private string _chatStatus = "Ready";
    internal Task TreeActivationCompletion { get { lock (_treeActivationSync) return _treeActivationCompletion; } }

    private void BeginTreeActivation(ProjectsTreeSelection selection, Func<ProjectsTreeSelection, CancellationToken, Task> handler)
    {
        if (_disposed || _treeActivationStop.IsCancellationRequested) return;
        TaskCompletionSource completion;
        lock (_treeActivationSync)
        {
            if (!_treeActivationCompletion.IsCompleted)
            {
                RunOnUiThread(() => SetTreeStatus("A chat switch is still pending. Wait for it to finish."));
                return;
            }
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _treeActivationCompletion = completion.Task;
        }
        var stop = _treeActivationStop.Token;
        var label = selection.RemoteStateName ?? selection.ThreadName ?? selection.RemoteDeviceName ?? "chat";
        RunOnUiThread(() => SetTreeStatus($"Opening {label}…"));
        if (_treeActivationHost != null)
        {
            // Hosted work starts inline. Keep the asynchronous fetch/switch off
            // the terminal context, which stops dispatching during shutdown.
            if (!_treeActivationHost.TryRun("CLI tree activation", token => Task.Run(() => ActivateAsync(token))))
            {
                RunOnUiThread(() => SetTreeStatus("Chat switching is unavailable while the CLI is stopping or at capacity."));
                completion.TrySetResult();
            }
        }
        else _ = Task.Run(() => ActivateAsync(CancellationToken.None));

        async Task ActivateAsync(CancellationToken hostToken)
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(hostToken, stop);
            try
            {
                cancellation.Token.ThrowIfCancellationRequested();
                await handler(selection, cancellation.Token).ConfigureAwait(false);
                await FinishOnUiAsync(selection, null, cancellation.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"[TREE] Activation failed: {ex.Message}");
                try { await FinishOnUiAsync(selection, ex.Message, cancellation.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
                catch (Exception uiError) { AutomatonDebug.LogError($"[TREE] Could not present activation failure: {uiError.Message}"); }
            }
            finally { completion.TrySetResult(); }
        }
    }

    private Task FinishOnUiAsync(ProjectsTreeSelection selection, string? error, CancellationToken token)
    {
        var loop = _mainLoop;
        if (_disposed || loop == null || !ReferenceEquals(loop, Tui.MainLoop)) return Task.CompletedTask;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        loop.Invoke(() =>
        {
            try
            {
                if (!_disposed && !token.IsCancellationRequested && ReferenceEquals(loop, Tui.MainLoop))
                {
                    if (error == null)
                    {
                        NavigateCore("chat");
                        _treePane?.SetCurrent(selection);
                    }
                    else
                    {
                        Chat.AddErrorMessage($"Could not open chat: {error}");
                        SetTreeStatus($"Could not open chat: {error}");
                    }
                }
                completion.TrySetResult();
            }
            catch (Exception ex) { completion.TrySetException(ex); }
        });
        return completion.Task.WaitAsync(token);
    }

    private void SetTreeStatus(string? text)
    {
        _treeStatus = text;
        _statusBar?.SetStatus(text ?? _chatStatus);
    }
}
