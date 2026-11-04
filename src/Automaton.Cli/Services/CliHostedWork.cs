using Automaton.Core.Interfaces;
using Automaton.Core.Services;
using Automaton.Core.Models;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Automaton.Cli.Services;

/// <summary>Keeps callback work inside the CLI profile and service lifetime.</summary>
internal sealed class CliHostedWork : IHostedWork, IAsyncDisposable
{
    private readonly IConnectionSendQueue? outbound;
    private readonly CliRemoteRequestLimits _requestLimits;
    private readonly object _sync = new();
    private readonly CancellationTokenSource _stop;
    private sealed record Request(string Peer, string Id, long Bytes, CancellationTokenSource Lifetime);
    private readonly Dictionary<(string Peer, string Id), Request> _requests = [];
    private long _requestBytes;
    private readonly HashSet<TaskCompletionSource> _active = [];
    private readonly HashSet<TaskCompletionSource> _cleanup = [];
    private readonly List<Exception> _errors = [];
    private bool _closed;
    private bool _cleanupClosed;
    private Task? _dispose;

    public RemoteRetentionLimits RemoteRetention { get; }
    public RemoteQueryResponseLimits RemoteQueryResponses { get; }
    public void FailRemotePeer(string peer, string reason) => outbound?.FailPeer(peer, reason);
    public Action<string>? CaptureRemotePeerFailure(string peer) => outbound?.CapturePeerFailure(peer);

    internal CliHostedWork(CancellationToken applicationToken, IConnectionSendQueue? outbound = null, CliRemoteRequestLimits? requestLimits = null,
        RemoteRetentionLimits? retentionLimits = null, RemoteQueryResponseLimits? queryResponseLimits = null)
    {
        this.outbound = outbound;
        _requestLimits = requestLimits ?? CliRemoteRequestLimits.Default;
        RemoteRetention = retentionLimits ?? new(256, 64, 128L * 1024 * 1024, 64L * 1024 * 1024,
            200, 4096, 128, 200, 4096, 262_144, 4_194_304);
        RemoteRetention.Validate();
        RemoteQueryResponses = queryResponseLimits ?? new(32, 8, 128L * 1024 * 1024, 256L * 1024 * 1024, 262_144, 128, 4096, 32L * 1024 * 1024);
        RemoteQueryResponses.Validate();
        if (_requestLimits.Requests <= 0 || _requestLimits.RequestsPerPeer <= 0 || _requestLimits.BodyBytes <= 0 || _requestLimits.BodyBytesPerPeer <= 0)
            throw new ArgumentOutOfRangeException(nameof(requestLimits));
        _stop = CancellationTokenSource.CreateLinkedTokenSource(applicationToken);
    }

    public RemoteRequestAdmission TryRunRemoteRequest(string name, ConnectionEnvelope envelope, Func<CancellationToken, Task> operation)
    {
        ArgumentNullException.ThrowIfNull(operation);
        if (string.IsNullOrWhiteSpace(envelope.SourceDeviceId) || envelope.SourceDeviceId.Length > 128 ||
            string.IsNullOrWhiteSpace(envelope.Id) || envelope.Id.Length > 128) return RemoteRequestAdmission.Refused;
        var bytes = envelope.Body.ValueKind == JsonValueKind.Undefined ? 0 : JsonMarshal.GetRawUtf8Value(envelope.Body).Length;
        TaskCompletionSource completion; Request request;
        lock (_sync)
        {
            if (_closed || _stop.IsCancellationRequested) return RemoteRequestAdmission.Refused;
            if (_requests.ContainsKey((envelope.SourceDeviceId, envelope.Id))) return RemoteRequestAdmission.Duplicate;
            var peer = _requests.Values.Where(item => item.Peer == envelope.SourceDeviceId).ToArray();
            if (_requests.Count >= _requestLimits.Requests || peer.Length >= _requestLimits.RequestsPerPeer ||
                bytes > _requestLimits.BodyBytes - _requestBytes || bytes > _requestLimits.BodyBytesPerPeer - peer.Sum(item => item.Bytes))
                return RemoteRequestAdmission.Refused;
            request = new(envelope.SourceDeviceId, envelope.Id, bytes, CancellationTokenSource.CreateLinkedTokenSource(_stop.Token));
            _requests.Add((request.Peer, request.Id), request); _requestBytes += bytes;
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously); _active.Add(completion);
        }
        _ = RunAsync(name, operation, completion, request.Lifetime.Token, request: request);
        return RemoteRequestAdmission.Accepted;
    }

    public bool CancelRemoteRequest(string peer, string requestId)
    {
        Request? request; lock (_sync) _requests.TryGetValue((peer, requestId), out request);
        if (request == null) return false;
        Cancel(request); return true;
    }

    public void CancelRemoteRequests(string? peer)
    {
        Request[] requests; lock (_sync) requests = _requests.Values.Where(item => peer == null || item.Peer == peer).ToArray();
        foreach (var request in requests) Cancel(request);
    }

    private static void Cancel(Request request)
    {
        try { request.Lifetime.Cancel(); }
        catch (ObjectDisposedException) { /* The admitted request already drained. */ }
        catch (AggregateException ex) { AutomatonDebug.LogError($"Remote cancellation callback failed: {ex.Message}"); }
    }

    public bool TryRun(string name, Func<CancellationToken, Task> operation)
    {
        ArgumentNullException.ThrowIfNull(operation);
        TaskCompletionSource completion;
        lock (_sync)
        {
            if (_closed || _stop.IsCancellationRequested) return false;
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _active.Add(completion);
        }
        _ = RunAsync(name, operation, completion, _stop.Token);
        return true;
    }

    public bool TryRunCleanup(string name, Func<CancellationToken, Task> operation)
    {
        ArgumentNullException.ThrowIfNull(operation);
        TaskCompletionSource completion; CancellationTokenSource lifetime;
        lock (_sync)
        {
            if (_cleanupClosed || _cleanup.Count >= 128) return false;
            lifetime = new(TimeSpan.FromSeconds(5));
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously); _cleanup.Add(completion);
        }
        _ = RunAsync(name, operation, completion, lifetime.Token, lifetime);
        return true;
    }

    private async Task RunAsync(string name, Func<CancellationToken, Task> operation, TaskCompletionSource completion,
        CancellationToken token, CancellationTokenSource? cleanupLifetime = null, Request? request = null)
    {
        try { await operation(token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            lock (_sync) { if (_errors.Count < 32) _errors.Add(new InvalidOperationException($"Hosted work '{name}' failed.", ex)); }
            AutomatonDebug.LogError($"CLI hosted work '{name}' failed: {ex.Message}");
        }
        finally
        {
            cleanupLifetime?.Dispose();
            request?.Lifetime.Dispose();
            lock (_sync)
            {
                if (request != null) { _requests.Remove((request.Peer, request.Id)); _requestBytes -= request.Bytes; }
                completion.TrySetResult(); _active.Remove(completion); _cleanup.Remove(completion);
            }
        }
    }

    internal void StopAccepting() { lock (_sync) _closed = true; }
    public Task WaitForOutboundCapacityAsync(string peer, CancellationToken token) => outbound?.WaitForCapacityAsync(peer, token) ?? Task.CompletedTask;

    public Automaton.Core.Streaming.RawStreamRecorder CreateRawStreamRecorder() => new(32 * 1024 * 1024, 262_144);

    internal Task<T> RunAsync<T>(string name, Func<CancellationToken, Task<T>> operation, CancellationToken callerToken)
    {
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!TryRun(name, async token =>
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(callerToken, token);
            try { result.TrySetResult(await operation(lifetime.Token).ConfigureAwait(false)); }
            catch (OperationCanceledException ex) when (lifetime.IsCancellationRequested && ex is not CliExecutionBudgetExceededException)
            { result.TrySetCanceled(ex.CancellationToken); }
            catch (Exception ex) { result.TrySetException(ex); }
        })) result.TrySetCanceled(new CancellationToken(true));
        return result.Task;
    }

    public ValueTask DisposeAsync()
    {
        TaskCompletionSource? completion = null; Task dispose;
        lock (_sync)
        {
            _closed = true;
            if (_dispose == null) { completion = new(TaskCreationOptions.RunContinuationsAsynchronously); _dispose = completion.Task; }
            dispose = _dispose;
        }
        if (completion != null) _ = DrainAsync(completion);
        return new(dispose);
    }

    private async Task DrainAsync(TaskCompletionSource completion)
    {
        Exception? failure = null;
        try
        {
            Task[] active; lock (_sync) active = _active.Select(item => item.Task).ToArray();
            try { _stop.Cancel(); }
            catch (Exception ex) { lock (_sync) { if (_errors.Count < 32) _errors.Add(ex); } }
            await Task.WhenAll(active).ConfigureAwait(false);
            Task[] cleanup;
            lock (_sync) { _cleanupClosed = true; cleanup = _cleanup.Select(item => item.Task).ToArray(); }
            await Task.WhenAll(cleanup).ConfigureAwait(false);
            Exception[] errors; lock (_sync) errors = _errors.ToArray();
            if (errors.Length != 0) failure = new AggregateException("CLI hosted work failed during its lifetime.", errors);
        }
        catch (Exception ex) { failure = ex; }
        finally { _stop.Dispose(); }
        if (failure == null) completion.TrySetResult(); else completion.TrySetException(failure);
    }
}
