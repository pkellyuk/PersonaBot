using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using Automaton.TestAgent.Models;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using Microsoft.Extensions.Logging;

namespace Automaton.TestAgent.Services;

/// <summary>
/// Interaction methods for AutomationService.
/// </summary>
public partial class AutomationService
{
    /// <summary>
    /// Click on an element.
    /// </summary>
    public async Task<ClickResult> ClickElementAsync(
        string elementId, 
        string button = "left", 
        int clickCount = 1,
        int? offsetX = null, 
        int? offsetY = null)
    {
        _logger.LogInformation("Clicking element: {ElementId}", elementId);

        var element = GetElement(elementId);
        
        var mouseButton = button.ToLower() switch
        {
            "right" => MouseButton.Right,
            "middle" => MouseButton.Middle,
            _ => MouseButton.Left
        };

        var bounds = element.BoundingRectangle;
        var clickPoint = new Point(
            offsetX ?? bounds.X + bounds.Width / 2,
            offsetY ?? bounds.Y + bounds.Height / 2
        );

        for (int i = 0; i < clickCount; i++)
        {
            if (i > 0)
            {
                await Task.Delay(100);
            }

            Mouse.MoveTo(clickPoint);
            Mouse.Click(mouseButton);
        }

        return new ClickResult { Clicked = true };
    }

    /// <summary>
    /// Invoke an element (for buttons, menu items).
    /// </summary>
    public Task<ClickResult> InvokeElementAsync(string elementId)
    {
        _logger.LogInformation("Invoking element: {ElementId}", elementId);

        var element = GetElement(elementId);
        
        var invokePattern = element.Patterns.Invoke.Pattern;
        if (invokePattern != null)
        {
            invokePattern.Invoke();
        }
        else
        {
            // Fallback to click
            element.Click();
        }

        return Task.FromResult(new ClickResult { Clicked = true });
    }

    /// <summary>
    /// Type text into an element.
    /// </summary>
    public async Task<TypeTextResult> TypeTextAsync(
        string elementId, 
        string text, 
        bool clearFirst = true, 
        int typingDelay = 50)
    {
        _logger.LogInformation("Typing text into element: {ElementId}", elementId);

        var element = GetElement(elementId);
        
        // Try as TextBox first
        var textBox = element.AsTextBox();
        if (textBox != null)
        {
            if (clearFirst)
            {
                textBox.Text = string.Empty;
            }
            
            if (typingDelay > 0)
            {
                // Simulate typing with delay
                foreach (char c in text)
                {
                    Keyboard.Type(c);
                    await Task.Delay(typingDelay);
                }
            }
            else
            {
                textBox.Text = text;
            }
        }
        else
        {
            // Focus and type
            element.Focus();
            
            if (clearFirst)
            {
                Keyboard.Press(VirtualKeyShort.CONTROL);
                Keyboard.Press(VirtualKeyShort.KEY_A);
                Keyboard.Release(VirtualKeyShort.KEY_A);
                Keyboard.Release(VirtualKeyShort.CONTROL);
            }

            if (typingDelay > 0)
            {
                foreach (char c in text)
                {
                    Keyboard.Type(c);
                    await Task.Delay(typingDelay);
                }
            }
            else
            {
                Keyboard.Type(text);
            }
        }

        return new TypeTextResult { Typed = true, Text = text };
    }

    /// <summary>
    /// Get text from an element.
    /// </summary>
    public Task<GetTextResult> GetTextAsync(string elementId)
    {
        _logger.LogInformation("Getting text from element: {ElementId}", elementId);

        var element = GetElement(elementId);
        string? text = null;

        // Try ValuePattern first
        var valuePattern = element.Patterns.Value.Pattern;
        if (valuePattern != null)
        {
            text = valuePattern.Value;
        }
        else
        {
            // Try TextPattern
            var textPattern = element.Patterns.Text.Pattern;
            if (textPattern != null)
            {
                text = textPattern.DocumentRange.GetText(-1);
            }
            else
            {
                // Fallback to Name property
                text = element.Name;
            }
        }

        return Task.FromResult(new GetTextResult { Text = text });
    }

    /// <summary>
    /// Get element state.
    /// </summary>
    public Task<ElementStateResult> GetElementStateAsync(string elementId)
    {
        _logger.LogInformation("Getting state for element: {ElementId}", elementId);

        var element = GetElement(elementId);
        
        var result = new ElementStateResult
        {
            IsEnabled = element.IsEnabled,
            IsVisible = !element.IsOffscreen,
            IsOffscreen = element.IsOffscreen,
            IsFocused = false
        };

        // Check for toggle pattern (checkboxes)
        var togglePattern = element.Patterns.Toggle.Pattern;
        if (togglePattern != null)
        {
            result.IsChecked = togglePattern.ToggleState == ToggleState.On;
        }

        // Check for expand/collapse pattern
        var expandPattern = element.Patterns.ExpandCollapse.Pattern;
        if (expandPattern != null)
        {
            result.IsExpanded = expandPattern.ExpandCollapseState == ExpandCollapseState.Expanded;
        }

        // Check for range/value pattern
        var rangePattern = element.Patterns.RangeValue.Pattern;
        if (rangePattern != null)
        {
            result.Value = rangePattern.Value;
        }

        return Task.FromResult(result);
    }

    /// <summary>
    /// Send keyboard shortcut.
    /// </summary>
    public Task<ClickResult> KeyboardShortcutAsync(string keys)
    {
        _logger.LogInformation("Sending keyboard shortcut: {Keys}", keys);

        var parts = keys.Split('+');
        var virtualKeys = new List<VirtualKeyShort>();

        foreach (var part in parts)
        {
            var key = part.Trim().ToUpperInvariant() switch
            {
                "CTRL" => VirtualKeyShort.CONTROL,
                "ALT" => VirtualKeyShort.ALT,
                "SHIFT" => VirtualKeyShort.SHIFT,
                "WIN" => VirtualKeyShort.LWIN,
                "ENTER" => VirtualKeyShort.RETURN,
                "TAB" => VirtualKeyShort.TAB,
                "ESC" or "ESCAPE" => VirtualKeyShort.ESCAPE,
                "F1" => VirtualKeyShort.F1,
                "F2" => VirtualKeyShort.F2,
                "F3" => VirtualKeyShort.F3,
                "F4" => VirtualKeyShort.F4,
                "F5" => VirtualKeyShort.F5,
                "F6" => VirtualKeyShort.F6,
                "F7" => VirtualKeyShort.F7,
                "F8" => VirtualKeyShort.F8,
                "F9" => VirtualKeyShort.F9,
                "F10" => VirtualKeyShort.F10,
                "F11" => VirtualKeyShort.F11,
                "F12" => VirtualKeyShort.F12,
                "HOME" => VirtualKeyShort.HOME,
                "END" => VirtualKeyShort.END,
                "PGUP" or "PAGEUP" => VirtualKeyShort.PRIOR,
                "PGDN" or "PAGEDOWN" => VirtualKeyShort.NEXT,
                "DEL" or "DELETE" => VirtualKeyShort.DELETE,
                "INS" or "INSERT" => VirtualKeyShort.INSERT,
                "SPACE" => VirtualKeyShort.SPACE,
                _ => ParseCharKey(part.Trim())
            };
            virtualKeys.Add(key);
        }

        // Press all keys
        for (int i = 0; i < virtualKeys.Count; i++)
        {
            if (i < virtualKeys.Count - 1)
                Keyboard.Press(virtualKeys[i]);
            else
                Keyboard.Press(virtualKeys[i]);
        }

        // Release all keys in reverse order
        for (int i = virtualKeys.Count - 1; i >= 0; i--)
        {
            Keyboard.Release(virtualKeys[i]);
        }

        return Task.FromResult(new ClickResult { Clicked = true });
    }

    private VirtualKeyShort ParseCharKey(string key)
    {
        if (key.Length == 1)
        {
            var c = char.ToUpper(key[0]);
            if (c >= 'A' && c <= 'Z')
                return (VirtualKeyShort)((int)VirtualKeyShort.KEY_A + (c - 'A'));
            if (c >= '0' && c <= '9')
                return (VirtualKeyShort)((int)VirtualKeyShort.KEY_0 + (c - '0'));
        }
        
        return VirtualKeyShort.SPACE;
    }

    private AutomationElement GetElement(string elementId)
    {
        if (!_elements.TryGetValue(elementId, out var element))
            throw new InvalidOperationException($"Element not found: {elementId}");
        
        return element;
    }
}
