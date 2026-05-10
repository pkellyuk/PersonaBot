using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Automaton.AI.Services;
using Automaton.AI.Interfaces;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.UI.Models;
using Automaton.UI.Services;
using Automaton.Tools.Tools;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;

namespace Automaton.UI.ViewModels;

public partial class MainWindowViewModel
{
    public void OpenToolCallsOverlay(ChatMessage message)
    {
        ToolCallsOverlayViewModel = new ToolCallsPopupViewModel(message);
        ShowToolCallsOverlay = true;
    }

    public void CloseToolCallsOverlay()
    {
        ShowToolCallsOverlay = false;
        ToolCallsOverlayViewModel = null;
    }

    public void OpenToolCallDetailOverlay(ToolActivityEntry entry, ToolCallsPopupViewModel popupVm)
    {
        var (callEntry, resultEntry) = popupVm.FindPair(entry);
        ToolCallDetailOverlayViewModel = new ToolCallDetailViewModel(callEntry, resultEntry);
        ShowToolCallDetailOverlay = true;
        // Hide the list overlay while showing detail
        ShowToolCallsOverlay = false;
    }

    public void CloseToolCallDetailOverlay()
    {
        ShowToolCallDetailOverlay = false;
        ToolCallDetailOverlayViewModel = null;
        // Return to the list overlay
        ShowToolCallsOverlay = true;
    }

    // Net Queue overlay methods
    public void OpenNetQueueOverlay()
    {
        NetQueueOverlayViewModel?.Dispose();
        NetQueueOverlayViewModel = new NetQueueWindowViewModel(this);
        ShowNetQueueOverlay = true;
    }

    public void CloseNetQueueOverlay()
    {
        NetQueueOverlayViewModel?.Dispose();
        ShowNetQueueOverlay = false;
        NetQueueOverlayViewModel = null;
    }

    public void OpenNetQueueDetailOverlay(RemoteSessionQueueSnapshotItem item)
    {
        NetQueueDetailOverlayViewModel = NetQueueDetailViewModel.FromSnapshotItem(item);
        ShowNetQueueDetailOverlay = true;
        // Hide the list overlay while showing detail
        ShowNetQueueOverlay = false;
    }

    public void CloseNetQueueDetailOverlay()
    {
        ShowNetQueueDetailOverlay = false;
        NetQueueDetailOverlayViewModel = null;
        // Return to the list overlay
        ShowNetQueueOverlay = true;
    }

    // Syslog overlay methods
    public void OpenSyslogOverlay()
    {
        SyslogOverlayText = AutomatonDebug.GetRecentLogText();

        if (!_isSyslogOverlaySubscribed)
        {
            AutomatonDebug.LogWritten += OnSyslogOverlayLogWritten;
            _isSyslogOverlaySubscribed = true;
        }

        ShowSyslogOverlay = true;
    }

    public void CloseSyslogOverlay()
    {
        ShowSyslogOverlay = false;

        if (_isSyslogOverlaySubscribed)
        {
            AutomatonDebug.LogWritten -= OnSyslogOverlayLogWritten;
            _isSyslogOverlaySubscribed = false;
        }
    }

    public void ClearSyslogOverlay()
    {
        AutomatonDebug.ClearRecentLogText();
        SyslogOverlayText = string.Empty;
    }

    public void ToggleSyslogOverlayWrap()
    {
        SyslogOverlayWrapEnabled = !SyslogOverlayWrapEnabled;
        OnPropertyChanged(nameof(SyslogOverlayWrapLabel));
    }

    private void OnSyslogOverlayLogWritten(string message)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!ShowSyslogOverlay)
            {
                return;
            }

            var separator = string.IsNullOrEmpty(SyslogOverlayText) ? string.Empty : Environment.NewLine;
            var nextText = SyslogOverlayText + separator + message;
            const int maxLength = 1000000;
            SyslogOverlayText = nextText.Length > maxLength ? nextText[^maxLength..] : nextText;
        });
    }

}
