using System;
using Automaton.UI.Models;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Automaton.UI.ViewModels;

public partial class ToolCallDetailViewModel : ObservableObject, IDisposable
{
    [ObservableProperty]
    private string _title = string.Empty;

    [ObservableProperty]
    private string _toolName = string.Empty;

    [ObservableProperty]
    private string _callText = string.Empty;

    [ObservableProperty]
    private string _resultText = string.Empty;

    [ObservableProperty]
    private string _resultBadgeText = "RESULT";

    public ToolCallDetailViewModel(ToolActivityEntry? callEntry, ToolActivityEntry? resultEntry)
    {
        var toolName = callEntry?.ToolName ?? resultEntry?.ToolName ?? "unknown";
        ToolName = toolName;
        Title = $"Tool Call: {toolName}";

        if (callEntry != null)
        {
            CallText = string.IsNullOrWhiteSpace(callEntry.Details)
                ? callEntry.Summary
                : callEntry.Details;
        }
        else
        {
            CallText = "(no call details available)";
        }

        if (resultEntry != null)
        {
            ResultText = string.IsNullOrWhiteSpace(resultEntry.Details)
                ? resultEntry.Summary
                : resultEntry.Details;
            ResultBadgeText = "RESULT";
        }
        else
        {
            ResultText = "(no result available)";
            ResultBadgeText = "NO RESULT";
        }
    }

    public void Dispose()
    {
        // Nothing to dispose
    }
}
