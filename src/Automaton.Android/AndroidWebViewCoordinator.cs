using System;
using System.Threading;
using System.Threading.Tasks;
using Automaton.Core.Interfaces;

namespace Automaton.Android;

internal static class AndroidWebViewCoordinator
{
    private static readonly object SyncRoot = new();
    private static WeakReference<WebViewActivity>? _activityReference;
    private static PendingCommand? _pendingCommand;
    private static RuntimeWebViewState _state = new()
    {
        IsOpen = false,
        IsLoading = false,
        ReadyState = "complete",
        Url = "about:blank",
        Title = "Automaton WebView"
    };

    public static void RegisterActivity(WebViewActivity activity)
    {
        lock (SyncRoot)
        {
            _activityReference = new WeakReference<WebViewActivity>(activity);
            _state.IsOpen = true;
        }
    }

    public static void UnregisterActivity(WebViewActivity activity)
    {
        lock (SyncRoot)
        {
            if (_activityReference != null &&
                _activityReference.TryGetTarget(out var current) &&
                ReferenceEquals(current, activity))
            {
                _activityReference = null;
            }

            _state.IsOpen = false;
            _state.IsLoading = false;
        }
    }

    public static void QueueOpen(RuntimeWebViewOpenRequest request)
    {
        lock (SyncRoot)
        {
            _pendingCommand = PendingCommand.ForOpen(request);
            _state.IsOpen = true;
            _state.IsLoading = !string.IsNullOrWhiteSpace(request.Url) || !string.IsNullOrWhiteSpace(request.Html);
            _state.ReadyState = _state.IsLoading ? "loading" : "complete";
            if (!string.IsNullOrWhiteSpace(request.Url))
            {
                _state.Url = request.Url!;
            }
            if (!string.IsNullOrWhiteSpace(request.Title))
            {
                _state.Title = request.Title!;
            }
        }
    }

    public static void QueueNavigate(string url)
    {
        lock (SyncRoot)
        {
            _pendingCommand = PendingCommand.ForNavigate(url);
            _state.IsOpen = true;
            _state.IsLoading = true;
            _state.ReadyState = "loading";
            _state.Url = url;
        }
    }

    public static PendingCommand? ConsumePendingCommand()
    {
        lock (SyncRoot)
        {
            var command = _pendingCommand;
            _pendingCommand = null;
            return command;
        }
    }

    public static RuntimeWebViewState SnapshotState()
    {
        lock (SyncRoot)
        {
            return CloneState(_state);
        }
    }

    public static void UpdateState(Func<RuntimeWebViewState, RuntimeWebViewState> updater)
    {
        lock (SyncRoot)
        {
            _state = updater(CloneState(_state));
        }
    }

    public static async Task<T> ExecuteOnActivityAsync<T>(Func<WebViewActivity, Task<T>> action, CancellationToken cancellationToken = default)
    {
        WebViewActivity activity;
        lock (SyncRoot)
        {
            if (_activityReference == null || !_activityReference.TryGetTarget(out activity!))
            {
                throw new InvalidOperationException("Android webview is not currently open.");
            }
        }

        return await activity.InvokeOnUiAsync(action, cancellationToken);
    }

    private static RuntimeWebViewState CloneState(RuntimeWebViewState state)
    {
        return new RuntimeWebViewState
        {
            IsOpen = state.IsOpen,
            IsLoading = state.IsLoading,
            ReadyState = state.ReadyState,
            Url = state.Url,
            Title = state.Title
        };
    }

    internal sealed class PendingCommand
    {
        public RuntimeWebViewOpenRequest? OpenRequest { get; init; }
        public string? NavigateUrl { get; init; }

        public static PendingCommand ForOpen(RuntimeWebViewOpenRequest request) => new() { OpenRequest = request };
        public static PendingCommand ForNavigate(string url) => new() { NavigateUrl = url };
    }
}
