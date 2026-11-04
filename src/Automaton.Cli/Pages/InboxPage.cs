using System.Text.Json;
using Automaton.Cli.Services;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Terminal.Gui;

namespace Automaton.Cli.Pages;

internal sealed class InboxPage() : WorkspaceListPage("inbox", "Inbox")
{
    private InboxService? _service;
    private bool _all, _unread;
    public InboxService? Service { get => _service; set { _service = value; Refresh(); } }
    internal Func<CliInboxSource, CancellationToken, Task>? SourceRequested { get; set; }
    protected override async Task<List<PageListItem>> BuildItemsAsync(CancellationToken refreshToken)
    {
        if (_service == null) return [new("Inbox service not attached yet.")];
        var origins = new CliInboxOrigins();
        var items = await _service.ListAsync(_unread ? "unread" : null);
        var rows = items.Where(item => _all || item.Status != InboxItemStatus.Archived).Select(item =>
        {
            var origin = origins.Get(item.Id);
            var device = origin == null ? "origin unknown" : origin.Local ? "local" : "peer " + Truncate(origin.DeviceId, 32);
            return new PageListItem($"[{item.Status}] [{device}] {item.CreatedAt.ToLocalTime():MM-dd HH:mm} {Truncate(item.Title ?? item.Message.ReplaceLineEndings(" "), 80)}", item, item.Id);
        }).ToList();
        return rows.Count == 0 ? [new("No inbox alerts in this filter.")] : rows;
    }
    protected override string BuildFooter() => "Actions reads or archives alerts, opens source chats and filters the inbox.";
    protected override void HandleActionKey(View.KeyEventEventArgs args)
    {
        if (args.KeyEvent.IsCtrl || args.KeyEvent.IsAlt || (args.KeyEvent.Key & (Key.CtrlMask | Key.AltMask)) != 0) return;
        var key = args.KeyEvent.Key == Key.Enter ? 'v' : char.ToLowerInvariant((char)((uint)args.KeyEvent.Key & 0xffff));
        if (!"mavouf".Contains(key)) return;
        args.Handled = true; var selected = SelectedItem?.Tag as InboxItem;
        RunAction(async token =>
        {
            if (key == 'u') { _all = !_all; Refresh(); return; }
            if (key == 'f') { _unread = !_unread; Refresh(); return; }
            var service = _service ?? throw new InvalidOperationException("Inbox service not attached.");
            if (selected == null) throw new InvalidOperationException("Select an alert first.");
            var item = await service.GetAsync(selected.Id) ?? throw new InvalidOperationException("The alert no longer exists.");
            token.ThrowIfCancellationRequested();
            var origins = new CliInboxOrigins();
            if (key == 'v')
            {
                var origin = origins.Get(item.Id);
                var localTask = origin is { Local: true } && item.SourceTaskId != null ? await new CalendarService().GetTaskAsync(item.SourceTaskId) : null;
                ShowDetailsOnUi("Alert and source", JsonSerializer.Serialize(new { item, origin, localTask }, CliGoalCommand.Json), token); return;
            }
            if (key == 'o')
            {
                var source = await origins.Source(item);
                await (SourceRequested ?? throw new InvalidOperationException("Source navigation is still initializing."))(source, token); return;
            }
            if (key == 'm') await service.MarkReadAsync(item.Id);
            else await service.ArchiveAsync(item.Id);
            Refresh();
        });
    }
}
