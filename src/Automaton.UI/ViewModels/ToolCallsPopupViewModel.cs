using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Automaton.UI.Models;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Automaton.UI.ViewModels;

public partial class ToolCallsPopupViewModel : ObservableObject, IDisposable
{
    private readonly ChatMessage _message;

    [ObservableProperty]
    private string _subtitle = string.Empty;

    public ObservableCollection<ToolActivityEntry> ToolEntries { get; }

    public ToolCallsPopupViewModel(ChatMessage message)
    {
        _message = message;
        ToolEntries = new ObservableCollection<ToolActivityEntry>(message.ToolEntries);

        var callCount = message.ToolEntries.Count(e => e.IsCall);
        var resultCount = message.ToolEntries.Count(e => !e.IsCall);
        Subtitle = $"{message.ToolEntries.Count} entries ({callCount} calls, {resultCount} results)";
    }

    /// <summary>
    /// Given an entry, find its matching pair. For a call entry, find the next result
    /// with the same tool name. For a result entry, find the previous call with the
    /// same tool name.
    /// </summary>
    public (ToolActivityEntry? Call, ToolActivityEntry? Result) FindPair(ToolActivityEntry entry)
    {
        var entries = _message.ToolEntries;
        var index = entries.IndexOf(entry);
        if (index < 0)
            return (null, null);

        if (entry.IsCall)
        {
            // Find the next result entry (same tool name preferred)
            for (int i = index + 1; i < entries.Count; i++)
            {
                var next = entries[i];
                if (!next.IsCall && (string.IsNullOrEmpty(next.ToolName) || next.ToolName == entry.ToolName))
                    return (entry, next);
            }
            return (entry, null);
        }
        else
        {
            // Find the previous call entry (same tool name preferred)
            for (int i = index - 1; i >= 0; i--)
            {
                var prev = entries[i];
                if (prev.IsCall && (string.IsNullOrEmpty(prev.ToolName) || prev.ToolName == entry.ToolName))
                    return (prev, entry);
            }
            return (null, entry);
        }
    }

    public void Dispose()
    {
        // Nothing to dispose
    }
}
