using System.Collections.Generic;
using System.Text;
using Automaton.UI.Models;

namespace Automaton.UI.ViewModels;

public partial class MainWindowViewModel
{
    // ============================================================================
    // TOOL MESSAGE FORMATTING HELPERS
    // ============================================================================

    private static string FormatToolArgumentsSummary(string toolName, Dictionary<string, object?>? args)
    {
        if (args == null || args.Count == 0)
            return "(no arguments)";

        // Show the first meaningful argument value, truncated
        var first = args.FirstOrDefault();
        var value = first.Value?.ToString() ?? "null";
        if (value.Length > 80)
            value = string.Concat(value.AsSpan(0, 80), "...");
        return $"{first.Key}: {value}";
    }

    private static string FormatToolArgumentsDetail(string toolName, Dictionary<string, object?>? args)
    {
        if (args == null || args.Count == 0)
            return $"Tool: {toolName}\nArguments: (none)";

        var sb = new StringBuilder();
        sb.AppendLine($"Tool: {toolName}");
        sb.AppendLine("Arguments:");
        foreach (var kvp in args)
        {
            var value = kvp.Value?.ToString() ?? "null";
            sb.AppendLine($"  {kvp.Key}: {value}");
        }
        return sb.ToString();
    }

    private static ToolActivityEntry CreateGenericToolActivityEntry(string content)
    {
        var truncated = content.Length > MaxToolUiOutputChars
            ? string.Concat(content.AsSpan(0, MaxToolUiOutputChars), $"\n\n... (output truncated at {MaxToolUiOutputChars:N0} chars)")
            : content;

        var summary = truncated.Replace("\r\n", "\n").Split('\n').FirstOrDefault() ?? truncated;
        return new ToolActivityEntry
        {
            Summary = $"<toolcall>{summary}</toolcall>",
            Details = truncated
        };
    }
}
