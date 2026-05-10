using System.Text.Json;
using Automaton.Core.Abstracts;
using Automaton.Core.Interfaces;
using Automaton.Core.Services;
using Automaton.UI.Views;

namespace Automaton.UI.Tools;

/// <summary>
/// Tool for interacting with the system log window.
/// Allows the LLM to open, read, and clear the syslog window.
/// </summary>
public class SyslogTool : BaseTool<SyslogToolParameters>
{
    private static SyslogWindow? _window;

    public override string Id => "syslog";

    public override string Description => "Opens, reads, or clears the system log window. The log window displays real-time debug output from AutomatonDebug.Log() calls. Use this to monitor system activity, especially for debugging remote conversation sync issues.";

    public override JsonSchema Parameters { get; }

    public SyslogTool()
    {
        Parameters = CreateSchema(
            new Dictionary<string, JsonSchemaProperty>
            {
                ["action"] = Property("string", "The action to perform: 'open' to open/show the window, 'read' to get the current log contents, 'clear' to clear the log", new List<string> { "open", "read", "clear" })
            },
            new List<string> { "action" }
        );
    }

    protected override Task<ToolResult> ExecuteInternalAsync(SyslogToolParameters parameters, ToolContext context)
    {
        AutomatonDebug.Log($"[SyslogTool] Action: {parameters.Action}");

        switch (parameters.Action?.ToLowerInvariant())
        {
            case "open":
                return Task.FromResult(OpenWindow());

            case "read":
                return Task.FromResult(ReadLog());

            case "clear":
                return Task.FromResult(ClearLog());

            default:
                return Task.FromResult(new ToolResult
                {
                    Title = "Syslog Error",
                    Output = $"Unknown action: {parameters.Action}. Valid actions are: open, read, clear"
                });
        }
    }

    private static ToolResult OpenWindow()
    {
        if (_window == null || !_window.IsVisible)
        {
            _window = new SyslogWindow();
            _window.Closed += (s, args) =>
            {
                AutomatonDebug.LogWritten -= _window!.AppendLog;
                _window = null;
            };

            AutomatonDebug.LogWritten += _window.AppendLog;
            _window.Show();
        }
        else
        {
            _window.Focus();
        }

        return new ToolResult
        {
            Title = "Syslog Window Opened",
            Output = "The system log window has been opened. It will display real-time debug output from AutomatonDebug.Log() calls including [REMOTECHAT] messages."
        };
    }

    private static ToolResult ReadLog()
    {
        if (_window == null || !_window.IsVisible)
        {
            return new ToolResult
            {
                Title = "Syslog Read",
                Output = "The syslog window is not open. Use action='open' to open it first."
            };
        }

        var logText = _window.GetLogText();
        return new ToolResult
        {
            Title = "Syslog Contents",
            Output = string.IsNullOrEmpty(logText) 
                ? "(empty)" 
                : logText
        };
    }

    private static ToolResult ClearLog()
    {
        _window?.ClearLog();

        return new ToolResult
        {
            Title = "Syslog Cleared",
            Output = "The system log has been cleared."
        };
    }
}

/// <summary>
/// Parameters for the syslog tool.
/// </summary>
public class SyslogToolParameters
{
    public string? Action { get; set; }
}
