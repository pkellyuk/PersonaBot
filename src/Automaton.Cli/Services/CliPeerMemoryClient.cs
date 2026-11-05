using System.Text;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace Automaton.Cli.Services;

internal sealed record CliPeerTarget(string DeviceId, string Name);

/// <summary>Negotiates the read-only paging extension. An unsupported peer never falls back to local or full-history reads.</summary>
internal sealed class CliPeerMemoryClient(RemoteSessionService sessions, TimeSpan? timeout = null)
{
    private readonly TimeSpan _timeout = timeout ?? TimeSpan.FromSeconds(30);

    internal CliPeerTarget Resolve(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 4096) throw new ArgumentException("Supply a peer device id or unique name.");
        var known = ResolveKnown(sessions.GetOtherDevices(), value);
        var id = known?.DeviceId ?? (value.Equals("self", StringComparison.OrdinalIgnoreCase) ? sessions.LocalDeviceId : sessions.ResolveDeviceId(value));
        if (string.IsNullOrWhiteSpace(id) || id == sessions.LocalDeviceId) throw new ArgumentException("Select another device for peer history/search.");
        return known ?? new(id, id);
    }

    internal static CliPeerTarget? ResolveKnown(IReadOnlyList<ConnectedDeviceInfo> devices, string value)
    {
        var exact = devices.FirstOrDefault(item => item.DeviceId == value);
        if (exact != null) return new(exact.DeviceId, exact.DeviceName);
        var named = devices.Where(item => string.Equals(item.DeviceName, value, StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
        if (named.Count > 1) throw new ArgumentException("The peer name is ambiguous. Select its exact device id.");
        return named.Count == 1 ? new(named[0].DeviceId, named[0].DeviceName) : null;
    }

    private string Canonical(CliPeerTarget peer)
    {
        var id = Resolve(peer.DeviceId).DeviceId;
        if (id != peer.DeviceId) throw new InvalidOperationException("The peer selection changed. Select its canonical device id again.");
        return id;
    }

    private async Task Probe(string peer, CancellationToken token)
    {
        // Old hosts ignore Page and run this harmless, single-result keyword
        // probe. Never request their unbounded transcript or a command kind.
        var query = "__memory_page_capability_" + Guid.NewGuid().ToString("N");
        var request = new MemorySearchPageRequest { Probe = true, Limit = 1 };
        var response = await sessions.SearchRemoteMemoryAsync(peer, new RememberSearchBody
        { Query = query, MaxResults = 1, Source = "chats", Global = true, Page = request }, _timeout, token).ConfigureAwait(false);
        if (response.Error != null) throw new IOException($"Peer paging unavailable: {response.Error}");
        if (response.Page is not { SupportsSearch: true, SupportsHistory: true } page || page.Request != request || page.Query != query)
            throw new NotSupportedException("This peer does not advertise bounded search/history version 1. Update its host; no full transcript or local fallback was requested.");
        if (page.Hits == null || page.Hits.Count != 0 || page.Chats == null || page.Chats.Count != 0)
            throw new InvalidDataException("The peer returned chat data instead of a paging capability response.");
    }

    internal async Task<CliSearchPage> SearchAsync(CliPeerTarget peer, CliSearchRequest input, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(input.Query) || input.Query.Length > 1000 || input.Offset is < 0 or > 1_000_000 ||
            input.Archive is not ("active" or "archived" or "all") || input.Origin is not ("all" or "raw" or "compressed")) throw new ArgumentException("Invalid peer search request.");
        var id = Canonical(peer);
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(token); bound.CancelAfter(_timeout);
        try
        {
            await Probe(id, bound.Token).ConfigureAwait(false);
            var request = new MemorySearchPageRequest { Offset = input.Offset, Limit = 20, Archive = input.Archive, Origin = input.Origin, Project = input.ProjectId };
            var response = await sessions.SearchRemoteMemoryAsync(id, new RememberSearchBody
            { Query = input.Query, MaxResults = 1, Source = "chats", Global = true, Page = request }, _timeout, bound.Token).ConfigureAwait(false);
            if (response.Error != null) throw new IOException($"Peer search failed: {response.Error}");
            var page = response.Page ?? throw new NotSupportedException("The peer did not return a bounded search page.");
            if (page.Request != request || page.Query != input.Query || page.Freshness != "current" || page.Hits == null ||
                page.Hits.Count > 20 || page.HasMore && page.Hits.Count != 20 || page.Chats == null || page.Chats.Count > 20)
                throw new InvalidDataException("The peer returned a different or unbounded search page.");
            var hits = new List<ConversationMessageHit>();
            var identities = new HashSet<(string, string?, int, string)>();
            foreach (var hit in page.Hits)
            {
                var snippet = hit?.MarkedSnippet ?? hit?.Snippet;
                if (hit == null || string.IsNullOrWhiteSpace(hit.StateId) || hit.StateId.Length > 4096 || hit.MessageId?.Length > 4096 ||
                    string.IsNullOrWhiteSpace(hit.ConversationId) || hit.ConversationId.Length > 4096 || hit.Role == null || hit.Role.Length > 64 ||
                    hit.ProjectId?.Length > 4096 || hit.Timestamp?.Length > 128 ||
                    hit.Source != "chat" || hit.Origin is not ("raw" or "compressed") || input.Origin != "all" && hit.Origin != input.Origin ||
                    snippet == null || snippet.EnumerateRunes().Count() > 1600 || !double.IsFinite(hit.Rank) ||
                    !identities.Add((hit.StateId, hit.MessageId, hit.MessageIndex, hit.Origin)) || !page.Chats.TryGetValue(hit.StateId, out var label) ||
                    label?.Name == null || label.Name.EnumerateRunes().Count() > 160 || input.Archive == "active" && label.Archived || input.Archive == "archived" && !label.Archived)
                    throw new InvalidDataException("The peer search page contains invalid identities, filters or content bounds.");
                hits.Add(new() { StateId = hit.StateId, ConversationId = hit.ConversationId, MessageId = hit.MessageId,
                    MessageIndex = hit.MessageIndex, Role = hit.Role, Origin = hit.Origin, MarkedSnippet = snippet,
                    ProjectId = hit.ProjectId, Rank = hit.Rank, Timestamp = hit.Timestamp ?? string.Empty, Importance = hit.Importance });
            }
            bound.Token.ThrowIfCancellationRequested();
            if (page.Chats.Any(item => item.Key.Length > 4096 || !hits.Any(hit => hit.StateId == item.Key) ||
                item.Value?.Name == null || item.Value.Name.EnumerateRunes().Count() > 160))
                throw new InvalidDataException("The peer returned unrelated or invalid chat labels.");
            return new(id, "peer-owned", "current", input.Offset, 20, page.HasMore, hits,
                page.Chats.ToDictionary(item => item.Key, item => new CliSearchChatLabel(item.Value.Name, item.Value.Archived), StringComparer.Ordinal));
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && bound.IsCancellationRequested)
        { throw new TimeoutException("The selected peer did not return its bounded page in time. Refresh to retry."); }
    }

    internal async Task<CliHistoryPage> HistoryAsync(CliPeerTarget peer, CliHistoryRequest input, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(input.Target) || input.Target.Length > 4096 || input.Offset is < 0 or > 1_000_000 || input.ContentOffset < 0 || input.MessageId?.Length > 4096)
            throw new ArgumentException("Invalid peer history request. Use an exact state id.");
        var id = Canonical(peer);
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(token); bound.CancelAfter(_timeout);
        try
        {
            await Probe(id, bound.Token).ConfigureAwait(false);
            var request = new MemoryHistoryPageRequest { StateId = input.Target, Chapters = input.Chapters, MessageId = input.MessageId,
                Offset = input.Offset, Limit = 20, ContentOffset = input.ContentOffset, MaxChars = 4000 };
            var response = await sessions.GetRemoteConversationAsync(id, new RememberGetBody
            { ConversationId = "__bounded_history__", MaxMessages = 1, Transcript = false, Page = request }, _timeout, bound.Token).ConfigureAwait(false);
            if (response.Error != null) throw new IOException($"Peer history failed: {response.Error}");
            var page = response.Page?.Data;
            if (!response.Found || response.Page?.Request != request || page == null || page.StateId != input.Target || page.Revision < 0 ||
                page.Offset != input.Offset || page.Limit != 20 || page.Messages == null || page.Messages.Count > 20 || page.HasMore && page.Messages.Count != 20 ||
                page.Store is not ("full" or "projection" or "json" or "chapters") || input.Chapters != (page.Store == "chapters"))
                throw new InvalidDataException("The peer returned a different or unbounded history page.");
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var messages = new List<CliHistoryMessage>();
            foreach (var item in page.Messages)
            {
                if (item == null || string.IsNullOrWhiteSpace(item.MessageId) || item.MessageId.Length > 4096 || !ids.Add(item.MessageId) ||
                    item.Position < 0 || input.MessageId != null && item.MessageId != input.MessageId || item.Role == null || item.Role.Length > 64 ||
                    item.Content == null || item.Content.EnumerateRunes().Count() > 4000 || item.ContentOffset != input.ContentOffset || item.ContentLength < 0 ||
                    item.Content.EnumerateRunes().Count() > Math.Max(0, item.ContentLength - input.ContentOffset) ||
                    item.HasMoreContent != ((long)input.ContentOffset + item.Content.EnumerateRunes().Count() < item.ContentLength))
                    throw new InvalidDataException("The peer history page contains invalid message identities or content bounds.");
                messages.Add(new(item.MessageId, item.Position, item.Role, item.Content, item.ContentOffset, item.ContentLength,
                    item.HasMoreContent, item.HasParts, item.HasAttachments));
            }
            bound.Token.ThrowIfCancellationRequested();
            return new(id, input.Target, page.Revision, page.Store, input.Offset, 20, page.HasMore, messages);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && bound.IsCancellationRequested)
        { throw new TimeoutException("The selected peer did not return its bounded page in time. Refresh to retry."); }
    }
}
