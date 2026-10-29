using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Automaton.UI.Models;

/// <summary>
/// Represents a part of a chat message for display - either regular text, a code block, or a think block
/// </summary>
public partial class DisplayMessagePart : ObservableObject
{
    // Only trim separator lines around hidden structured blocks. Multiline whitespace
    // replacement also removed paragraph breaks and indentation inside Markdown lists.
    private static readonly Regex LeadingWhitespaceRegex = new(@"\A(?:[\t ]*\r?\n)+");
    private static readonly Regex TrailingWhitespaceRegex = new(@"(?:\r?\n[\t ]*)+\z");

    public string Text { get; set; } = string.Empty;
    public bool IsCode { get; set; }
    public bool IsThink { get; set; }
    public bool IsToolCall { get; set; }
    public bool IsLink { get; set; }
    public string Language { get; set; } = string.Empty;
    private bool _collapseWhenWhitespaceOnly;
    private bool _trimLeadingWhitespace;
    private bool _trimTrailingWhitespace;

    public bool CollapseWhenWhitespaceOnly
    {
        get => _collapseWhenWhitespaceOnly;
        set
        {
            if (_collapseWhenWhitespaceOnly != value)
            {
                _collapseWhenWhitespaceOnly = value;
                OnPropertyChanged(nameof(CollapseWhenWhitespaceOnly));
                OnPropertyChanged(nameof(IsEffectivelyVisible));
                OnPropertyChanged(nameof(DisplayText));
            }
        }
    }

    public bool TrimLeadingWhitespace
    {
        get => _trimLeadingWhitespace;
        set
        {
            if (_trimLeadingWhitespace != value)
            {
                _trimLeadingWhitespace = value;
                OnPropertyChanged(nameof(TrimLeadingWhitespace));
                OnPropertyChanged(nameof(IsEffectivelyVisible));
                OnPropertyChanged(nameof(DisplayText));
            }
        }
    }

    public bool TrimTrailingWhitespace
    {
        get => _trimTrailingWhitespace;
        set
        {
            if (_trimTrailingWhitespace != value)
            {
                _trimTrailingWhitespace = value;
                OnPropertyChanged(nameof(TrimTrailingWhitespace));
                OnPropertyChanged(nameof(IsEffectivelyVisible));
                OnPropertyChanged(nameof(DisplayText));
            }
        }
    }

    // Visibility settings - set from ViewModel when settings change
    private bool _showThinking = true;
    private bool _showToolCalls = true;

    public bool ShowThinking
    {
        get => _showThinking;
        set
        {
            if (_showThinking != value)
            {
                _showThinking = value;
                OnPropertyChanged(nameof(ShowThinking));
                OnPropertyChanged(nameof(IsEffectivelyVisible));
            }
        }
    }

    public bool ShowToolCalls
    {
        get => _showToolCalls;
        set
        {
            if (_showToolCalls != value)
            {
                _showToolCalls = value;
                OnPropertyChanged(nameof(ShowToolCalls));
                OnPropertyChanged(nameof(IsEffectivelyVisible));
            }
        }
    }

    /// <summary>
    /// Computed visibility based on part type and visibility settings.
    /// </summary>
    public bool IsEffectivelyVisible
    {
        get
        {
            if (IsThink && !ShowThinking) return false;
            if (IsToolCall && !ShowToolCalls) return false;
            if (CollapseWhenWhitespaceOnly && string.IsNullOrWhiteSpace(DisplayText)) return false;
            return true;
        }
    }

    public string DisplayText
    {
        get
        {
            if (IsCode || IsThink || IsToolCall)
            {
                return Text;
            }

            var text = Text;
            if (TrimLeadingWhitespace)
            {
                text = LeadingWhitespaceRegex.Replace(text, string.Empty);
            }

            if (TrimTrailingWhitespace)
            {
                text = TrailingWhitespaceRegex.Replace(text, string.Empty);
            }

            return text;
        }
    }

    /// <summary>
    /// Updates visibility settings for this part and all related parts.
    /// Called when the user changes show/hide or collapse/expand settings.
    /// </summary>
    public void UpdateVisibilitySettings(bool showThinking, bool showToolCalls, bool? collapseThinking = null, bool? collapseToolCalls = null)
    {
        ShowThinking = showThinking;
        ShowToolCalls = showToolCalls;

        if (collapseThinking.HasValue && IsThink)
        {
            IsExpanded = !collapseThinking.Value;
        }

        if (collapseToolCalls.HasValue && IsToolCall)
        {
            IsExpanded = !collapseToolCalls.Value;
        }
    }

    // Collapsible block support — think/tool-call blocks start expanded

    private bool _isExpanded = true;

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (_isExpanded != value)
            {
                _isExpanded = value;
                OnPropertyChanged(nameof(IsExpanded));
            }
        }
    }

    private ICommand? _toggleExpandedCommand;

    public ICommand ToggleExpandedCommand => _toggleExpandedCommand ??= new RelayCommand(() => IsExpanded = !IsExpanded);
}

/// <summary>
/// Single-pass state machine parser that splits streaming content into
/// <see cref="DisplayMessagePart"/> entries. Code fences inside think/toolcall
/// blocks are kept as literal text so malformed fences cannot leak code-block
/// formatting into the rest of the chat bubble.
/// </summary>
public static class MessageParser
{
    private static readonly Regex UrlRegex = new(@"https?://\S+", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private enum State
    {
        Normal,
        InThink,
        InToolCall,
        InCodeBlock
    }

    /// <param name="parseStructuredBlocks">
    /// Whether <c>&lt;think&gt;</c> and <c>&lt;toolcall&gt;</c> are read as structure. True for
    /// model-authored text, where the tags are the model's own. False for text the user
    /// typed or pasted: a pasted llama-server log is full of those tags, and treating them
    /// as structure turns the paste into a collapsed think block - an unclosed tag swallows
    /// everything after it. Code fences stay enabled for both, since a user fencing a
    /// snippet means it.
    /// </param>
    public static List<DisplayMessagePart> ParseContent(string content, bool parseStructuredBlocks = true)
    {
        var parts = new List<DisplayMessagePart>();
        if (string.IsNullOrEmpty(content))
            return parts;

        var state = State.Normal;
        var previousState = State.Normal; // where to return after a code block closes
        var buffer = new StringBuilder(content.Length);
        var codeBlockLanguage = string.Empty;

        int i = 0;
        while (i < content.Length)
        {
            switch (state)
            {
                case State.Normal:
                    if (parseStructuredBlocks && StartsWithAt(content, i, "<think>"))
                    {
                        Emit();
                        state = State.InThink;
                        i += "<think>".Length;
                    }
                    else if (parseStructuredBlocks && StartsWithAt(content, i, "<toolcall>"))
                    {
                        Emit();
                        state = State.InToolCall;
                        i += "<toolcall>".Length;
                    }
                    else if (StartsWithAt(content, i, "```"))
                    {
                        Emit();
                        previousState = State.Normal;
                        state = State.InCodeBlock;
                        i += "```".Length;
                        codeBlockLanguage = ReadLineSuffix(content, ref i);
                    }
                    else
                    {
                        buffer.Append(content[i]);
                        i++;
                    }
                    break;

                case State.InThink:
                    if (StartsWithAt(content, i, "</think>"))
                    {
                        EmitThink();
                        state = State.Normal;
                        i += "</think>".Length;
                    }
                    else
                    {
                        buffer.Append(content[i]);
                        i++;
                    }
                    break;

                case State.InToolCall:
                    if (StartsWithAt(content, i, "</toolcall>"))
                    {
                        EmitToolCall();
                        state = State.Normal;
                        i += "</toolcall>".Length;
                    }
                    else
                    {
                        buffer.Append(content[i]);
                        i++;
                    }
                    break;

                case State.InCodeBlock:
                    if (StartsWithAt(content, i, "```"))
                    {
                        EmitCode(codeBlockLanguage);
                        state = previousState;
                        codeBlockLanguage = string.Empty;
                        i += "```".Length;
                    }
                    else
                    {
                        buffer.Append(content[i]);
                        i++;
                    }
                    break;
            }
        }

        // Flush whatever is still buffered according to the current state.
        // This also handles streaming open tags (e.g. <think> without </think> yet).
        switch (state)
        {
            case State.InThink:
                EmitThink();
                break;
            case State.InToolCall:
                EmitToolCall();
                break;
            case State.InCodeBlock:
                EmitCode(codeBlockLanguage); // unclosed code block (streaming)
                break;
            default:
                Emit();
                break;
        }

        return parts;

        // ---- local helpers (capture buffer / parts / state) ----

        void Emit()
        {
            if (buffer.Length > 0)
            {
                parts.Add(new DisplayMessagePart { Text = buffer.ToString() });
                buffer.Clear();
            }
        }

        void EmitThink()
        {
            if (buffer.Length > 0)
            {
                parts.Add(new DisplayMessagePart { Text = buffer.ToString(), IsThink = true });
                buffer.Clear();
            }
        }

        void EmitToolCall()
        {
            if (buffer.Length > 0)
            {
                parts.Add(new DisplayMessagePart { Text = buffer.ToString(), IsToolCall = true });
                buffer.Clear();
            }
        }

        void EmitCode(string lang)
        {
            // Always emit code blocks even when empty — they serve as delimiters.
            parts.Add(new DisplayMessagePart { Text = buffer.ToString(), IsCode = true, Language = lang });
            buffer.Clear();
        }
    }

    /// <summary>
    /// Case-sensitive prefix match at a specific index without allocating substrings.
    /// </summary>
    private static bool StartsWithAt(string content, int index, string value)
    {
        if (index + value.Length > content.Length)
            return false;

        for (int j = 0; j < value.Length; j++)
        {
            if (content[index + j] != value[j])
                return false;
        }

        return true;
    }

    /// <summary>
    /// Reads characters from <paramref name="i"/> up to the next newline,
    /// trims the result, advances <paramref name="i"/> past any newline,
    /// and returns the language / info suffix.
    /// </summary>
    private static string ReadLineSuffix(string content, ref int i)
    {
        int start = i;
        while (i < content.Length && content[i] != '\n' && content[i] != '\r')
            i++;

        int end = i;

        // Skip the newline sequence
        if (i < content.Length && content[i] == '\r') i++;
        if (i < content.Length && content[i] == '\n') i++;

        return content[start..end].Trim();
    }

    // ---- URL extraction ----

    public static List<string> ExtractUrls(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return [];
        }

        return UrlRegex.Matches(content)
            .Select(match => TrimTrailingPunctuation(match.Value))
            .Where(url => !string.IsNullOrWhiteSpace(url))
            .Distinct()
            .ToList();
    }

    private static string TrimTrailingPunctuation(string value)
    {
        var end = value.Length;
        while (end > 0)
        {
            var c = value[end - 1];
            if (char.IsPunctuation(c) && c is not '/' and not '_' and not '-' and not '=' and not '&' and not '%' and not '#')
            {
                end--;
                continue;
            }

            break;
        }

        return value[..end];
    }
}
