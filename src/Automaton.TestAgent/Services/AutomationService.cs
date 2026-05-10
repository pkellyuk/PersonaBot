using System.Drawing;
using System.Drawing.Imaging;
using System.Text;
using Automaton.TestAgent.Models;
using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Conditions;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.Tools;
using FlaUI.UIA3;
using Microsoft.Extensions.Logging;

namespace Automaton.TestAgent.Services;

/// <summary>
/// Service that provides UI automation capabilities using FlaUI.
/// </summary>
public partial class AutomationService : IDisposable
{
    private readonly ILogger<AutomationService> _logger;
    private readonly UIA3Automation _automation;
    private FlaUI.Core.Application? _currentApplication;
    private Window? _currentWindow;
    private readonly Dictionary<string, AutomationElement> _elements = new();
    private int _elementCounter;

    public AutomationService(ILogger<AutomationService> logger)
    {
        _logger = logger;
        _automation = new UIA3Automation();
    }

    public FlaUI.Core.Application? CurrentApplication => _currentApplication;
    public Window? CurrentWindow => _currentWindow;
}
