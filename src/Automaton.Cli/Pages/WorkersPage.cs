using Automaton.Cli.Services;
using Terminal.Gui;

namespace Automaton.Cli.Pages;

internal sealed record CliWorkerPageScope(CliWorkerOwner Owner, string Name);

/// <summary>Visible controls for the loaded local parent's jobs and durable reports.</summary>
internal sealed partial class WorkersPage() : WorkspaceListPage("workers", "Workers")
{
    private sealed record Row(CliWorkerOwner Owner, string Id, CliWorkerSnapshot? Worker, CliWorkerReportReceipt? Receipt);
    private Func<CliWorkerPageScope?>? _scope;
    private CliWorkers? _workers;
    private CliWorkerReports? _reports;
    private Action<string>? _history;
    private Action? _wake;
    private Timer? _refresh;
    private bool _showAcknowledged;
    private CliWorkerOwner? _menuOwner;
    private bool _showArchive, _hasMoreArchived, _menuArchive;
    private int _archiveOffset, _menuOffset;
    private CliWorkerOwner? _archiveOwner;
    private readonly object _receiptViewSync = new();
    private long _receiptViewRevision;

    internal void Configure(Func<CliWorkerPageScope?> scope, CliWorkers workers, CliWorkerReports reports, Action<string> history, Action wake)
    {
        _scope = scope; _workers = workers; _reports = reports; _history = history; _wake = wake;
        _refresh?.Dispose(); _refresh = new Timer(_ => PollWhenActive(), null, 1000, 1000);
        RefreshWhenActive();
    }
    public override void SignalInputLoopEnd() { _refresh?.Dispose(); _refresh = null; base.SignalInputLoopEnd(); }

    protected override Task<List<PageListItem>> BuildItemsAsync(CancellationToken refreshToken)
    {
        bool retained; int retainedOffset; lock (_receiptViewSync) { retained = _allParents; retainedOffset = _retainedOffset; }
        if (retained) return Task.FromResult(BuildRetainedItems(retainedOffset));
        var scope = _scope?.Invoke();
        if (scope == null || _workers == null || _reports == null)
            return Task.FromResult<List<PageListItem>>([new("Open a local parent chat to view its workers.")]);
        bool archive; int offset; long revision;
        lock (_receiptViewSync) { archive = _showArchive; offset = _archiveOwner?.Matches(scope.Owner) == true ? _archiveOffset : 0; revision = _receiptViewRevision; }
        if (archive)
        {
            var page = _reports.ArchivedForOwner(scope.Owner, offset);
            var current = _scope?.Invoke()?.Owner;
            lock (_receiptViewSync)
                if (revision == _receiptViewRevision && current?.Matches(scope.Owner) == true)
                { _archiveOwner = scope.Owner; _archiveOffset = offset; _hasMoreArchived = page.HasMore; }
            return Task.FromResult(page.Items.Count == 0 ? new List<PageListItem> { new("No archived receipts on this page. Actions returns to live workers.") }
                : page.Items.Select(receipt => new PageListItem($"· Saved worker {receipt.Id[..8]} · archived: {receipt.Status}",
                    new Row(scope.Owner, receipt.Id, null, receipt), $"{scope.Owner.StateId}\0{scope.Owner.ProjectId}\0{receipt.Id}")).ToList());
        }
        var jobs = _workers.ForOwner(scope.Owner).ToDictionary(worker => worker.Id);
        var receipts = _reports.ForOwner(scope.Owner).ToDictionary(receipt => receipt.Id);
        var ids = jobs.Keys.Concat(receipts.Values.Where(receipt => _showAcknowledged ||
            receipt.Status is not (CliWorkerReportStatus.Completed or CliWorkerReportStatus.Reviewed)).Select(receipt => receipt.Id)).Distinct().ToArray();
        var items = new List<PageListItem>();
        if (_workers.PersistenceNotice is { } persistenceNotice) items.Add(new("! " + SearchPage.Clean(persistenceNotice, 256)));
        foreach (var id in ids)
        {
            jobs.TryGetValue(id, out var worker); receipts.TryGetValue(id, out var receipt);
            receipt ??= _reports.FindReceipt(scope.Owner, id);
            var icon = worker?.Status switch { CliWorkerStatus.Running or CliWorkerStatus.Starting => "▶", CliWorkerStatus.Succeeded => "✓", CliWorkerStatus.Stopped => "■", CliWorkerStatus.Failed => "!", _ => "·" };
            var title = SearchPage.Clean(worker?.Title ?? "Saved worker " + id[..Math.Min(8, id.Length)], 128);
            var status = worker?.Activity ?? "Saved";
            if (worker?.Recovered == true) status = "Restored · " + status;
            var delivery = worker?.Reviewed == true ? "Reviewed without delivery" : receipt?.Archived == true ? "Archived " + receipt.Status : receipt?.Status.ToString() ?? (worker?.ReportError != null ? "Delivery failed" : worker?.IsRunning == true ? "Working" : "Not delivered");
            items.Add(new($"{icon} {title} [{SearchPage.Clean(status, 80)}] · report: {delivery}",
                new Row(scope.Owner, id, worker, receipt), $"{scope.Owner.StateId}\0{scope.Owner.ProjectId}\0{id}"));
        }
        return Task.FromResult(items.Count == 0 ? [new PageListItem("No workers or pending reports for this parent.")] : items);
    }
    protected override string BuildFooter()
    {
        var scope = _scope?.Invoke();
        lock (_receiptViewSync)
        {
            if (_allParents) return $"LOCAL RETAINED · all parents · page {_retainedOffset / CliWorkerReports.ReceiptPageSize + 1} · Actions";
            return scope == null ? "Workers belong to local parent chats. Back returns to chat."
                : _showArchive ? $"Archived receipts · page {(_archiveOwner?.Matches(scope.Owner) == true ? _archiveOffset : 0) / CliWorkerReports.ReceiptPageSize + 1} · Parent: {SearchPage.Clean(scope.Name, 80)}"
                : $"Parent: {SearchPage.Clean(scope.Name, 80)} · Actions manages this chat's workers.";
        }
    }
    protected override IReadOnlyList<PageAction> GetActions()
    {
        lock (_receiptViewSync)
        {
            _menuRetained = _allParents; _menuRetainedOffset = _retainedOffset;
            if (_allParents) return RetainedActions();
        }
        _menuOwner = _scope?.Invoke()?.Owner;
        bool hasMore;
        lock (_receiptViewSync)
        {
            _menuArchive = _showArchive; _menuOffset = _menuOwner != null && _archiveOwner?.Matches(_menuOwner) == true ? _archiveOffset : 0;
            hasMore = _menuOwner != null && _archiveOwner?.Matches(_menuOwner) == true && _hasMoreArchived;
        }
        var actions = new List<PageAction>();
        if (SelectedItem?.Tag is Row row)
        {
            actions.Add(new("Details", Key.Enter)); actions.Add(new("Saved history (read only)", (Key)'h'));
            if (row.Worker?.IsRunning == true) actions.Add(new("Stop worker", (Key)'s'));
            if (row.Worker?.ReportError != null || row.Receipt?.Status == CliWorkerReportStatus.Deferred) actions.Add(new("Retry report delivery", (Key)'r'));
            if (row.Receipt != null) actions.Add(new("Review report", (Key)'v'));
            if (row.Receipt?.Status == CliWorkerReportStatus.Interrupted) actions.Add(new("Acknowledge interrupted report", (Key)'a'));
        }
        if (_scope?.Invoke() != null)
        {
            if (_menuArchive)
            {
                if (hasMore) actions.Add(new("Next receipt page", (Key)'n'));
                if (_menuOffset > 0) actions.Add(new("Previous receipt page", (Key)'p'));
                actions.Add(new("Back to live workers", (Key)'b'));
            }
            else
            {
                actions.Add(new("Clear finished records", (Key)'c'));
                actions.Add(new("Archive acknowledged receipts", (Key)'m'));
                actions.Add(new("Archived receipts", (Key)'e'));
            }
        }
        if (!_menuArchive) actions.Add(new(_showAcknowledged ? "Hide acknowledged reports" : "Show acknowledged reports", (Key)'u'));
        actions.Add(new("Retained workers and reports (all parents)", (Key)'g'));
        return actions;
    }
    protected override void HandleActionKey(View.KeyEventEventArgs args)
    {
        var key = args.KeyEvent.Key;
        if (key is not (Key.Enter or (Key)'h' or (Key)'s' or (Key)'r' or (Key)'v' or (Key)'a' or (Key)'c' or (Key)'u' or (Key)'m' or (Key)'e' or (Key)'b' or (Key)'n' or (Key)'p')) return;
        args.Handled = true;
        bool archive; int offset; var owner = _scope?.Invoke()?.Owner;
        lock (_receiptViewSync) { archive = _showArchive; offset = owner != null && _archiveOwner?.Matches(owner) == true ? _archiveOffset : 0; }
        bool retained; int retainedOffset; lock (_receiptViewSync) { retained = _allParents; retainedOffset = _retainedOffset; }
        ExecuteAction(key, SelectedItem?.Tag as Row, owner, archive, offset, retained, retainedOffset);
    }
    protected override void HandleMenuAction(Key key, PageListItem? selection)
        => ExecuteAction(key, selection?.Tag as Row, _menuOwner, _menuArchive, _menuOffset, _menuRetained, _menuRetainedOffset);

    private void ExecuteAction(Key key, Row? selected, CliWorkerOwner? expectedOwner, bool archive, int offset, bool retained, int retainedOffset)
    {
        RunAction(async token =>
        {
            if (key == (Key)'g') { lock (_receiptViewSync) { _allParents = true; _retainedOffset = 0; } Refresh(); return; }
            if (retained) { await ExecuteRetainedAction(key, selected, retainedOffset, token); return; }
            lock (_receiptViewSync) if (_allParents) throw new InvalidOperationException("The worker view changed. Reopen Actions.");
            if (key == (Key)'u') { _showAcknowledged = !_showAcknowledged; Refresh(); return; }
            var scope = Current(selected?.Owner ?? expectedOwner);
            if (key is (Key)'m' or (Key)'e' or (Key)'b' or (Key)'n' or (Key)'p')
            {
                if (key == (Key)'m')
                {
                    var count = _reports!.ArchiveAcknowledged(scope.Owner, token);
                    SetFooter($"Archived {count} acknowledged receipts. Pending reports and saved chats were preserved.");
                }
                else lock (_receiptViewSync)
                {
                    var currentOffset = _archiveOwner?.Matches(scope.Owner) == true ? _archiveOffset : 0;
                    if (_showArchive != archive || currentOffset != offset) throw new InvalidOperationException("The receipt view changed. Reopen Actions.");
                    if (key == (Key)'e') { _showArchive = true; _archiveOffset = 0; }
                    else if (key == (Key)'b') { _showArchive = false; _archiveOffset = 0; }
                    else if (key == (Key)'n' && _archiveOwner?.Matches(scope.Owner) == true && _hasMoreArchived) _archiveOffset = checked(currentOffset + CliWorkerReports.ReceiptPageSize);
                    else if (key == (Key)'p') _archiveOffset = Math.Max(0, currentOffset - CliWorkerReports.ReceiptPageSize);
                    _archiveOwner = scope.Owner; _hasMoreArchived = false; _receiptViewRevision++;
                }
                Refresh(); return;
            }
            if (key == (Key)'c') { var count = _workers!.ClearFinished(scope.Owner); SetFooter($"Cleared {count} finished records. Saved chats and reports were preserved."); Refresh(); return; }
            var row = selected ?? throw new InvalidOperationException("Select a worker or report first.");
            var worker = _workers!.ForOwner(row.Owner).SingleOrDefault(worker => worker.Id == row.Id);
            var receipt = _reports!.FindReceipt(row.Owner, row.Id);
            if (worker == null && receipt == null) throw new InvalidOperationException("The selected record has changed. Refresh the page.");
            if (key == (Key)'h')
            {
                if (!Guid.TryParseExact(row.Id, "N", out _)) throw new InvalidDataException("The worker id is invalid.");
                token.ThrowIfCancellationRequested(); _history!("workers/" + row.Id); return;
            }
            if (key == (Key)'s')
            { SetFooter(_workers.Stop(row.Owner, row.Id) ? "Stopping worker; managed work is draining." : "The worker has already finished."); Refresh(); return; }
            if (key == (Key)'r')
            {
                if (receipt?.Status == CliWorkerReportStatus.Deferred) { _reports.ResumeDeferred(row.Owner, row.Id); _wake!(); }
                else await _workers.RetryReportAsync(row.Owner, row.Id, token);
                SetFooter("Delivery checked. The worker was not re-run."); Refresh(); return;
            }
            var details = Details(row, worker, receipt);
            if (key == (Key)'a')
            {
                if (receipt?.Status != CliWorkerReportStatus.Interrupted) throw new InvalidOperationException("This report is not interrupted.");
                if (!await ConfirmDetailsAndWaitAsync("Review interrupted worker report", details, "Acknowledge", token)) return;
                Current(row.Owner); token.ThrowIfCancellationRequested(); _reports.AcknowledgeInterrupted(row.Owner, row.Id);
                SetFooter("Report acknowledged. Saved chats were preserved; no work was replayed."); Refresh(); return;
            }
            ShowDetailsOnUi(key == (Key)'v' ? "Worker report" : "Worker details", details, token);
        });
    }
    private CliWorkerPageScope Current(CliWorkerOwner? expected)
    {
        var current = _scope?.Invoke() ?? throw new InvalidOperationException("Open the local parent again before managing its workers.");
        if (expected != null && !current.Owner.Matches(expected)) throw new InvalidOperationException("The selected worker belongs to a different parent. Refresh the page.");
        return current;
    }
    private string Details(Row row, CliWorkerSnapshot? worker, CliWorkerReportReceipt? receipt)
    {
        var report = _reports!.ReadForOwner(row.Owner, row.Id);
        var delivery = receipt?.Status.ToString() ?? (worker?.IsRunning == true ? "Working" : "Not delivered");
        var text = $"{worker?.Title ?? report?.Title ?? "Saved worker"}\nStatus: {worker?.Status.ToString() ?? report?.Status.ToString() ?? "Saved"} · report: {delivery}\n";
        if (worker != null) text += $"Activity: {worker.Activity}\nModel: {worker.Provider} / {worker.Model}\n";
        if (worker?.Recovered == true) text += "Restored from the CLI catalogue. No worker execution was replayed.\n";
        if (worker?.Reviewed == true) text += "Reviewed by the user without report delivery. No report will be replayed.\n";
        else if (report != null) text += $"Model: {report.Provider} / {report.Model}\n";
        if ((receipt?.Notice ?? worker?.ReportError) is { } notice) text += notice + "\n";
        text += "\nReport:\n" + (report?.Summary ?? worker?.Summary ?? (worker?.IsRunning == true
            ? "The worker is running. Its closing report will appear when it finishes."
            : "Read the saved worker/parent history for the acknowledged report."));
        if (worker != null) text += $"\n\nBrief:\n{worker.Brief}";
        text += $"\n\nParent: {row.Owner.StateId}\nProject: {row.Owner.ProjectId ?? "(none)"}\nFolder: {worker?.Directory ?? report?.Directory ?? "(see saved history)"}\nWorker: {row.Id}\nSaved chat: workers/{row.Id}";
        return string.Concat(text.Select(character => char.IsControl(character) && character is not ('\n' or '\r' or '\t') ? ' ' : character));
    }
}
