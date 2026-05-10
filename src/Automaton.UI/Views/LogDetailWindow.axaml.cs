using Avalonia;
using Avalonia.Controls;
using System;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Automaton.UI.Views;

public partial class LogDetailWindow : Window
{
    private static readonly Regex JsonBlockRegex = new(@"\{[^{}]*(?:\{[^{}]*\}[^{}]*)*\}", RegexOptions.Compiled | RegexOptions.Singleline);
    private static readonly Regex JsonObjectOrArrayRegex = new(@"^\s*[\[\{]", RegexOptions.Compiled);

    public LogDetailWindow(string content)
    {
        InitializeComponent();

        var formattedContent = FormatContentWithJson(content);
        ContentTextBox.Text = formattedContent;
    }

    private static string FormatContentWithJson(string content)
    {
        // Fast check: if content looks like JSON at the start, try parsing as a whole
        if (content.TrimStart().StartsWith('{') || content.TrimStart().StartsWith('['))
        {
            if (TryParseJson(content, out var formatted))
                return formatted;
        }

        // Check for JSON blocks within text
        return FormatJsonBlocks(content);
    }

    private static string FormatJsonBlocks(string content)
    {
        // First, try to find any standalone JSON objects/arrays
        var matches = JsonBlockRegex.Matches(content);
        
        if (matches.Count == 0)
            return content;

        // Check if the entire content is a single JSON block
        if (matches.Count == 1)
        {
            var match = matches[0];
            if (match.Index == 0 && match.Length == content.TrimEnd().Length)
            {
                if (TryParseJson(content, out var formatted))
                    return formatted;
            }
        }

        // Build result with formatted JSON blocks
        var sb = new System.Text.StringBuilder();
        int lastIndex = 0;

        foreach (Match match in matches)
        {
            // Add text before this match
            if (match.Index > lastIndex)
            {
                sb.Append(content.AsSpan(lastIndex, match.Index - lastIndex));
            }

            // Try to format the JSON block
            if (TryParseJson(match.Value, out var formattedJson))
            {
                sb.AppendLine();
                sb.Append(formattedJson);
                sb.AppendLine();
            }
            else
            {
                sb.Append(match.Value);
            }

            lastIndex = match.Index + match.Length;
        }

        // Add remaining text after last match
        if (lastIndex < content.Length)
        {
            sb.Append(content.AsSpan(lastIndex));
        }

        return sb.ToString();
    }

    private static bool TryParseJson(string json, out string formatted)
    {
        formatted = string.Empty;
        
        try
        {
            using var doc = JsonDocument.Parse(json);
            formatted = JsonSerializer.Serialize(doc.RootElement, new JsonSerializerOptions 
            { 
                WriteIndented = true 
            });
            return true;
        }
        catch
        {
            return false;
        }
    }
}