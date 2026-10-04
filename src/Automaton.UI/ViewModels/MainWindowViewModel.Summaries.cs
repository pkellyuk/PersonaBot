using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using Automaton.AI.Director;
using Automaton.Core.Services;
using Automaton.UI.Models;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Automaton.UI.ViewModels;

public partial class MainWindowViewModel
{
    // ============================================================================
    // SUMMARIES - a conversation's compaction summaries, as a node beside the chat
    // ============================================================================

    private const string SummariesViewType = "Summaries";

    // Summaries ViewModel (one page, re-pointed at whichever conversation's node is opened)
    [ObservableProperty]
    private SummariesViewModel? _summariesViewModel;

    private DispatcherTimer? _summaryNodeRefreshTimer;

    /// <summary>
    /// Brings the Summaries nodes into line with what is stored: a node under every chat and
    /// under the Director that has been compacted at least once, labelled with its count.
    /// </summary>
    /// <remarks>
    /// A chat that has never been compacted gets no node - fifty empty "Summaries" rows would
    /// bury the ones that mean something. The node appearing is itself the signal that the
    /// model no longer holds the whole conversation.
    /// </remarks>
    private void RefreshSummaryNodes() => RefreshSummaryNodesAsync().FireAndForget();

    private async Task RefreshSummaryNodesAsync()
    {
        Dictionary<string, int> counts;
        try
        {
            counts = await Task.Run(() => ConfigDatabase.Instance.LoadConversationSummaryCounts()).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"[Summaries] RefreshSummaryNodesAsync: could not read the summary counts: {ex.Message}");
            return;
        }

        await Dispatcher.UIThread.InvokeAsync(() => ApplySummaryCounts(counts));
    }

    private void ApplySummaryCounts(Dictionary<string, int> counts)
    {
        var shown = 0;

        foreach (var threadItem in _projectsMenuItem.Children
                     .SelectMany(projectItem => projectItem.Children)
                     .Where(item => item.Thread != null)
                     .ToList())
        {
            var stateId = threadItem.Thread!.StateFilePath;
            var count = !string.IsNullOrWhiteSpace(stateId) && counts.TryGetValue(stateId, out var found) ? found : 0;
            shown += SetSummaryNode(threadItem, stateId ?? string.Empty, threadItem.Label, count) ? 1 : 0;
        }

        var directorCount = counts.TryGetValue(DirectorConversationService.DirectorStateId, out var director) ? director : 0;
        shown += SetSummaryNode(_directorMenuItem, DirectorConversationService.DirectorStateId, "Director", directorCount) ? 1 : 0;

        AutomatonDebug.Log($"[Summaries] ApplySummaryCounts: {counts.Count} compacted conversation(s) stored, {shown} node(s) in the tree");

        // The page on screen shows a count of its own; keep it in step with the node.
        if (SelectedMenuItem?.ViewType == SummariesViewType)
        {
            SummariesViewModel?.LoadAsync().FireAndForget();
        }
    }

    /// <summary>Adds, relabels or removes one conversation's node. True when the node is in the tree afterwards.</summary>
    private bool SetSummaryNode(MenuItemModel parent, string stateId, string conversationName, int count)
    {
        var existing = parent.Children.FirstOrDefault(child => child.ViewType == SummariesViewType);

        if (count <= 0)
        {
            // Left in place while it is the page on screen, so the page does not vanish
            // from under the person reading it.
            if (existing != null && !ReferenceEquals(existing, SelectedMenuItem))
            {
                parent.Children.Remove(existing);
                return false;
            }

            return existing != null;
        }

        var label = $"Summaries ({count})";
        if (existing == null)
        {
            parent.Children.Insert(0, new MenuItemModel(label, UiIcons.Document, SummariesViewType)
            {
                SummaryStateId = stateId,
                SummaryTitle = conversationName
            });
            AutomatonDebug.Log($"[Summaries] SetSummaryNode: added a node with {count} chapter(s) under '{conversationName}'");
        }
        else if (existing.Label != label)
        {
            existing.Label = label;
        }

        return true;
    }

    /// <summary>
    /// Refreshes the nodes shortly after a compaction. The summary is stored when the
    /// conversation is next saved, which is after the event that says compaction finished, so
    /// the refresh waits for that rather than reading a count that is one short.
    /// </summary>
    private void ScheduleSummaryNodeRefresh()
    {
        // Called from saves and stream events, which do not all arrive on the UI thread.
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(ScheduleSummaryNodeRefresh);
            return;
        }

        if (_summaryNodeRefreshTimer == null)
        {
            _summaryNodeRefreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
            _summaryNodeRefreshTimer.Tick += (_, _) =>
            {
                _summaryNodeRefreshTimer!.Stop();
                RefreshSummaryNodes();
            };
        }

        _summaryNodeRefreshTimer.Stop();
        _summaryNodeRefreshTimer.Start();
    }

    private void ShowSummaries(MenuItemModel item)
    {
        SummariesViewModel ??= new SummariesViewModel();
        SummariesViewModel.ShowAsync(item.SummaryStateId ?? string.Empty, item.SummaryTitle ?? string.Empty).FireAndForget();
        StatusText = $"Summaries: {item.SummaryTitle}";
    }
}
