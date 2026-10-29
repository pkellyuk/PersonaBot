using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Automaton.Core.Services;

namespace Automaton.UI.Models;

public partial class ChatMessage : ObservableObject
{
    public enum ChatMessageKind
    {
        User,
        Assistant,
        System,
        Error,
        Tool
    }

    [ObservableProperty]
    private string _role = string.Empty;

    /// <summary>
    /// Sequential message index within a conversation, assigned when messages are built/restored.
    /// -1 means not numbered (e.g., system messages, or messages created during streaming).
    /// </summary>
    [ObservableProperty]
    private int _messageIndex = -1;

    /// <summary>
    /// Total number of messages in the conversation, used for "X of Y" display.
    /// -1 means the total is not known yet.
    /// </summary>
    [ObservableProperty]
    private int _messageIndexTotal = -1;

    /// <summary>
    /// True when <see cref="MessageIndex"/> was estimated from a paged slice of a longer
    /// conversation rather than counted from its start. The estimate depends on how big the
    /// slice was, so the same message gets a different number from a bigger or smaller one,
    /// and the merge must not treat a difference as a different message.
    /// </summary>
    public bool MessageIndexIsApproximate { get; set; }

    /// <summary>
    /// Display text for the message index (e.g. "#42" or "#42 of 755"). Empty when not numbered.
    /// </summary>
    public string MessageIndexDisplay => MessageIndex >= 0
        ? (MessageIndexTotal > 0 ? $"#{MessageIndex} of {MessageIndexTotal}" : $"#{MessageIndex}")
        : string.Empty;

    /// <summary>
    /// True when the message has a valid message index (for visibility bindings).
    /// </summary>
    public bool HasMessageIndex => MessageIndex >= 0;

    /// <summary>
    /// True for a message that exists only in this client's view and is never part of
    /// the conversation transcript - "Conversation cleared", "Generation cancelled.",
    /// queue notices and the like.
    ///
    /// Reconciliation compares the visible list against the transcript the host sends
    /// back, position by position. A notice the host has never heard of occupies a slot
    /// with no counterpart, so every message after it is misaligned, the merge fails,
    /// and the whole transcript is replaced - the "reset" the user sees. Messages marked
    /// here are skipped when aligning, and left alone when merging. See
    /// MainWindowViewModel.Threads.TryApplyRemoteMessagesWithoutReset.
    ///
    /// Defaults to true on <see cref="SystemMessage(string, bool)"/> because almost every
    /// system message in the app is a local notice; the few that are rebuilt from a
    /// transcript pass isLocalOnly: false explicitly.
    /// </summary>
    public bool IsLocalOnly { get; set; }

    private string _content = string.Empty;
    private List<DisplayMessagePart> _messageParts = new();
    private List<string> _links = [];
    private readonly ObservableCollection<ToolActivityEntry> _toolEntries = new();
    private readonly ObservableCollection<SongViewModel> _songs = new();
    private readonly ObservableCollection<GeneratedImageViewModel> _generatedImages = new();
    private readonly StringBuilder _pendingStreamingContent = new();
    private bool _appendParagraphBreakBeforeNextText;
    private bool _showThinking = true;
    private bool _showToolCalls = true;
    private bool _collapseThinking;
    private bool _collapseToolCalls;
    private long _lastStreamingFlushTick;
    private const int StreamingFlushIntervalMs = 250;
    private const int StreamingFlushSizeThreshold = 512;

    // Tool call counting — consecutive tool entries are collapsed into a count block
    // that updates in-place until real (non-tool) content arrives.
    private int _pendingToolCount;
    private int _toolCountContentStartIndex = -1;
    private string _pendingToolOneLiner = string.Empty;
    
    // Async reparsing for streaming to avoid UI lockups.
    private CancellationTokenSource? _reparseCts;
    private int _reparseVersion;
    private long _lastReparseTime;
    private const int MinReparseIntervalMs = 100;

    public string Content
    {
        get => _pendingStreamingContent.Length == 0
            ? _content
            : string.Concat(_content, _pendingStreamingContent.ToString());
        set
        {
            if (Content != value)
            {
                _pendingStreamingContent.Clear();
                _content = value ?? string.Empty;
                ResetPendingToolCount();
                // Immediate reparse for non-streaming (direct content setting)
                ReparseDerivedContentStateImmediate();
            }
        }
    }

    [ObservableProperty]
    private string _backgroundColor = "#252540";

    [ObservableProperty]
    private string _foregroundColor = "#e0e0e0";

    [ObservableProperty]
    private Avalonia.Layout.HorizontalAlignment _horizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left;

    [ObservableProperty]
    private bool _isStreaming = false;

    [ObservableProperty]
    private ChatMessageKind _kind = ChatMessageKind.Assistant;

    [ObservableProperty]
    private bool _isRoleResponse;

    /// <summary>
    /// Parsed message parts (text and code blocks)
    /// </summary>
    public List<DisplayMessagePart> MessageParts => _messageParts;
    public List<string> Links => _links;

    public ObservableCollection<ToolActivityEntry> ToolEntries => _toolEntries;

    /// <summary>
    /// Files the user attached to this message, rendered as chips under the text.
    /// Populated only for outgoing user messages; a reloaded transcript shows the
    /// attachment descriptions the model saw instead, because that is what was persisted.
    /// </summary>
    public List<ChatAttachmentViewModel> Attachments { get; } = new();

    public bool HasAttachments => Attachments.Count > 0;

    /// <summary>
    /// Renders the attachments as full-width images instead of 32px chips.
    ///
    /// Set for tool-produced imagery — a computer-use grid view is only useful if
    /// the operator can actually read the labels on it, which a chip thumbnail does
    /// not allow.
    /// </summary>
    public bool ShowsInlineImages { get; private set; }

    public bool HasInlineImages => ShowsInlineImages && Attachments.Count > 0;

    public bool HasAttachmentChips => !ShowsInlineImages && Attachments.Count > 0;

    public bool HasToolEntries => _toolEntries.Count > 0;

    /// <summary>Songs made by generate_music during this reply, shown as player rows under it.</summary>
    public ObservableCollection<SongViewModel> Songs => _songs;

    public bool HasSongs => _songs.Count > 0;

    /// <summary>Images generate_image made (or image_control showed) during this reply, shown as thumbnails under it.</summary>
    public ObservableCollection<GeneratedImageViewModel> GeneratedImages => _generatedImages;

    public bool HasGeneratedImages => _generatedImages.Count > 0;
    public bool HasLinks => _links.Count > 0;

    partial void OnIsStreamingChanged(bool value)
    {
        if (!value)
        {
            // FlushStreamingContent already calls ReparseDerivedContentState which
            // triggers an async reparse; no need for an extra call here.
            FlushStreamingContent();
        }
    }

    partial void OnMessageIndexChanged(int value)
    {
        OnPropertyChanged(nameof(MessageIndexDisplay));
        OnPropertyChanged(nameof(HasMessageIndex));
    }

    partial void OnMessageIndexTotalChanged(int value)
    {
        OnPropertyChanged(nameof(MessageIndexDisplay));
    }

    public void UpdateMessagePartVisibilitySettings(bool showThinking, bool showToolCalls, bool? collapseThinking = null, bool? collapseToolCalls = null)
    {
        _showThinking = showThinking;
        _showToolCalls = showToolCalls;
        if (collapseThinking.HasValue) _collapseThinking = collapseThinking.Value;
        if (collapseToolCalls.HasValue) _collapseToolCalls = collapseToolCalls.Value;
        ApplyMessagePartVisibilitySettings();
    }

    /// <summary>
    /// Append content (for streaming)
    /// </summary>
    public void AppendContent(string delta)
    {
        if (string.IsNullOrEmpty(delta))
        {
            return;
        }

        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"ChatMessage.AppendContent: content append delta={delta.Length} chars");

        ResetPendingToolCount();

        var prefix = _appendParagraphBreakBeforeNextText && !string.IsNullOrEmpty(_content)
            ? $"{Environment.NewLine}{Environment.NewLine}"
            : string.Empty;

        _appendParagraphBreakBeforeNextText = false;
        Content += prefix + delta;
    }

    public void AppendStreamingContent(string delta)
    {
        if (string.IsNullOrEmpty(delta))
        {
            return;
        }

        ResetPendingToolCount();

        var prefix = _appendParagraphBreakBeforeNextText && !string.IsNullOrEmpty(Content)
            ? $"{Environment.NewLine}{Environment.NewLine}"
            : string.Empty;

        _appendParagraphBreakBeforeNextText = false;
        _pendingStreamingContent.Append(prefix);
        _pendingStreamingContent.Append(delta);

        if (ShouldFlushStreamingContent())
        {
            FlushStreamingContent();
        }
    }

    public void FlushStreamingContent()
    {
        if (_pendingStreamingContent.Length == 0)
        {
            return;
        }

        _content = string.Concat(_content, _pendingStreamingContent.ToString());
        _pendingStreamingContent.Clear();
        _lastStreamingFlushTick = Environment.TickCount64;
        ReparseDerivedContentState();
    }

    public void AppendThinkBlock(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        ResetPendingToolCount();
        AppendStructuredBlock($"<think>{Environment.NewLine}{text.Trim()}{Environment.NewLine}</think>");
    }

    private void AddSongs(IReadOnlyList<string> songPaths)
    {
        if (songPaths == null || songPaths.Count == 0)
        {
            return;
        }

        foreach (var path in songPaths)
        {
            if (_songs.Any(song => string.Equals(song.FilePath, path, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            try
            {
                _songs.Add(new SongViewModel(path));
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogWarning($"ChatMessage.AddSongs: could not show {path} - {ex.GetType().Name}: {ex.Message}");
            }
        }

        OnPropertyChanged(nameof(HasSongs));
    }

    private void AddGeneratedImages(IReadOnlyList<string> imagePaths)
    {
        if (imagePaths == null || imagePaths.Count == 0)
        {
            return;
        }

        foreach (var path in imagePaths)
        {
            if (_generatedImages.Any(image => string.Equals(image.FilePath, path, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            try
            {
                _generatedImages.Add(new GeneratedImageViewModel(path));
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogWarning($"ChatMessage.AddGeneratedImages: could not show {path} - {ex.GetType().Name}: {ex.Message}");
            }
        }

        OnPropertyChanged(nameof(HasGeneratedImages));
    }

    public void AddToolEntry(ToolActivityEntry entry)
    {
        FlushStreamingContent();
        _toolEntries.Add(entry);
        OnPropertyChanged(nameof(ToolEntries));
        OnPropertyChanged(nameof(HasToolEntries));
        AddSongs(entry.SongPaths);
        AddGeneratedImages(entry.ImagePaths);

        _pendingToolCount++;
        if (entry.IsCall)
        {
            _pendingToolOneLiner = BuildToolOneLiner(entry);
        }
        _appendParagraphBreakBeforeNextText = true;

        // Build or update the collapsed count block so the chat shows
        // "[called tool(s): N]" instead of an individual entry per tool call.
        var countBlock = BuildToolCountBlock();

        if (_toolCountContentStartIndex >= 0 && _toolCountContentStartIndex <= _content.Length)
        {
            // Replace the existing count block in-place.
            _content = _content[.._toolCountContentStartIndex] + countBlock;
        }
        else
        {
            if (_toolCountContentStartIndex > _content.Length)
            {
                _pendingToolCount = 1;
                countBlock = BuildToolCountBlock();
            }

            // First tool entry in a batch — record the position and append.
            if (!string.IsNullOrWhiteSpace(_content))
            {
                _content += Environment.NewLine + Environment.NewLine;
            }
            _toolCountContentStartIndex = _content.Length;
            _content += countBlock;
        }

        ReparseDerivedContentState();
    }

    private string BuildToolCountBlock()
    {
        var content = $"[called tool(s): {_pendingToolCount}]";
        if (!string.IsNullOrWhiteSpace(_pendingToolOneLiner))
        {
            content += $"{Environment.NewLine}current: {_pendingToolOneLiner}";
        }

        return $"<toolcall>{content}</toolcall>";
    }

    private static string BuildToolOneLiner(ToolActivityEntry entry)
    {
        var summary = StripToolCallTags(entry.Summary).Trim();
        if (summary.StartsWith("+ Calling:", System.StringComparison.OrdinalIgnoreCase))
        {
            summary = summary["+ Calling:".Length..].Trim();
        }

        summary = summary.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ');
        while (summary.Contains("  "))
        {
            summary = summary.Replace("  ", " ");
        }

        const int maxLength = 120;
        return summary.Length <= maxLength
            ? summary
            : string.Concat(summary.AsSpan(0, maxLength - 1), "...");
    }

    private static string StripToolCallTags(string value)
    {
        return value
            .Replace("<toolcall>", string.Empty, System.StringComparison.OrdinalIgnoreCase)
            .Replace("</toolcall>", string.Empty, System.StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Resets the pending tool count when real (non-tool) content is about to be
    /// appended. The count block already shows the final tally, so we just clear
    /// our tracking state so the next batch starts at 1 again.
    /// </summary>
    private void ResetPendingToolCount()
    {
        _pendingToolCount = 0;
        _toolCountContentStartIndex = -1;
        _pendingToolOneLiner = string.Empty;
    }

    private void AppendStructuredBlock(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        var normalizedText = text.Trim();
        _appendParagraphBreakBeforeNextText = true;

        if (string.IsNullOrWhiteSpace(_content))
        {
            Content = normalizedText;
            return;
        }

        Content += $"{Environment.NewLine}{Environment.NewLine}{normalizedText}";
    }

    private bool ShouldFlushStreamingContent()
    {
        // Always flush if we've accumulated enough content to make UI update worthwhile
        if (_pendingStreamingContent.Length >= StreamingFlushSizeThreshold)
        {
            return true;
        }

        // Do not flush just because a delta contains a newline. Some providers stream
        // line-oriented fragments, and reparsing the growing message on each linefeed
        // gets increasingly expensive as the chat lengthens.
        return Environment.TickCount64 - _lastStreamingFlushTick >= StreamingFlushIntervalMs;
    }

    /// <summary>
    /// Forces an immediate synchronous reparse of the content to update MessageParts synchronously.
    /// Call this after operations that modify _content directly to ensure the UI reflects the
    /// current state before returning (e.g., after ApplyFinalRemoteAssistantContent).
    /// </summary>
    public void ForceSyncReparse()
    {
        var contentCopy = _content;
        _messageParts = MessageParser.ParseContent(contentCopy, ParsesStructuredBlocks);
        _links = MessageParser.ExtractUrls(contentCopy);
        ApplyMessagePartVisibilitySettings();
        OnPropertyChanged(nameof(MessageParts));
        OnPropertyChanged(nameof(Links));
        OnPropertyChanged(nameof(HasLinks));
        _lastReparseTime = Environment.TickCount64;
    }

    /// <summary>
    /// Asynchronous reparse for non-streaming contexts (direct content setting, stream finalization).
    /// Fires Content property change immediately, then parses on a background thread to avoid
    /// blocking the UI when many messages are created in quick succession (e.g. conversation load).
    /// </summary>
    /// <summary>
    /// Whether this message's text should be read for think and tool-call structure. Only
    /// model-authored messages carry those tags meaningfully; in anything the user typed or
    /// pasted they are just characters that happen to look like tags.
    /// </summary>
    private bool ParsesStructuredBlocks => Kind != ChatMessageKind.User;

    private void ReparseDerivedContentStateImmediate()
    {
        _reparseCts?.Cancel();
        _reparseCts = new CancellationTokenSource();
        var token = _reparseCts.Token;
        var reparseVersion = Interlocked.Increment(ref _reparseVersion);

        // Fire Content change immediately so text appears without delay
        OnPropertyChanged(nameof(Content));

        // Parse on background thread to avoid blocking UI
        Task.Run(async () =>
        {
            try
            {
                if (token.IsCancellationRequested)
                    return;

                var contentCopy = _content;
                var parts = MessageParser.ParseContent(contentCopy, ParsesStructuredBlocks);
                var links = MessageParser.ExtractUrls(contentCopy);

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (token.IsCancellationRequested || reparseVersion != Volatile.Read(ref _reparseVersion))
                        return;

                    _messageParts = parts;
                    ApplyMessagePartVisibilitySettings();
                    _links = links;
                    _lastReparseTime = Environment.TickCount64;

                    OnPropertyChanged(nameof(MessageParts));
                    OnPropertyChanged(nameof(Links));
                    OnPropertyChanged(nameof(HasLinks));
                }, DispatcherPriority.Background);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                AutomatonDebug.Log(AutomatonDebug.DEBUG_WARNING, $"ChatMessage reparse failed: {ex.Message}");
            }
        }, token);
    }

    /// <summary>
    /// Called for streaming content flushes - uses async throttling to avoid UI lockups.
    /// The reparse happens off the UI thread and results are posted back.
    /// </summary>
    private void ReparseDerivedContentState()
    {
        // Cancel any pending async reparse
        _reparseCts?.Cancel();
        _reparseCts = new CancellationTokenSource();
        var token = _reparseCts.Token;
        var reparseVersion = Interlocked.Increment(ref _reparseVersion);

        // Throttle reparses: skip if we just reparsed (within MinReparseIntervalMs).
        // Stream completion will go through the else branch below since IsStreaming is false.
        var now = Environment.TickCount64;
        var timeSinceLastReparse = now - _lastReparseTime;

        // If very recent reparse and we're still in streaming mode, skip this one
        if (IsStreaming && timeSinceLastReparse < MinReparseIntervalMs)
        {
            // Still update Content property for immediate visual feedback
            OnPropertyChanged(nameof(Content));
            return;
        }

        // For streaming, use async reparse to avoid blocking UI
        if (IsStreaming)
        {
            Task.Run(async () =>
            {
                try
                {
                    // Small delay to batch rapid updates
                    await Task.Delay(MinReparseIntervalMs / 2, token);

                    if (token.IsCancellationRequested)
                    {
                        return;
                    }

                    // Perform reparse on background thread
                    var contentCopy = _content;
                    var parts = MessageParser.ParseContent(contentCopy, ParsesStructuredBlocks);
                    var links = MessageParser.ExtractUrls(contentCopy);

                    // Post results back to UI thread
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (token.IsCancellationRequested || reparseVersion != Volatile.Read(ref _reparseVersion))
                        {
                            return;
                        }

                        _messageParts = parts;
                        ApplyMessagePartVisibilitySettings();
                        _links = links;
                        _lastReparseTime = Environment.TickCount64;

                        OnPropertyChanged(nameof(Content));
                        OnPropertyChanged(nameof(MessageParts));
                        OnPropertyChanged(nameof(Links));
                        OnPropertyChanged(nameof(HasLinks));
                    }, DispatcherPriority.Background);
                }
                catch (OperationCanceledException)
                {
                }
            }, token);
        }
        else
        {
            // Non-streaming: async reparse (Content fires immediately, parts arrive shortly after)
            ReparseDerivedContentStateImmediate();
        }
    }

    public void RefreshThemeColors()
    {
        if (IsRoleResponse)
        {
            BackgroundColor = ThemeColors.ToHexString(ThemeColors.Warning);
            ForegroundColor = "#1F2937";
            return;
        }

        switch (Kind)
        {
            case ChatMessageKind.User:
                BackgroundColor = ThemeColors.ToHexString(ThemeColors.UserMessageBackground);
                ForegroundColor = ThemeColors.ToHexString(ThemeColors.UserMessageForeground);
                break;
            case ChatMessageKind.Assistant:
                BackgroundColor = ThemeColors.ToHexString(ThemeColors.AssistantMessageBackground);
                ForegroundColor = ThemeColors.ToHexString(ThemeColors.AssistantMessageForeground);
                break;
            case ChatMessageKind.System:
                BackgroundColor = ThemeColors.ToHexString(ThemeColors.SystemMessageBackground);
                ForegroundColor = ThemeColors.ToHexString(ThemeColors.SystemMessageForeground);
                break;
            case ChatMessageKind.Error:
                BackgroundColor = ThemeColors.ToHexString(ThemeColors.ErrorMessageBackground);
                ForegroundColor = ThemeColors.ToHexString(ThemeColors.ErrorMessageForeground);
                break;
            case ChatMessageKind.Tool:
                BackgroundColor = ThemeColors.ToHexString(ThemeColors.ToolMessageBackground);
                ForegroundColor = ThemeColors.ToHexString(ThemeColors.ToolMessageForeground);
                break;
        }
    }

    public static ChatMessage UserMessage(string content, IReadOnlyList<ChatAttachmentViewModel>? attachments = null)
    {
        var message = new ChatMessage
        {
            Role = "You",
            Content = content,
            Kind = ChatMessageKind.User,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right
        };

        if (attachments is { Count: > 0 })
        {
            message.Attachments.AddRange(attachments);
        }

        message.RefreshThemeColors();
        return message;
    }

    public static ChatMessage AssistantMessage(string content)
    {
        var message = new ChatMessage
        {
            Role = "Assistant",
            Content = content,
            Kind = ChatMessageKind.Assistant,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left
        };
        message.RefreshThemeColors();
        return message;
    }

    public static ChatMessage RoleAssistantMessage(string roleName, string content)
    {
        var message = new ChatMessage
        {
            Role = roleName,
            Content = content,
            Kind = ChatMessageKind.Assistant,
            IsRoleResponse = true,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left
        };
        message.RefreshThemeColors();
        return message;
    }

    /// <summary>
    /// A system message. <paramref name="isLocalOnly"/> defaults to true - see
    /// <see cref="IsLocalOnly"/>. Pass false only when the message is being rebuilt from
    /// a conversation transcript, so that reconciliation can still align on it.
    /// </summary>
    public static ChatMessage SystemMessage(string content, bool isLocalOnly = true)
    {
        var message = new ChatMessage
        {
            Role = UiText.SystemRole,
            Content = content,
            Kind = ChatMessageKind.System,
            IsLocalOnly = isLocalOnly,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center
        };
        message.RefreshThemeColors();
        return message;
    }

    /// <summary>
    /// A visible, local-only activity record. Callers deliberately add this to the UI
    /// collection but not the conversation context, so it is never treated as an LLM
    /// prompt or assistant response.
    /// </summary>
    public static ChatMessage LocalRecord(string role, string content)
    {
        var message = new ChatMessage
        {
            Role = role,
            Content = content,
            Kind = ChatMessageKind.System,
            IsLocalOnly = true,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left
        };
        message.RefreshThemeColors();
        return message;
    }

    /// <summary>
    /// An error shown in the chat. It is never part of the conversation transcript, so it is
    /// local-only by default - see <see cref="IsLocalOnly"/>. Pass false for a placeholder that
    /// stands in for the whole conversation ("Timed out loading conversation.") and should be
    /// replaced when the transcript does arrive.
    /// </summary>
    public static ChatMessage ErrorMessage(string content, bool isLocalOnly = true)
    {
        var message = new ChatMessage
        {
            Role = UiText.ErrorRole,
            Content = content,
            Kind = ChatMessageKind.Error,
            IsLocalOnly = isLocalOnly,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left
        };
        message.RefreshThemeColors();
        return message;
    }

    public static ChatMessage ToolMessage(string content)
    {
        var message = new ChatMessage
        {
            Role = UiText.ToolRole,
            Content = content,
            Kind = ChatMessageKind.Tool,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left
        };
        message.RefreshThemeColors();
        return message;
    }

    /// <summary>
    /// An image a tool produced, shown inline.
    ///
    /// Local-only in the same sense as <see cref="LocalRecord"/>: the model receives
    /// the image through its own synthetic user message in the conversation context,
    /// so adding this to the UI collection must not add anything to that context.
    /// </summary>
    public static ChatMessage ToolImageMessage(string toolName, IReadOnlyList<ChatAttachmentViewModel>? attachments)
    {
        if (string.IsNullOrWhiteSpace(toolName))
        {
            throw new ArgumentException("Tool name is required.", nameof(toolName));
        }

        var message = new ChatMessage
        {
            Role = UiText.ToolRole,
            Content = toolName,
            Kind = ChatMessageKind.Tool,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left,
            ShowsInlineImages = true
        };

        if (attachments is { Count: > 0 })
        {
            message.Attachments.AddRange(attachments);
        }

        message.RefreshThemeColors();
        return message;
    }

    public static ChatMessage ToolActivityMessage(ToolActivityEntry entry)
    {
        var message = new ChatMessage
        {
            Role = UiText.ToolRole,
            Content = string.Empty,
            Kind = ChatMessageKind.Tool,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left
        };
        message.AddToolEntry(entry);
        message.RefreshThemeColors();
        return message;
    }

    private void ApplyMessagePartVisibilitySettings()
    {
        for (var i = 0; i < _messageParts.Count; i++)
        {
            var part = _messageParts[i];
            part.UpdateVisibilitySettings(_showThinking, _showToolCalls, _collapseThinking, _collapseToolCalls);
            part.CollapseWhenWhitespaceOnly = ShouldCollapseWhitespacePart(i);
            part.TrimLeadingWhitespace = ShouldTrimLeadingWhitespace(i);
            part.TrimTrailingWhitespace = ShouldTrimTrailingWhitespace(i);
        }
    }

    private bool ShouldCollapseWhitespacePart(int index)
    {
        var part = _messageParts[index];
        // The parser creates a normal-text part for everything between structured
        // blocks.  A run of newlines between </think> and <toolcall>, for example,
        // otherwise becomes a large empty selectable surface.  It is only a parser
        // separator, never message content, so it should not consume vertical space
        // regardless of whether the neighbouring blocks are visible.
        return !part.IsCode
            && !part.IsThink
            && !part.IsToolCall
            && string.IsNullOrWhiteSpace(part.Text);
    }

    private bool ShouldTrimLeadingWhitespace(int index)
    {
        var part = _messageParts[index];
        if (part.IsCode || part.IsThink || part.IsToolCall || string.IsNullOrEmpty(part.Text))
        {
            return false;
        }

        return HasHiddenStructuredPartBefore(index);
    }

    private bool ShouldTrimTrailingWhitespace(int index)
    {
        var part = _messageParts[index];
        if (part.IsCode || part.IsThink || part.IsToolCall || string.IsNullOrEmpty(part.Text))
        {
            return false;
        }

        return HasHiddenStructuredPartAfter(index);
    }

    private bool HasHiddenStructuredPartBefore(int index)
    {
        for (var i = index - 1; i >= 0; i--)
        {
            var candidate = _messageParts[i];
            if (candidate.IsCode)
            {
                return false;
            }

            if (candidate.IsThink || candidate.IsToolCall)
            {
                return IsHiddenStructuredPart(candidate);
            }

            if (!string.IsNullOrWhiteSpace(candidate.Text))
            {
                return false;
            }
        }

        return false;
    }

    private bool HasHiddenStructuredPartAfter(int index)
    {
        for (var i = index + 1; i < _messageParts.Count; i++)
        {
            var candidate = _messageParts[i];
            if (candidate.IsCode)
            {
                return false;
            }

            if (candidate.IsThink || candidate.IsToolCall)
            {
                return IsHiddenStructuredPart(candidate);
            }

            if (!string.IsNullOrWhiteSpace(candidate.Text))
            {
                return false;
            }
        }

        return false;
    }

    private bool IsHiddenStructuredPart(DisplayMessagePart candidate)
    {
        return (candidate.IsThink && !_showThinking) || (candidate.IsToolCall && !_showToolCalls);
    }
}
