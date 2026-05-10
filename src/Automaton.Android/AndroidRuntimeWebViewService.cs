using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Automaton.Core.Interfaces;

namespace Automaton.Android;

public sealed class AndroidRuntimeWebViewService : IRuntimeWebViewService
{
    public Task<RuntimeWebViewState> OpenAsync(RuntimeWebViewOpenRequest request, CancellationToken cancellationToken = default)
    {
        AndroidWebViewCoordinator.QueueOpen(request);
        LaunchActivity();
        return Task.FromResult(AndroidWebViewCoordinator.SnapshotState());
    }

    public Task<RuntimeWebViewState> NavigateAsync(string url, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            throw new ArgumentException("url is required");
        }

        AndroidWebViewCoordinator.QueueNavigate(url);
        LaunchActivity();
        return Task.FromResult(AndroidWebViewCoordinator.SnapshotState());
    }

    public Task<RuntimeWebViewState> GetStateAsync(CancellationToken cancellationToken = default)
    {
        return Task.FromResult(AndroidWebViewCoordinator.SnapshotState());
    }

    public Task<RuntimeWebViewEvalResult> ExecuteScriptAsync(string script, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(script))
        {
            throw new ArgumentException("script is required");
        }

        return AndroidWebViewCoordinator.ExecuteOnActivityAsync(activity => activity.ExecuteScriptAsync(script), cancellationToken);
    }

    public Task<RuntimeWebViewSnapshot> SnapshotAsync(RuntimeWebViewSnapshotOptions? options = null, CancellationToken cancellationToken = default)
    {
        return AndroidWebViewCoordinator.ExecuteOnActivityAsync(
            activity => activity.SnapshotAsync(options ?? new RuntimeWebViewSnapshotOptions()),
            cancellationToken);
    }

    public async Task<RuntimeWebViewState> CloseAsync(CancellationToken cancellationToken = default)
    {
        var state = AndroidWebViewCoordinator.SnapshotState();
        if (!state.IsOpen)
        {
            return state;
        }

        await AndroidWebViewCoordinator.ExecuteOnActivityAsync(
            async activity =>
            {
                activity.CloseWebView();
                return await Task.FromResult(AndroidWebViewCoordinator.SnapshotState());
            },
            cancellationToken);

        return AndroidWebViewCoordinator.SnapshotState();
    }

    private static void LaunchActivity()
    {
        var context = Application.Context;
        var intent = new Intent(context, typeof(WebViewActivity));
        intent.AddFlags(ActivityFlags.NewTask | ActivityFlags.SingleTop | ActivityFlags.ClearTop);
        context.StartActivity(intent);
    }
}
