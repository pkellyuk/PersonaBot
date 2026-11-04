using Automaton.Cli.Services;
using Automaton.Core.Services;
using Automaton.Core.Services.Search;
using Terminal.Gui;

namespace Automaton.Cli.Pages;

internal sealed record CliSearchSelection(CliSearchRequest Request, CliSearchPage Page, ConversationMessageHit? Hit);
internal sealed record CliHistorySelection(CliHistoryRequest Request, CliHistoryPage Page, CliHistoryMessage? Message);

internal sealed class SearchPage() : WorkspaceListPage("search", "Search chats")
{
    private readonly SemaphoreSlim _reader = new(1, 1);
    private CancellationTokenSource _changed = new();
    private CliSearchRequest? _request;
    private CliPeerTarget? _peer;
    internal Action<CliHistoryRequest>? HistoryRequested { get; set; }
    internal Func<string, Task>? OpenRequested { get; set; }
    internal Func<CliHistoryRequest, Task>? PeerResumeRequested { get; set; }
    internal Func<string, CliPeerTarget>? ResolvePeer { get; set; }
    internal Func<CliSearchRequest, CancellationToken, Task<CliSearchPage>> ReadPage { get; set; } = ReadLocalAsync;
    internal static Task<CliSearchPage> ReadLocalAsync(CliSearchRequest request, CancellationToken token)
        => request.Peer != null ? throw new InvalidOperationException("Peer search is not initialized.")
            : new CliSearchService().SearchInteractiveAsync(request.Query, request.Offset, 20, request.ProjectId,
                request.Archive, request.Origin, SearchIndexer.Current, token);

    internal void SetQuery(string query)
    {
        if (string.IsNullOrWhiteSpace(query) || query.Length > 1000) throw new ArgumentException("Supply a search query of 1–1000 characters.");
        Update(new(query, _request?.ProjectId, _request?.Archive ?? "active", _request?.Origin ?? "all", 0, default, _peer));
    }

    internal void SetTarget(CliPeerTarget? peer, string? query = null)
    {
        var changed = _peer?.DeviceId != peer?.DeviceId;
        _peer = peer;
        query ??= _request?.Query;
        if (query == null) { RefreshWhenActive(); return; }
        if (string.IsNullOrWhiteSpace(query) || query.Length > 1000) throw new ArgumentException("Supply a search query of 1–1000 characters.");
        Update(new(query, changed ? null : _request?.ProjectId, _request?.Archive ?? "active", _request?.Origin ?? "all", 0, default, peer));
    }

    private void Update(CliSearchRequest request)
    {
        _changed.Cancel(); _changed.Dispose(); _changed = new();
        _request = request with { Changed = _changed.Token };
        RefreshWhenActive();
    }

    protected override async Task<List<PageListItem>> BuildItemsAsync(CancellationToken refreshToken)
    {
        var request = _request;
        if (request == null) return [new($"{(_peer == null ? "Local saved chats" : "Peer " + Clean(_peer.Name, 100))} and chapters. Choose Actions > Search query or Choose peer.")];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(refreshToken, request.Changed, timeout.Token);
        var token = lifetime.Token;
        var acquired = false;
        try
        {
            await _reader.WaitAsync(token).ConfigureAwait(false);
            acquired = true;
            var page = await ReadPage(request, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (page.Owner != (request.Peer?.DeviceId ?? "local")) throw new InvalidDataException("The search page belongs to a different owner.");
            return page.Hits.Count == 0 ? [new("(no matching messages on the selected owner)", new CliSearchSelection(request, page, null))]
                : page.Hits.Select(hit =>
                {
                    var label = page.Chats?.GetValueOrDefault(hit.StateId);
                    return new PageListItem(
                        $"{(label?.Archived == true ? "[archived] " : "")}{Clean(label?.Name ?? hit.StateId, 80)} | {hit.Origin}/{Clean(hit.Role, 20)} | {Clean(hit.MarkedSnippet.Replace("\u0001", "[").Replace("\u0002", "]"), 220)}",
                        new CliSearchSelection(request, page, hit), $"{page.Owner}\0{hit.StateId}\0{hit.MessageId}\0{hit.Origin}\0{hit.MessageIndex}");
                }).ToList();
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !refreshToken.IsCancellationRequested && !request.Changed.IsCancellationRequested)
        { throw new InvalidOperationException("Search timed out. Choose Refresh to retry; completed index progress is retained."); }
        finally { if (acquired) _reader.Release(); }
    }

    protected override string BuildFooter()
    {
        var request = _request;
        var page = (SelectedItem?.Tag as CliSearchSelection)?.Page;
        return $"{(_peer == null ? "LOCAL" : "PEER " + Clean(_peer.Name, 60))} [{Clean(request?.Query, 40)}] {request?.Archive ?? "active"}/{request?.Origin ?? "all"} project:{request?.ProjectId ?? "all"} offset:{request?.Offset ?? 0} more:{page?.HasMore ?? false} | q query d peer l local f project u archive i origin n/p page Enter history o resume r refresh";
    }

    protected override void HandleActionKey(View.KeyEventEventArgs args)
    {
        var key = args.KeyEvent.Key;
        if (key is not ((Key)'q' or Key.Q or (Key)'d' or Key.D or (Key)'l' or Key.L or (Key)'f' or Key.F or (Key)'u' or Key.U or (Key)'i' or Key.I or (Key)'n' or Key.N or (Key)'p' or Key.P or Key.Enter or (Key)'v' or Key.V or (Key)'o' or Key.O)) return;
        args.Handled = true;
        var selected = SelectedItem?.Tag as CliSearchSelection;
        RunAction(async token =>
        {
            if (key is (Key)'l' or Key.L) { SetTarget(null); return; }
            if (key is (Key)'d' or Key.D)
            {
                var value = await PromptOnUiAsync("Peer device id/name:", token);
                if (string.IsNullOrWhiteSpace(value)) return;
                SetTarget((ResolvePeer ?? throw new InvalidOperationException("Peer discovery is initializing."))(value)); return;
            }
            if (key is (Key)'q' or Key.Q)
            {
                var query = await PromptOnUiAsync(_peer == null ? "Search local chats:" : "Search peer chats:", token);
                if (!string.IsNullOrWhiteSpace(query)) SetQuery(query);
                return;
            }
            var request = _request ?? throw new InvalidOperationException("Choose Actions > Search query first.");
            if (key is (Key)'f' or Key.F)
            {
                var project = await PromptOnUiAsync("Project id/name, * for all:", token);
                if (string.IsNullOrWhiteSpace(project)) return;
                Update(request with { ProjectId = project == "*" ? null : request.Peer == null ? Workspace.ResolveProject(project).Id : project, Offset = 0 }); return;
            }
            if (key is (Key)'u' or Key.U) { Update(request with { Archive = request.Archive switch { "active" => "all", "all" => "archived", _ => "active" }, Offset = 0 }); return; }
            if (key is (Key)'i' or Key.I) { Update(request with { Origin = request.Origin switch { "all" => "raw", "raw" => "compressed", _ => "all" }, Offset = 0 }); return; }
            if (selected == null || !ReferenceEquals(selected.Request, request)) throw new InvalidOperationException("Results are refreshing. Wait for the current query.");
            if (key is (Key)'n' or Key.N) { if (selected.Page.HasMore) Update(request with { Offset = checked(request.Offset + 20) }); return; }
            if (key is (Key)'p' or Key.P) { if (request.Offset > 0) Update(request with { Offset = Math.Max(0, request.Offset - 20) }); return; }
            var hit = selected.Hit ?? throw new InvalidOperationException("Select a matching message first.");
            if (key is (Key)'o' or Key.O)
            {
                if (request.Peer != null)
                {
                    token.ThrowIfCancellationRequested();
                    await (PeerResumeRequested ?? throw new InvalidOperationException("Peer activation is initializing."))(new(hit.StateId, Peer: request.Peer,
                        DisplayName: Clean(selected.Page.Chats?.GetValueOrDefault(hit.StateId)?.Name, 160))); return;
                }
                if (OpenRequested == null) throw new InvalidOperationException("Chat activation is initializing.");
                token.ThrowIfCancellationRequested(); await OpenRequested(hit.StateId); return;
            }
            if (string.IsNullOrWhiteSpace(hit.MessageId)) throw new InvalidOperationException("This older index has no exact message id. Resume its chat, or rebuild the index; no guessed jump was made.");
            token.ThrowIfCancellationRequested();
            HistoryRequested?.Invoke(new(hit.StateId, hit.Origin == SearchOrigins.Compressed, hit.MessageId, Peer: request.Peer,
                DisplayName: Clean(selected.Page.Chats?.GetValueOrDefault(hit.StateId)?.Name, 160)));
        });
    }

    internal static string Clean(string? value, int max) => Truncate(string.Concat((value ?? "").Select(c => char.IsControl(c) ? ' ' : c)), max);
}

internal sealed class HistoryPage() : WorkspaceListPage("history", "Saved history")
{
    private CliHistoryRequest? _request;
    private bool _readOnly;
    internal void SetReadOnly(bool readOnly) => _readOnly = readOnly;
    protected override IReadOnlyList<PageAction> GetActions() => _readOnly
        ? base.GetActions().Where(action => action.Key != (Key)'o').ToArray() : base.GetActions();
    internal Func<string, Task>? OpenRequested { get; set; }
    internal Func<CliHistoryRequest, Task>? PeerResumeRequested { get; set; }
    internal Func<CliHistoryRequest, CancellationToken, Task<CliHistoryPage>> ReadPage { get; set; } = ReadLocalAsync;
    internal static Task<CliHistoryPage> ReadLocalAsync(CliHistoryRequest request, CancellationToken token)
        => request.Peer != null ? throw new InvalidOperationException("Peer history is not initialized.")
            : Task.FromResult(new CliHistoryService().Read(request.Target, request.Chapters, request.Offset, 20,
                request.MessageId, request.ContentOffset, 4000, token));

    internal void SetRequest(CliHistoryRequest request) { _request = request; RefreshWhenActive(); }

    protected override async Task<List<PageListItem>> BuildItemsAsync(CancellationToken refreshToken)
    {
        var request = _request;
        if (request == null) return [new("Open /history in a saved local chat, or select a search result.")];
        var token = refreshToken;
        var page = await ReadPage(request, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (page.Owner != (request.Peer?.DeviceId ?? "local")) throw new InvalidDataException("The history page belongs to a different owner.");
        return page.Messages.Count == 0 ? [new("(no saved messages in this page)", new CliHistorySelection(request, page, null))]
            : page.Messages.Select(message => new PageListItem(
                $"[{message.Position}] {SearchPage.Clean(message.Role, 20)} | {SearchPage.Clean(message.Content, 240)}{(message.HasMoreContent ? " [more content: ]]" : "")}",
                new CliHistorySelection(request, page, message), $"{page.Owner}\0{page.StateId}\0{message.MessageId}")).ToList();
    }

    protected override string BuildFooter()
    {
        var selected = SelectedItem?.Tag as CliHistorySelection;
        return $"{(_readOnly ? "READ ONLY " : "")}{(_request?.Peer == null ? "LOCAL" : "PEER " + SearchPage.Clean(_request.Peer.Name, 60))} {selected?.Page.Store ?? (_request?.Chapters == true ? "chapters" : "messages")} offset:{_request?.Offset ?? 0} content:{_request?.ContentOffset ?? 0} more:{selected?.Page.HasMore ?? false} | Actions browses saved messages.";
    }

    protected override void HandleActionKey(View.KeyEventEventArgs args)
    {
        var key = args.KeyEvent.Key;
        if (key is not (Key.Enter or (Key)'v' or Key.V or (Key)']' or (Key)'[' or (Key)'n' or Key.N or (Key)'p' or Key.P or (Key)'c' or Key.C or (Key)'f' or Key.F or (Key)'o' or Key.O)) return;
        args.Handled = true;
        var selected = SelectedItem?.Tag as CliHistorySelection;
        RunAction(async token =>
        {
            var request = _request ?? throw new InvalidOperationException("Select a saved local chat or search result first.");
            if (key is (Key)'c' or Key.C) { SetRequest(new(request.Target, !request.Chapters, Peer: request.Peer, DisplayName: request.DisplayName)); return; }
            if (key is (Key)'f' or Key.F) { SetRequest(new(request.Target, request.Chapters, Peer: request.Peer, DisplayName: request.DisplayName)); return; }
            if (selected == null || !ReferenceEquals(selected.Request, request)) throw new InvalidOperationException("History is refreshing. Wait for the current page.");
            if (key is (Key)'o' or Key.O)
            {
                if (_readOnly) throw new InvalidOperationException("Worker history is read-only. Return to its parent to continue work.");
                if (request.Peer != null)
                {
                    token.ThrowIfCancellationRequested();
                    await (PeerResumeRequested ?? throw new InvalidOperationException("Peer activation is initializing."))(request with { Target = selected.Page.StateId }); return;
                }
                if (OpenRequested == null) throw new InvalidOperationException("Chat activation is initializing.");
                token.ThrowIfCancellationRequested(); await OpenRequested(selected.Page.StateId); return;
            }
            if (key is (Key)'n' or Key.N) { if (selected.Page.HasMore) SetRequest(request with { Offset = checked(request.Offset + 20) }); return; }
            if (key is (Key)'p' or Key.P) { if (request.Offset > 0) SetRequest(request with { Offset = Math.Max(0, request.Offset - 20) }); return; }
            var message = selected.Message ?? throw new InvalidOperationException("Select a message first.");
            if (key == (Key)']')
            {
                if (message.HasMoreContent) SetRequest(request with { MessageId = message.MessageId, Offset = 0, ContentOffset = checked(request.ContentOffset + 4000) });
                return;
            }
            if (key == (Key)'[')
            {
                if (request.ContentOffset > 0) SetRequest(request with { MessageId = message.MessageId, Offset = 0, ContentOffset = Math.Max(0, request.ContentOffset - 4000) });
                return;
            }
            var detail = $"State: {selected.Page.StateId}\nRevision: {selected.Page.Revision}\nStore: {selected.Page.Store}\nMessage: {message.MessageId}\nPosition: {message.Position}\nRole: {message.Role}\nContent offset: {message.ContentOffset} / {message.ContentLength}; more: {message.HasMoreContent}\nStructured parts: {message.HasParts}; attachments: {message.HasAttachments}\n\n{message.Content}";
            ShowDetailsOnUi(request.Peer == null ? "Local saved message" : "Peer saved message — " + SearchPage.Clean(request.Peer.Name, 100), string.Concat(detail.Select(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t') ? ' ' : c)), token);
        });
    }
}
