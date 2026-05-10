using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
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
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.DependencyInjection;

namespace Automaton.UI.ViewModels;

public partial class MainWindowViewModel
{
    // ============================================================================
    // DEVICE COMMUNICATION
    // ============================================================================



    private Task SendEnvelopeToDeviceAsync(string deviceId, string envelopeJson)
    {
        if (_screenViewCoordinator != null)
        {
            return _screenViewCoordinator.SendMessageToDeviceAsync(deviceId, envelopeJson);
        }
        return Task.CompletedTask;
    }

}
