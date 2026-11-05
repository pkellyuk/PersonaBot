using Automaton.Core.Interfaces;
using Automaton.Core.Models;

namespace Automaton.Core.Services;

public sealed partial class RemoteSessionService
{
    private readonly IHostedWork? _workHost;
    private int _disposed;

    private void RunHostCallback(string name, Action callback)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        if (_workHost == null) { callback(); return; }
        _workHost.TryRun(name, token => { token.ThrowIfCancellationRequested(); callback(); return Task.CompletedTask; });
    }

    private bool StartRemoteWork(string name, Func<CancellationToken, Task> operation, bool background = false)
    {
        if (Volatile.Read(ref _disposed) != 0) return false;
        Func<CancellationToken, Task> run = background ? token => Task.Run(() => operation(token)) : operation;
        if (_workHost != null) return _workHost.TryRun(name, run);
        _ = ObserveUnhostedAsync(name, run);
        return true;
    }

    private static async Task ObserveUnhostedAsync(string name, Func<CancellationToken, Task> operation)
    {
        try { await operation(CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) { AutomatonDebug.LogError($"Remote work '{name}' failed: {ex.Message}"); }
    }

    private bool StartRemoteRequest(ConnectionEnvelope envelope, string name, Func<CancellationToken, Task> operation,
        bool background = false, Action? refused = null)
    {
        if (_workHost == null) return StartRemoteWork(name, operation, background);
        Func<CancellationToken, Task> run = background ? token => Task.Run(() => operation(token)) : operation;
        var result = Volatile.Read(ref _disposed) != 0 ? RemoteRequestAdmission.Refused : _workHost.TryRunRemoteRequest(name, envelope, run);
        if (result == RemoteRequestAdmission.Refused)
        {
            if (refused != null) refused();
            else RejectRemoteRequest(envelope);
        }
        // A duplicate shares the original request's eventual response. Do not
        // execute it or fail the original caller while its work is still active.
        return result == RemoteRequestAdmission.Accepted;
    }

    private void RejectRemoteRequest(ConnectionEnvelope envelope)
    {
        const string error = "Remote request not started: the host is busy, stopping, or the request metadata exceeds its admission limits. No work was replayed.";
        try
        {
            var reply = envelope.Type switch
            {
                ConnectionMessageTypes.ToolInvoke => ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.ToolInvokeResponse, LocalDeviceId,
                    new ToolInvokeResponseBody { Error = error }, envelope.SourceDeviceId, envelope.Id),
                ConnectionMessageTypes.RememberSearch => ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.RememberSearchResponse, LocalDeviceId,
                    new RememberSearchResponseBody { Error = error }, envelope.SourceDeviceId, envelope.Id),
                ConnectionMessageTypes.RememberGet => ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.RememberGetResponse, LocalDeviceId,
                    new RememberGetResponseBody { Error = error }, envelope.SourceDeviceId, envelope.Id),
                _ => ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.SessionEvent, LocalDeviceId,
                    new SessionEventBody { Kind = "error", Stream = "session", Chunk = error, Seq = NextSequence(envelope.SourceDeviceId) }, envelope.SourceDeviceId, envelope.Id)
            };
            EmitOutbound(reply);
        }
        catch (Exception ex) { AutomatonDebug.LogWarning($"Remote admission refusal transport failed: {ex.Message}"); }
    }

    private void OnHostedProjectTreeChanged() => RunHostCallback("remote project tree changed", PublishCurrentTreeSnapshot);
    private void OnHostedConversationSaved(ConversationSavedEventInfo info) => RunHostCallback("remote conversation saved", () => OnConversationSavedDetailed(info));
    private void OnHostedConversationStreaming(ConversationStreamingEventInfo info) => RunHostCallback("remote streaming update", () => OnConversationStreamingUpdated(info));
    private void OnHostedContextUsage(ConversationContextUsageEventInfo info) => RunHostCallback("remote context usage", () => OnConversationContextUsage(info));
    private void OnHostedStreamEvent(ConversationStreamEventInfo info) => RunHostCallback("remote stream event", () => OnConversationStreamEvent(info));
    private void OnHostedGenerationStatus(ConversationGenerationStatusEventInfo info) => RunHostCallback("remote generation status", () => OnConversationGenerationStatusChanged(info));
    private void OnHostedBusyTick(object? state) => RunHostCallback("remote busy rebroadcast", () => OnBusyRebroadcastTimerTick(state));

    /// <summary>Detach event sources after the owning work host has been drained.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        SystemEvents.OnProjectTreeChanged -= OnHostedProjectTreeChanged;
        SystemEvents.OnConversationSavedDetailed -= OnHostedConversationSaved;
        SystemEvents.OnConversationStreamingUpdated -= OnHostedConversationStreaming;
        SystemEvents.OnConversationContextUsage -= OnHostedContextUsage;
        SystemEvents.OnConversationStreamEvent -= OnHostedStreamEvent;
        SystemEvents.OnConversationGenerationStatusChanged -= OnHostedGenerationStatus;
        _busyRebroadcastTimer?.Dispose();
        if (ReferenceEquals(Current, this)) Current = null;
    }
}
