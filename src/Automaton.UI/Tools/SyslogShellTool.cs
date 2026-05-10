using System;
using Automaton.Core.Abstracts;
using Automaton.Core.Interfaces;
using Automaton.Core.Services;
using Automaton.UI.Views;

namespace Automaton.UI.Tools;

public class SyslogShellToolParameters
{
    public string? Action { get; set; }
    public string? Filter { get; set; }
    public int? Tail { get; set; }
}

/// <summary>
/// Tool for interacting with the system log window via shell-style interface.
/// Allows the LLM to open, read, and clear the syslog window.
/// </summary>
public class SyslogShellTool : BaseTool<SyslogShellToolParameters>
{
    private static SyslogWindow? _window;
    private const int DefaultTailLines = 200;

    public override string Id => "syslog";

    public override string Description => "Opens, reads, or clears the system log. The log contains real-time debug output from AutomatonDebug.Log() calls. Use action='read' to return log text to the model; the window is only a live viewer. Parameters: action ('open'|'read'|'clear'), filter (optional string to search for, case-insensitive), tail (optional number to show only last N lines).";

    public override JsonSchema Parameters { get; }

    public SyslogShellTool()
    {
        Parameters = CreateSchema(
            new Dictionary<string, JsonSchemaProperty>
            {
                ["action"] = Property("string", "The action to perform: 'open' to open/show the live viewer, 'read' to return the current log contents, 'clear' to clear the log", new List<string> { "open", "read", "clear" }),
                ["filter"] = Property("string", "Optional. When action='read', filter the log to only show lines containing this text (case-insensitive). Use to find specific events or errors."),
                ["tail"] = Property("integer", "Optional. When action='read', only return the last N lines of the log. Defaults to 200. Use 0 to return all matching lines.")
            },
            new List<string> { "action" }
        );
    }

    protected override async Task<ToolResult> ExecuteInternalAsync(SyslogShellToolParameters parameters, ToolContext context)
    {
        AutomatonDebug.Log($"[SyslogShellTool] Action: {parameters.Action}, Filter: {parameters.Filter}, Tail: {parameters.Tail}");

        switch (parameters.Action?.ToLowerInvariant())
        {
            case "open":
                return await OpenWindowAsync();

            case "read":
                return await ReadLogAsync(parameters.Filter, parameters.Tail);

            case "clear":
                return await ClearLogAsync();

            default:
                return new ToolResult
                {
                    Title = "SyslogShellTool Error",
                    Output = $"Unknown action: {parameters.Action}. Valid actions are: open, read, clear"
                };
        }
    }

    private Task<ToolResult> OpenWindowAsync()
    {
        var tcs = new TaskCompletionSource<ToolResult>();

        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            try
            {
                if (_window == null || !_window.IsVisible)
                {
                    var window = new SyslogWindow();
                    window.SetLogText(AutomatonDebug.GetRecentLogText());
                    window.Closed += (s, args) =>
                    {
                        AutomatonDebug.LogWritten -= window.AppendLog;
                        if (ReferenceEquals(_window, window))
                        {
                            _window = null;
                        }
                    };

                    AutomatonDebug.LogWritten += window.AppendLog;
                    _window = window;
                    window.Show();
                }
                else
                {
                    _window.Focus();
                }

                tcs.SetResult(new ToolResult
                {
                    Title = "SyslogShellTool Window Opened",
                    Output = "The system log window has been opened. Use action='read' to return the log contents to the model."
                });
            }
            catch (Exception ex)
            {
                tcs.SetResult(new ToolResult
                {
                    Title = "SyslogShellTool Error",
                    Output = $"Failed to open window: {ex.Message}"
                });
            }
        });

        return tcs.Task;
    }

    private Task<ToolResult> ReadLogAsync(string? filter, int? tail)
    {
        try
        {
            var logText = AutomatonDebug.GetRecentLogText();
            if (!string.IsNullOrEmpty(filter))
            {
                logText = FilterLog(logText, filter);
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    if (_window?.IsVisible == true)
                    {
                        _window.SetFilter(filter);
                    }
                });
            }

            var totalLineCount = string.IsNullOrEmpty(logText) ? 0 : SplitLogLines(logText).Length;
            var tailLines = tail ?? DefaultTailLines;
            var wasTailed = false;
            if (tailLines > 0 && totalLineCount > tailLines)
            {
                logText = TailLog(logText, tailLines);
                wasTailed = true;
            }

            var lineCount = string.IsNullOrEmpty(logText) ? 0 : SplitLogLines(logText).Length;
            var header = wasTailed
                ? $"[showing last {lineCount} of {totalLineCount} lines]"
                : $"[{lineCount} lines]";

            return Task.FromResult(new ToolResult
            {
                Title = "SyslogShellTool Contents",
                Output = string.IsNullOrEmpty(logText) ? "(empty)" : $"{header}\n{logText}"
            });
        }
        catch (Exception ex)
        {
            return Task.FromResult(new ToolResult
            {
                Title = "SyslogShellTool Error",
                Output = $"Failed to read log: {ex.Message}"
            });
        }
    }

    private Task<ToolResult> ClearLogAsync()
    {
        var tcs = new TaskCompletionSource<ToolResult>();

        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            try
            {
                AutomatonDebug.ClearRecentLogText();
                _window?.ClearLog();

                tcs.SetResult(new ToolResult
                {
                    Title = "SyslogShellTool Cleared",
                    Output = "The system log has been cleared."
                });
            }
            catch (Exception ex)
            {
                tcs.SetResult(new ToolResult
                {
                    Title = "SyslogShellTool Error",
                    Output = $"Failed to clear log: {ex.Message}"
                });
            }
        });

        return tcs.Task;
    }

    private static string FilterLog(string logText, string filter)
    {
        if (string.IsNullOrEmpty(logText) || string.IsNullOrEmpty(filter))
        {
            return logText;
        }

        return string.Join(
            Environment.NewLine,
            SplitLogLines(logText)
                .Where(line => line.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0));
    }

    private static string TailLog(string logText, int lineCount)
    {
        if (string.IsNullOrEmpty(logText) || lineCount <= 0)
        {
            return logText;
        }

        var lines = SplitLogLines(logText);
        var start = Math.Max(0, lines.Length - lineCount);
        return string.Join(Environment.NewLine, lines, start, lines.Length - start);
    }

    private static string[] SplitLogLines(string logText)
    {
        return logText.Split(["\r\n", "\n", "\r"], StringSplitOptions.None);
    }
}
