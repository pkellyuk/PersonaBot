using System.Text.Json;
using Automaton.Core.Models;

namespace Automaton.Core.Services;

public sealed partial class RemoteSessionService
{
    private readonly SemaphoreSlim _memoryPageSlots = new(4, 4);
    private readonly Dictionary<(string Peer, string Id), CancellationTokenSource> _activeMemoryPages = [];
    private const int MaximumMemoryReplyCharacters = 8_000_000;

    private bool TryHandleMemoryPage(ConnectionEnvelope envelope)
    {
        if (envelope.Body.ValueKind != JsonValueKind.Object || !envelope.Body.TryGetProperty("page", out var page) || page.ValueKind == JsonValueKind.Null) return false;
        var local = LocalDeviceId;
        // Paging is deliberately targeted, never a broadcast or loopback command.
        if (envelope.TargetDeviceId != local || string.IsNullOrWhiteSpace(envelope.SourceDeviceId) || envelope.SourceDeviceId == local ||
            string.IsNullOrWhiteSpace(envelope.Id) || envelope.Id.Length > 128) return true;
        var key = (envelope.SourceDeviceId, envelope.Id);
        var search = envelope.Type == ConnectionMessageTypes.RememberSearch;
        CancellationTokenSource lifetime;
        lock (_lock)
        {
            if (_activeMemoryPages.ContainsKey(key)) return true;
            if (!_memoryPageSlots.Wait(0)) { Reply(null, null, "The owning host is busy serving history pages. Retry shortly."); return true; }
            lifetime = new(TimeSpan.FromSeconds(30));
            _activeMemoryPages.Add(key, lifetime);
        }
        if (!StartRemoteRequest(envelope, "remote memory page", async hostToken =>
        {
            using var executionLifetime = CancellationTokenSource.CreateLinkedTokenSource(hostToken, lifetime.Token);
            try
            {
                executionLifetime.Token.ThrowIfCancellationRequested();
                if (envelope.Body.GetRawText().Length > 65536) throw new ArgumentException("Memory paging request is too large.");
                var service = new MemoryPagingService(ConfigDatabase.Instance);
                if (search)
                {
                    var body = ConnectionMessageSerializer.DeserializeBody<RememberSearchBody>(envelope) ?? throw new ArgumentException("Invalid search request.");
                    var result = await service.SearchAsync(body.Query, body.Page ?? throw new ArgumentException("Missing page request."), executionLifetime.Token).ConfigureAwait(false);
                    executionLifetime.Token.ThrowIfCancellationRequested(); Reply(result, null, null);
                }
                else
                {
                    var body = ConnectionMessageSerializer.DeserializeBody<RememberGetBody>(envelope) ?? throw new ArgumentException("Invalid history request.");
                    var result = service.History(body.Page ?? throw new ArgumentException("Missing page request."), executionLifetime.Token);
                    executionLifetime.Token.ThrowIfCancellationRequested(); Reply(null, result, null);
                }
            }
            catch (OperationCanceledException) { Reply(null, null, "Memory page request cancelled or timed out."); }
            catch (Exception ex) { Reply(null, null, ex.Message); }
            finally
            {
                lock (_lock) _activeMemoryPages.Remove(key);
                lifetime.Dispose(); _memoryPageSlots.Release();
            }
        }, background: true, refused: () => Reply(null, null, "The owning host cannot admit another history request. Request not started.")))
        {
            lock (_lock) _activeMemoryPages.Remove(key);
            lifetime.Dispose(); _memoryPageSlots.Release();
        }
        return true;

        void Reply(MemorySearchPageResponse? found, MemoryHistoryPageResponse? history, string? error)
        {
            try
            {
                if (error?.Length > 2048) error = error[..2048];
                var reply = search ? ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.RememberSearchResponse, local,
                    new RememberSearchResponseBody { Page = found, Error = error }, envelope.SourceDeviceId, envelope.Id)
                    : ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.RememberGetResponse, local,
                        new RememberGetResponseBody { Page = history, Found = history != null, Error = error }, envelope.SourceDeviceId, envelope.Id);
                if (error == null && reply.Body.GetRawText().Length > MaximumMemoryReplyCharacters)
                { Reply(null, null, "Encoded page exceeds the response limit. Reduce the page or content window."); return; }
                EmitOutbound(reply);
            }
            catch (Exception ex) { AutomatonDebug.LogWarning($"Memory page response transport failed: {ex.Message}"); }
        }
    }

    private bool CancelMemoryPage(ConnectionEnvelope envelope, string requestId)
    {
        if (envelope.TargetDeviceId != LocalDeviceId) return false;
        lock (_lock)
        {
            if (!_activeMemoryPages.TryGetValue((envelope.SourceDeviceId, requestId), out var lifetime)) return false;
            lifetime.Cancel(); return true;
        }
    }

}
