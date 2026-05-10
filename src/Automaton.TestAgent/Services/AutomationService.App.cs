using System.Diagnostics;
using Automaton.TestAgent.Models;
using FlaUI.Core;
using FlaUI.UIA3;
using Microsoft.Extensions.Logging;

namespace Automaton.TestAgent.Services;

/// <summary>
/// Application-related methods for AutomationService.
/// </summary>
public partial class AutomationService
{
    /// <summary>
    /// Launch an application.
    /// </summary>
    public async Task<LaunchAppResult> LaunchAppAsync(
        string path, 
        string? arguments = null, 
        string? workingDirectory = null, 
        bool waitForWindow = true, 
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Launching application: {Path}", path);

        var startInfo = new ProcessStartInfo
        {
            FileName = path,
            Arguments = arguments ?? string.Empty,
            WorkingDirectory = workingDirectory ?? Path.GetDirectoryName(path),
            UseShellExecute = true
        };

        // Launch process directly for better control
        var process = Process.Start(startInfo);
        if (process == null)
            throw new InvalidOperationException($"Failed to start process: {path}");

        _logger.LogInformation("Process started: PID={ProcessId}", process.Id);

        // Wait for process to be ready
        try
        {
            _ = Task.Run(() => process.WaitForInputIdle(), cancellationToken);
            _logger.LogInformation("Process input idle");
        }
        catch (Exception ex)
        {
            _logger.LogWarning("WaitForInputIdle failed: {Error}", ex.Message);
        }

        // Attach using FlaUI
        try
        {
            _currentApplication = FlaUI.Core.Application.Attach(process.Id);
            _logger.LogInformation("Attached to process: {ProcessId}", _currentApplication.ProcessId);
        }
        catch (Exception ex)
        {
            _logger.LogError("Failed to attach to process: {Error}", ex.Message);
            throw new InvalidOperationException($"Failed to attach to process {process.Id}: {ex.Message}", ex);
        }

        if (waitForWindow)
        {
            await Task.Delay(1000, cancellationToken);
            
            var retries = 0;
            while (retries < 30 && !cancellationToken.IsCancellationRequested)
            {
                try
                {
                    _currentWindow = _currentApplication.GetMainWindow(_automation);
                    if (_currentWindow != null)
                    {
                        _logger.LogInformation("Window found: {Title}", _currentWindow.Name);
                        break;
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError("Window not ready (attempt {Attempt}): {Error}", retries, ex.Message);
                }
                
                await Task.Delay(500, cancellationToken);
                retries++;
            }
        }

        var result = new LaunchAppResult
        {
            ProcessId = _currentApplication.ProcessId,
            WindowHandle = _currentWindow?.Properties.NativeWindowHandle ?? IntPtr.Zero,
            WindowTitle = _currentWindow?.Name
        };

        _logger.LogInformation("Application launched: PID={ProcessId}, Title={Title}", 
            result.ProcessId, result.WindowTitle);

        return result;
    }

    /// <summary>
    /// Attach to a running application.
    /// </summary>
    public async Task<LaunchAppResult> AttachAppAsync(
        int? processId = null, 
        string? processName = null,
        bool waitForWindow = true, 
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Attaching to application: PID={ProcessId}, Name={ProcessName}", 
            processId, processName);

        if (processId.HasValue)
        {
            _currentApplication = FlaUI.Core.Application.Attach(processId.Value);
        }
        else if (!string.IsNullOrEmpty(processName))
        {
            var processes = Process.GetProcessesByName(processName);
            if (processes.Length == 0)
                throw new InvalidOperationException($"No process found with name: {processName}");
            
            _currentApplication = FlaUI.Core.Application.Attach(processes[0]);
        }
        else
        {
            throw new ArgumentException("Either processId or processName must be provided");
        }

        if (waitForWindow)
        {
            await Task.Delay(500, cancellationToken);
            _currentWindow = _currentApplication.GetMainWindow(_automation);
        }

        return new LaunchAppResult
        {
            ProcessId = _currentApplication.ProcessId,
            WindowHandle = _currentWindow?.Properties.NativeWindowHandle ?? IntPtr.Zero,
            WindowTitle = _currentWindow?.Name
        };
    }

    /// <summary>
    /// Close the current application.
    /// </summary>
    public Task CloseAppAsync(int? processId = null, bool force = false)
    {
        _logger.LogInformation("Closing application: PID={ProcessId}, Force={Force}", processId, force);

        var app = _currentApplication;
        if (processId.HasValue)
        {
            app = FlaUI.Core.Application.Attach(processId.Value);
        }

        if (app != null)
        {
            if (force)
            {
                app.Kill();
            }
            else
            {
                app.Close();
            }
        }

        if (app == _currentApplication)
        {
            _currentApplication = null;
            _currentWindow = null;
        }

        return Task.CompletedTask;
    }
}
