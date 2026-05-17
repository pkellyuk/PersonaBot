using System.Drawing;
using System.Drawing.Imaging;
using Automaton.TestAgent.Models;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Tools;
using Microsoft.Extensions.Logging;

namespace Automaton.TestAgent.Services;

/// <summary>
/// Screenshot and wait methods for AutomationService.
/// </summary>
public partial class AutomationService
{
    /// <summary>
    /// Wait for an element condition.
    /// </summary>
    public async Task<FindElementResult?> WaitForElementAsync(
        string? automationId = null,
        string? name = null,
        string? text = null,
        string? className = null,
        string? controlType = null,
        string condition = "appear",
        int timeout = 10000,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Waiting for element: AutomationId={AutomationId}, Condition={Condition}", 
            automationId, condition);

        var searchRoot = _currentWindow ?? throw new InvalidOperationException("No window available");
        var cond = BuildCondition(automationId, name, text, className, controlType);

        var retry = Retry.WhileNull(() =>
        {
            var element = searchRoot.FindFirst(TreeScope.Descendants, cond);
            
            if (element == null)
                return null;

            return condition.ToLower() switch
            {
                "appear" => element,
                "enabled" => element.IsEnabled ? element : null,
                "visible" => !element.IsOffscreen ? element : null,
                _ => element
            };
        }, TimeSpan.FromMilliseconds(timeout), ignoreException: true);

        if (condition.ToLower() == "disappear")
        {
            var disappearRetry = Retry.WhileTrue(() =>
            {
                var element = searchRoot.FindFirst(TreeScope.Descendants, cond);
                return element != null;
            }, TimeSpan.FromMilliseconds(timeout), ignoreException: true);

            return disappearRetry.Success ? null : throw new TimeoutException("Element did not disappear");
        }

        if (!retry.Success || retry.Result == null)
            throw new TimeoutException($"Element condition not met: {condition}");

        var result = ToElementResult(retry.Result);
        _elements[result.ElementId] = retry.Result;
        return result;
    }

    /// <summary>
    /// Capture a screenshot.
    /// </summary>
    public Task<ScreenshotResult> CaptureScreenshotAsync(
        IntPtr? windowHandle = null,
        string? elementId = null,
        string? savePath = null,
        string format = "png")
    {
        _logger.LogInformation("Capturing screenshot: Window={Window}, Element={Element}", 
            windowHandle, elementId);

        Rectangle bounds;

        if (!string.IsNullOrEmpty(elementId))
        {
            var element = GetElement(elementId);
            bounds = element.BoundingRectangle;
        }
        else if (windowHandle.HasValue && windowHandle.Value != IntPtr.Zero)
        {
            // Get window bounds
            var window = _currentWindow;
            if (window != null)
            {
                bounds = window.BoundingRectangle;
            }
            else
            {
#if WINDOWS
                // Use screen capture
                bounds = System.Windows.Forms.Screen.PrimaryScreen.Bounds;
#else
                throw new NotSupportedException("Screen capture requires a window on non-Windows platforms");
#endif
            }
        }
        else if (_currentWindow != null)
        {
            bounds = _currentWindow.BoundingRectangle;
        }
        else
        {
#if WINDOWS
            bounds = System.Windows.Forms.Screen.PrimaryScreen.Bounds;
#else
            throw new NotSupportedException("Screen capture is not supported on non-Windows platforms");
#endif
        }

        using var bitmap = new Bitmap(bounds.Width, bounds.Height);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.CopyFromScreen(bounds.X, bounds.Y, 0, 0, bounds.Size);
        }

        var imageFormat = format.ToLower() switch
        {
            "jpg" or "jpeg" => ImageFormat.Jpeg,
            "bmp" => ImageFormat.Bmp,
            _ => ImageFormat.Png
        };

        var result = new ScreenshotResult
        {
            Width = bitmap.Width,
            Height = bitmap.Height
        };

        if (!string.IsNullOrEmpty(savePath))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(savePath)!);
            bitmap.Save(savePath, imageFormat);
            result.Saved = true;
            result.Path = savePath;
        }
        else
        {
            using var ms = new MemoryStream();
            bitmap.Save(ms, imageFormat);
            result.Base64 = Convert.ToBase64String(ms.ToArray());
        }

        return Task.FromResult(result);
    }

    /// <summary>
    /// Dispose resources.
    /// </summary>
    public void Dispose()
    {
        _elements.Clear();
        _automation?.Dispose();
        _currentApplication?.Dispose();
    }
}
