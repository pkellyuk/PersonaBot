using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Automaton.AI.Interfaces;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.UI.Models;
using Automaton.UI.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.DependencyInjection;

namespace Automaton.UI.ViewModels;

public partial class MainWindowViewModel
{
    // ============================================================================
    // COMPACTION AND NOTIFICATIONS
    // ============================================================================



    private async Task CompactConversationAsync()
    {
        await CompactConversationAsync(addSlashCommandMessage: false);
    }






    public void CloseCompactionNotification()
    {
        // A compaction started from this window that ended without reporting.
        SetSessionCompacting(_locallyCompactingSession, false);
        _locallyCompactingSession = null;

        NotificationViewModel?.Dispose();
        ShowNotification = false;
        NotificationViewModel = null;
    }

}
