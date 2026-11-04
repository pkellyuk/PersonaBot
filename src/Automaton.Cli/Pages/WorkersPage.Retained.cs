using Automaton.Cli.Services;
using Terminal.Gui;

namespace Automaton.Cli.Pages;

internal sealed partial class WorkersPage
{
    private bool _allParents, _menuRetained, _retainedHasMore;
    private int _retainedOffset, _menuRetainedOffset;

    // Sources are bounded to 256 jobs and
    // 256 retained payload receipts; only metadata for one page reaches the UI.
    private List<PageListItem> BuildRetainedItems(int requestedOffset)
    {
        if (_workers == null || _reports == null) return [new("Worker services are initializing.")];
        var jobs = _workers.AllSnapshots().ToDictionary(worker => worker.Id);
        var receipts = _reports.RetainedAcrossParents().ToDictionary(receipt => receipt.Id);
        var rows = new List<Row>();
        foreach (var id in jobs.Keys.Concat(receipts.Keys).Distinct())
        {
            jobs.TryGetValue(id, out var job); receipts.TryGetValue(id, out var receipt);
            if (job != null && receipt != null && !job.Owner.Matches(receipt.Owner)) throw new InvalidDataException("Saved worker/report ownership conflicts. Records were preserved for repair.");
            rows.Add(new(job?.Owner ?? receipt!.Owner, id, job, receipt));
        }
        var ordered = rows.OrderBy(row => row.Owner.StateId, StringComparer.OrdinalIgnoreCase).ThenBy(row => row.Owner.ProjectId, StringComparer.OrdinalIgnoreCase).ThenBy(row => row.Id, StringComparer.Ordinal).ToArray();
        var offset = requestedOffset >= ordered.Length ? ordered.Length == 0 ? 0 : (ordered.Length - 1) / CliWorkerReports.ReceiptPageSize * CliWorkerReports.ReceiptPageSize : requestedOffset;
        lock (_receiptViewSync)
            if (_allParents && _retainedOffset == requestedOffset) { _retainedOffset = offset; _retainedHasMore = ordered.Length > offset + CliWorkerReports.ReceiptPageSize; }
        var items = ordered.Skip(offset).Take(CliWorkerReports.ReceiptPageSize).Select(row => new PageListItem(
            $"{SearchPage.Clean(row.Worker?.Title ?? "Saved report", 80)} · {row.Receipt?.Status.ToString() ?? (row.Worker?.Reviewed == true ? "Reviewed" : row.Worker?.Activity ?? "Saved")} · {SearchPage.Clean(row.Owner.StateId, 100)}",
            row, $"{row.Owner.StateId}\0{row.Owner.ProjectId}\0{row.Id}")).ToList();
        if (_workers.PersistenceNotice is { } notice) items.Insert(0, new("! " + SearchPage.Clean(notice, 256)));
        if (items.Count == 0) items.Add(new("No retained local workers or report payloads. Archived receipts remain available in their parent view."));
        return items;
    }

    private IReadOnlyList<PageAction> RetainedActions()
    {
        var actions = new List<PageAction>();
        if (SelectedItem?.Tag is Row row)
        {
            actions.Add(new("Details", Key.Enter)); actions.Add(new("Saved history (read only)", (Key)'h'));
            if (row.Worker?.IsRunning == true) actions.Add(new("Stop local worker", (Key)'s'));
            if (row.Receipt?.Status is CliWorkerReportStatus.Queued or CliWorkerReportStatus.Interrupted or CliWorkerReportStatus.Deferred)
                actions.Add(new("Acknowledge retained report", (Key)'q'));
            if (row.Receipt == null && row.Worker is { Recovered: true, IsRunning: false, Reported: false, Reviewed: false, ReportRequired: true })
                actions.Add(new("Acknowledge recovered worker", (Key)'k'));
            if (row.Worker is { IsRunning: false } worker && (worker.Reported || worker.Reviewed || !worker.ReportRequired))
                actions.Add(new("Clear finished record", (Key)'d'));
        }
        if (_retainedHasMore) actions.Add(new("Next retained page", (Key)'n'));
        if (_retainedOffset > 0) actions.Add(new("Previous retained page", (Key)'p'));
        actions.Add(new("Back to current parent", (Key)'l'));
        return actions;
    }

    private void CheckRetainedView(int expectedOffset)
    {
        lock (_receiptViewSync)
            if (!_allParents || _retainedOffset != expectedOffset) throw new InvalidOperationException("The retained view changed. Reopen Actions.");
    }
    private async Task ExecuteRetainedAction(Key key, Row? selected, int offset, CancellationToken token)
    {
        CheckRetainedView(offset);
        if (key is (Key)'l' or (Key)'n' or (Key)'p')
        {
            lock (_receiptViewSync)
            {
                if (key == (Key)'l') _allParents = false;
                else if (key == (Key)'n' && _retainedHasMore) _retainedOffset += CliWorkerReports.ReceiptPageSize;
                else if (key == (Key)'p') _retainedOffset = Math.Max(0, _retainedOffset - CliWorkerReports.ReceiptPageSize);
            }
            Refresh(); return;
        }
        var row = selected ?? throw new InvalidOperationException("Select a retained worker/report first.");
        var worker = _workers!.ForOwner(row.Owner).SingleOrDefault(item => item.Id == row.Id);
        var receipt = _reports!.FindReceipt(row.Owner, row.Id);
        if (worker == null && receipt == null) throw new InvalidOperationException("This retained record changed. Refresh the page.");
        if (key == (Key)'h')
        {
            if (!Guid.TryParseExact(row.Id, "N", out _)) throw new InvalidDataException("Invalid saved worker id.");
            token.ThrowIfCancellationRequested(); _history!("workers/" + row.Id); return;
        }
        if (key == (Key)'s') { SetFooter(_workers.Stop(row.Owner, row.Id) ? "Stopping local worker; owned work is draining." : "Worker already finished."); Refresh(); return; }
        if (key == (Key)'d') { SetFooter(_workers.ClearFinished(row.Owner, row.Id) == 1 ? "Cleared this finished record. Saved chats/reports were preserved." : "Record is still active or needs review."); Refresh(); return; }
        var details = Details(row, worker, receipt);
        if (key is (Key)'q' or (Key)'k')
        {
            if (!await ConfirmDetailsAndWaitAsync("Review retained local work", details + "\n\nAcknowledging preserves saved chats and prevents further report delivery. It does not run or undo tools.", "Acknowledge", token)) return;
            token.ThrowIfCancellationRequested(); CheckRetainedView(offset);
            if (key == (Key)'q')
            {
                if (receipt == null) throw new InvalidOperationException("The report receipt changed. Refresh and review it again.");
                _reports.AcknowledgeRetained(row.Owner, row.Id, receipt.Status);
                if (worker is { Recovered: true, Reported: false, Reviewed: false }) _workers.AcknowledgeRecovered(row.Owner, row.Id);
            }
            else _workers.AcknowledgeRecovered(row.Owner, row.Id);
            SetFooter("Acknowledged without delivery or execution. Saved chats were preserved."); Refresh(); return;
        }
        ShowDetailsOnUi("Retained local worker/report", details, token);
    }
}
