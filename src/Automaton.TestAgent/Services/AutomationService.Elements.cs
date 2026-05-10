using System.Drawing;
using Automaton.TestAgent.Models;
using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Conditions;
using FlaUI.Core.Definitions;
using FlaUI.Core.Tools;
using Microsoft.Extensions.Logging;

namespace Automaton.TestAgent.Services;

/// <summary>
/// Element finding methods for AutomationService.
/// All methods properly offload synchronous UI automation work to background threads
/// to prevent UI freezes on Android and desktop platforms.
/// </summary>
public partial class AutomationService
{
    /// <summary>
    /// Find a window.
    /// </summary>
    public async Task<FindWindowResult> FindWindowAsync(
        string? title = null, 
        string? titleContains = null,
        string? className = null, 
        int? processId = null, 
        int timeout = 5000, 
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Finding window: Title={Title}, Contains={TitleContains}", title, titleContains);

        // Offload synchronous UI automation work to thread pool to prevent UI freeze
        return await Task.Run(() =>
        {
            var desktop = _automation.GetDesktop();
            var condition = _automation.ConditionFactory;

            var conditions = new List<dynamic>();
            
            if (!string.IsNullOrEmpty(title))
            {
                conditions.Add(condition.ByName(title));
            }
            
            if (!string.IsNullOrEmpty(className))
            {
                conditions.Add(condition.ByClassName(className));
            }

            var finalCondition = conditions.Count switch
            {
                0 => condition.ByControlType(ControlType.Window),
                1 => conditions[0].And(condition.ByControlType(ControlType.Window)),
                _ => conditions[0].And(conditions.Skip(1).ToArray()).And(condition.ByControlType(ControlType.Window))
            };

            Window? window = null;
            var retry = Retry.WhileNull(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                
                var windows = desktop.FindAllDescendants(finalCondition).OfType<Window>();
                
                foreach (var w in windows)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    
                    if (processId.HasValue && w.Properties.ProcessId != processId.Value)
                        continue;
                    
                    if (!string.IsNullOrEmpty(titleContains) && 
                        !w.Title.Contains(titleContains, StringComparison.OrdinalIgnoreCase))
                        continue;

                    return w;
                }
                
                return null;
            }, TimeSpan.FromMilliseconds(timeout), TimeSpan.FromMilliseconds(100), ignoreException: true);

            window = retry.Result;

            if (window == null)
                throw new InvalidOperationException("Window not found");

            _currentWindow = window;

            return new FindWindowResult
            {
                WindowHandle = window.Properties.NativeWindowHandle,
                Title = window.Name,
                ClassName = window.ClassName,
                ProcessId = window.Properties.ProcessId,
                Bounds = ToBounds(window.BoundingRectangle)
            };
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Find an element.
    /// </summary>
    public async Task<FindElementResult> FindElementAsync(
        IntPtr? windowHandle = null,
        string? automationId = null,
        string? name = null,
        string? text = null,
        string? className = null,
        string? controlType = null,
        string? xpath = null,
        int index = 0,
        int timeout = 5000,
        string scope = "descendants",
        CancellationToken cancellationToken = default)
    {
        // Offload synchronous UI automation work to thread pool to prevent UI freeze
        var result = await Task.Run(() =>
        {
            var searchRoot = GetSearchRoot(windowHandle);
            _logger.LogInformation("Finding element: AutomationId={AutomationId}, Name={Name}", automationId, name);

            AutomationElement? element = null;

            if (!string.IsNullOrEmpty(xpath))
            {
                cancellationToken.ThrowIfCancellationRequested();
                element = searchRoot.FindFirstByXPath(xpath);
            }
            else
            {
                var condition = BuildCondition(automationId, name, text, className, controlType);
                var searchScope = scope.ToLower() switch
                {
                    "children" => TreeScope.Children,
                    "parent" => TreeScope.Parent,
                    _ => TreeScope.Descendants
                };

                if (index > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var elements = searchRoot.FindAll(searchScope, condition);
                    if (elements.Length > index)
                    {
                        element = elements[index];
                    }
                }
                else
                {
                    var retry = Retry.WhileNull(() =>
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        return searchRoot.FindFirst(searchScope, condition);
                    }, TimeSpan.FromMilliseconds(timeout), TimeSpan.FromMilliseconds(100), ignoreException: true);
                    element = retry.Result;
                }
            }

            if (element == null)
                throw new InvalidOperationException("Element not found");

            var elemResult = ToElementResult(element);
            _elements[elemResult.ElementId] = element;

            return elemResult;
        }, cancellationToken).ConfigureAwait(false);

        return result;
    }

    /// <summary>
    /// Find all matching elements.
    /// </summary>
    public async Task<FindElementsResult> FindElementsAsync(
        IntPtr? windowHandle = null,
        string? automationId = null,
        string? name = null,
        string? text = null,
        string? className = null,
        string? controlType = null,
        string scope = "descendants",
        CancellationToken cancellationToken = default)
    {
        // Offload synchronous UI automation work to thread pool to prevent UI freeze
        return await Task.Run(() =>
        {
            var searchRoot = GetSearchRoot(windowHandle);
            var condition = BuildCondition(automationId, name, text, className, controlType);
            
            var searchScope = scope.ToLower() switch
            {
                "children" => TreeScope.Children,
                "parent" => TreeScope.Parent,
                _ => TreeScope.Descendants
            };

            cancellationToken.ThrowIfCancellationRequested();
            var elements = searchRoot.FindAll(searchScope, condition);
            
            var result = new FindElementsResult();
            foreach (var element in elements)
            {
                result.Elements.Add(ToElementResult(element));
            }

            return result;
        }, cancellationToken).ConfigureAwait(false);
    }

    private AutomationElement GetSearchRoot(IntPtr? windowHandle)
    {
        if (windowHandle.HasValue && windowHandle.Value != IntPtr.Zero)
        {
            return _automation.FromHandle(windowHandle.Value)
                ?? throw new InvalidOperationException("Window not found by handle");
        }

        return _currentWindow ?? throw new InvalidOperationException("No window available. Call find_window first.");
    }

    private dynamic BuildCondition(
        string? automationId, 
        string? name, 
        string? text, 
        string? className,
        string? controlType)
    {
        var cf = _automation.ConditionFactory;
        var conditions = new List<dynamic>();

        if (!string.IsNullOrEmpty(automationId))
            conditions.Add(cf.ByAutomationId(automationId));

        if (!string.IsNullOrEmpty(name))
            conditions.Add(cf.ByName(name));

        if (!string.IsNullOrEmpty(text))
            conditions.Add(cf.ByText(text));

        if (!string.IsNullOrEmpty(className))
            conditions.Add(cf.ByClassName(className));

        if (!string.IsNullOrEmpty(controlType) && Enum.TryParse<ControlType>(controlType, out var ct))
            conditions.Add(cf.ByControlType(ct));

        return conditions.Count switch
        {
            0 => cf.ByControlType(ControlType.Window),
            1 => conditions[0],
            _ => conditions[0].And(conditions.Skip(1).ToArray())
        };
    }

    private FindElementResult ToElementResult(AutomationElement element)
    {
        var elementId = $"elem_{++_elementCounter}";
        
        return new FindElementResult
        {
            ElementId = elementId,
            AutomationId = element.AutomationId,
            Name = element.Name,
            ControlType = element.ControlType.ToString(),
            ClassName = element.ClassName,
            IsEnabled = element.IsEnabled,
            IsVisible = !element.IsOffscreen,
            Bounds = ToBounds(element.BoundingRectangle)
        };
    }

    private ElementBounds? ToBounds(System.Drawing.Rectangle rect)
    {
        if (rect.IsEmpty)
            return null;

        return new ElementBounds
        {
            X = rect.X,
            Y = rect.Y,
            Width = rect.Width,
            Height = rect.Height
        };
    }
}
