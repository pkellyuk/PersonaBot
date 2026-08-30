using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Terminal.Gui;

namespace Automaton.Cli.Pages;

/// <summary>
/// Inbox page (Phase 3): lists the alerts raised by calendar watches and
/// background checks (<see cref="InboxService"/>) with mark-read and archive
/// actions on the selected row. The tree's unread badge picks the count up on
/// its next refresh tick.
/// </summary>
internal sealed class InboxPage : ListPageBase
{
    private InboxService? _service;

    public InboxPage()
        : base("inbox", "Inbox")
    {
    }

    public InboxService? Service
    {
        get => _service;
        set
        {
            _service = value;
            Refresh();
        }
    }

    protected override async Task<List<PageListItem>> BuildItemsAsync()
    {
        var service = _service;
        if (service == null)
        {
            return [new PageListItem("Inbox service not attached yet.")];
        }

        var items = await service.ListAsync();
        if (items.Count == 0)
        {
            return [new PageListItem("No inbox alerts.")];
        }

        var rows = new List<PageListItem>(items.Count);
        foreach (var item in items)
        {
            var marker = item.Status switch
            {
                InboxItemStatus.Unread => "U",
                InboxItemStatus.Archived => "A",
                _ => " ",
            };
            var title = !string.IsNullOrWhiteSpace(item.Title) ? item.Title! : Truncate(item.Message?.ReplaceLineEndings(" "), 60);
            rows.Add(new PageListItem($"[{marker}] {RelativeTime(item.CreatedAt),-9} {Truncate(title, 100)}", item));
        }

        return rows;
    }

    protected override string BuildFooter()
    {
        var item = SelectedItem?.Tag as InboxItem;
        var hint = "↑/↓ select   m mark read   a archive   r refresh   Esc back";
        if (item == null)
        {
            return hint;
        }

        var summary = Truncate(item.Message?.ReplaceLineEndings(" "), 60);
        return $"{hint}   — {item.Status}: {summary}";
    }

    protected override void HandleActionKey(View.KeyEventEventArgs args)
    {
        var key = args.KeyEvent.Key;
        if (key == (Key)'m' || key == Key.M)
        {
            args.Handled = true;
            _ = MarkReadAsync();
        }
        else if (key == (Key)'a' || key == Key.A)
        {
            args.Handled = true;
            _ = ArchiveAsync();
        }
    }

    private async Task MarkReadAsync()
    {
        var item = SelectedItem?.Tag as InboxItem;
        var service = _service;
        if (item == null || service == null)
        {
            SetFooter("Select an alert first.");
            return;
        }

        if (item.Status != InboxItemStatus.Unread)
        {
            SetFooter($"'{Truncate(item.Title ?? item.Message, 40)}' is already {item.Status.ToString().ToLowerInvariant()}.");
            return;
        }

        try
        {
            await service.MarkReadAsync(item.Id);
            SetFooter($"Marked read: {Truncate(item.Title ?? item.Message, 40)}");
        }
        catch (Exception ex)
        {
            SetFooter($"Mark read failed: {ex.Message}");
        }

        Refresh();
    }

    private async Task ArchiveAsync()
    {
        var item = SelectedItem?.Tag as InboxItem;
        var service = _service;
        if (item == null || service == null)
        {
            SetFooter("Select an alert first.");
            return;
        }

        try
        {
            await service.ArchiveAsync(item.Id);
            SetFooter($"Archived: {Truncate(item.Title ?? item.Message, 40)}");
        }
        catch (Exception ex)
        {
            SetFooter($"Archive failed: {ex.Message}");
        }

        Refresh();
    }

    private static string RelativeTime(DateTime utc)
    {
        var diff = DateTime.UtcNow - utc;
        if (diff.TotalMinutes < 1)
        {
            return "now";
        }

        if (diff.TotalHours < 1)
        {
            return $"{(int)diff.TotalMinutes}m";
        }

        if (diff.TotalDays < 1)
        {
            return $"{(int)diff.TotalHours}h";
        }

        if (diff.TotalDays < 7)
        {
            return $"{(int)diff.TotalDays}d";
        }

        return utc.ToString("MMM d");
    }
}
