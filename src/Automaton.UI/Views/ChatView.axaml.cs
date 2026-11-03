using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Platform;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Automaton.Core.Services;
using Automaton.UI.Models;
using Automaton.UI.Services;
using Automaton.UI.ViewModels;
using Automaton.UI.Views;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Text;

namespace Automaton.UI.Views;

public partial class ChatView : UserControl
{
    public static readonly StyledProperty<bool> UseCompactComposerProperty =
        AvaloniaProperty.Register<ChatView, bool>(nameof(UseCompactComposer));

    public static readonly StyledProperty<bool> IsCompactComposerOptionsOpenProperty =
        AvaloniaProperty.Register<ChatView, bool>(nameof(IsCompactComposerOptionsOpen));

    public static readonly StyledProperty<double> ChatDirectorPanelWidthProperty =
        AvaloniaProperty.Register<ChatView, double>(nameof(ChatDirectorPanelWidth), 370);

    public static readonly StyledProperty<Thickness> ChatDirectorPanelMarginProperty =
        AvaloniaProperty.Register<ChatView, Thickness>(nameof(ChatDirectorPanelMargin), new Thickness(0, 76, 18, 0));

    public static readonly StyledProperty<HorizontalAlignment> ChatDirectorPanelHorizontalAlignmentProperty =
        AvaloniaProperty.Register<ChatView, HorizontalAlignment>(nameof(ChatDirectorPanelHorizontalAlignment), HorizontalAlignment.Right);

    private IInputPane? _inputPane;
    private MainWindowViewModel? _subscribedViewModel;
    private TranscriptScrollController? _scrollController;
    private ObservableCollection<ChatMessage>? _scrollMessages;
    private readonly HashSet<ChatMessage> _scrollMessageSubscriptions = new();
    private long _lastSendButtonPointerPressTick;
    private readonly TranslateTransform _chatDirectorBubbleTranslateTransform = new();
    private Point _chatDirectorBubbleDragStart;
    private double _chatDirectorBubbleStartX;
    private double _chatDirectorBubbleStartY;
    private double _chatDirectorBubbleOffsetX;
    private double _chatDirectorBubbleOffsetY;
    private bool _isDraggingChatDirectorBubble;
    private IPointer? _chatDirectorBubblePointer;
    private MainWindowViewModel? ViewModel => DataContext as MainWindowViewModel;

    public bool UseCompactComposer
    {
        get => GetValue(UseCompactComposerProperty);
        set => SetValue(UseCompactComposerProperty, value);
    }

    /// <summary>
    /// Keeps the phone composer short by default. The secondary chat-mode controls
    /// are revealed from the compact action row when the user needs them.
    /// </summary>
    public bool IsCompactComposerOptionsOpen
    {
        get => GetValue(IsCompactComposerOptionsOpenProperty);
        set => SetValue(IsCompactComposerOptionsOpenProperty, value);
    }

    public double ChatDirectorPanelWidth
    {
        get => GetValue(ChatDirectorPanelWidthProperty);
        set => SetValue(ChatDirectorPanelWidthProperty, value);
    }

    public Thickness ChatDirectorPanelMargin
    {
        get => GetValue(ChatDirectorPanelMarginProperty);
        set => SetValue(ChatDirectorPanelMarginProperty, value);
    }

    public HorizontalAlignment ChatDirectorPanelHorizontalAlignment
    {
        get => GetValue(ChatDirectorPanelHorizontalAlignmentProperty);
        set => SetValue(ChatDirectorPanelHorizontalAlignmentProperty, value);
    }

    static ChatView()
    {
        UseCompactComposerProperty.Changed.AddClassHandler<ChatView>((control, _) => control.UpdateChatDirectorPanelLayout());
    }

    public ChatView()
    {
        InitializeComponent();
        UpdateChatDirectorPanelLayout();
        ChatDirectorBubble.RenderTransform = _chatDirectorBubbleTranslateTransform;
        ChatDirectorBubble.AddHandler(
            InputElement.PointerPressedEvent,
            OnChatDirectorBubblePointerPressed,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        ChatDirectorBubble.AddHandler(
            InputElement.PointerMovedEvent,
            OnChatDirectorBubblePointerMoved,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        ChatDirectorBubble.AddHandler(
            InputElement.PointerReleasedEvent,
            OnChatDirectorBubblePointerReleased,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        ChatDirectorBubble.AddHandler(
            InputElement.PointerCaptureLostEvent,
            OnChatDirectorBubblePointerCaptureLost,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        ChatDirectorBubble.PropertyChanged += OnChatDirectorBubblePropertyChanged;
        RunRolesFlyoutPanel.AddHandler(Button.ClickEvent, OnRunRolesFlyoutButtonClick);
        SizeChanged += (_, _) => ApplyChatDirectorBubbleOffset();

        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnChatDragOver);
        AddHandler(DragDrop.DropEvent, OnChatDrop);

        // Tunnel, so Ctrl+wheel is consumed before the ScrollViewer scrolls. See
        // OnConversationPointerWheelChanged.
        AddHandler(
            InputElement.PointerWheelChangedEvent,
            OnConversationPointerWheelChanged,
            RoutingStrategies.Tunnel);

        // Tunnel for the same reason: TextBox implements Ctrl+V as a class handler, which
        // runs before any instance handler on that TextBox and marks the event handled -
        // so a bubbling handler is never invoked at all. See OnComposerPreviewKeyDown.
        AddHandler(
            InputElement.KeyDownEvent,
            OnComposerPreviewKeyDown,
            RoutingStrategies.Tunnel);

        AttachedToVisualTree += OnAttachedToVisualTree;
        DetachedFromVisualTree += OnDetachedFromVisualTree;
        DataContextChanged += OnDataContextChanged;
    }

    private void UpdateChatDirectorPanelLayout()
    {
        if (UseCompactComposer)
        {
            // The desktop drawer is 370 dp wide. On a 320 dp handset that begins
            // off-screen, so the whole Director surface must become a bounded sheet.
            ChatDirectorPanelWidth = double.NaN;
            ChatDirectorPanelMargin = new Thickness(8, 76, 8, 8);
            ChatDirectorPanelHorizontalAlignment = HorizontalAlignment.Stretch;
            return;
        }

        ChatDirectorPanelWidth = 370;
        ChatDirectorPanelMargin = new Thickness(0, 76, 18, 0);
        ChatDirectorPanelHorizontalAlignment = HorizontalAlignment.Right;
    }

    // The Director trigger can be dragged anywhere over the chat, and stays where it was
    // left in every chat. An open Director panel replaces the trigger entirely, so there
    // is no drag behaviour in the expanded state.
    private void OnChatDirectorBubblePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (ViewModel?.IsChatDirectorPanelOpen == true)
        {
            return;
        }

        // Only the left button or a finger drags or taps; the right button opens the menu.
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        // The hide button sits inside the bubble and handles its own press.
        if ((e.Source as Visual)?.GetSelfAndVisualAncestors().Contains(ChatDirectorBubbleHide) == true)
        {
            return;
        }

        _chatDirectorBubbleDragStart = e.GetPosition(this);
        _chatDirectorBubbleStartX = _chatDirectorBubbleTranslateTransform.X;
        _chatDirectorBubbleStartY = _chatDirectorBubbleTranslateTransform.Y;
        _isDraggingChatDirectorBubble = false;
        _chatDirectorBubblePointer = e.Pointer;
    }

    private void OnChatDirectorBubblePointerMoved(object? sender, PointerEventArgs e)
    {
        if (ViewModel?.IsChatDirectorPanelOpen == true ||
            !ReferenceEquals(e.Pointer, _chatDirectorBubblePointer))
        {
            return;
        }

        var current = e.GetPosition(this);
        var deltaX = current.X - _chatDirectorBubbleDragStart.X;
        var deltaY = current.Y - _chatDirectorBubbleDragStart.Y;

        if (!_isDraggingChatDirectorBubble && Math.Abs(deltaX) < 12 && Math.Abs(deltaY) < 12)
        {
            return;
        }

        _isDraggingChatDirectorBubble = true;
        _chatDirectorBubbleOffsetX = _chatDirectorBubbleStartX + deltaX;
        _chatDirectorBubbleOffsetY = _chatDirectorBubbleStartY + deltaY;
        ApplyChatDirectorBubbleOffset();
        e.Handled = true;
    }

    /// <summary>
    /// Places the bubble at its offset, kept inside the chat. The offset itself is left as it
    /// was, so a window narrowed for a moment hands the bubble back when it widens again.
    /// </summary>
    private void ApplyChatDirectorBubbleOffset()
    {
        // A hidden bubble has empty bounds, and clamping against those would lose its place.
        if (!ChatDirectorBubble.IsVisible || ChatDirectorBubble.Bounds.Width <= 0)
        {
            return;
        }

        var minX = -ChatDirectorBubble.Bounds.X;
        var maxX = Math.Max(minX, Bounds.Width - ChatDirectorBubble.Bounds.X - ChatDirectorBubble.Bounds.Width);
        var minY = -ChatDirectorBubble.Bounds.Y;
        var maxY = Math.Max(minY, Bounds.Height - ChatDirectorBubble.Bounds.Y - ChatDirectorBubble.Bounds.Height);
        _chatDirectorBubbleTranslateTransform.X = Math.Clamp(_chatDirectorBubbleOffsetX, minX, maxX);
        _chatDirectorBubbleTranslateTransform.Y = Math.Clamp(_chatDirectorBubbleOffsetY, minY, maxY);
    }

    private void OnChatDirectorBubblePropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == BoundsProperty)
        {
            ApplyChatDirectorBubbleOffset();
        }
    }

    private void RestoreChatDirectorBubbleOffset()
    {
        if (ViewModel == null)
        {
            return;
        }

        (_chatDirectorBubbleOffsetX, _chatDirectorBubbleOffsetY) = ViewModel.LoadChatDirectorBubbleOffset();
        ApplyChatDirectorBubbleOffset();
    }

    private void FinishChatDirectorBubbleDrag()
    {
        if (!_isDraggingChatDirectorBubble)
        {
            return;
        }

        _isDraggingChatDirectorBubble = false;
        ViewModel?.SaveChatDirectorBubbleOffset(_chatDirectorBubbleTranslateTransform.X, _chatDirectorBubbleTranslateTransform.Y);
    }

    private void OnRunRolesFlyoutOpening(object? sender, EventArgs e)
    {
        ViewModel?.RefreshRunnableRoles();
    }

    /// <summary>A role picked from the menu has started; the menu has done its job.</summary>
    private void OnRunRolesFlyoutButtonClick(object? sender, RoutedEventArgs e)
    {
        RunRolesButton.Flyout?.Hide();
    }

    private void OnResetChatDirectorBubbleClick(object? sender, RoutedEventArgs e)
    {
        AutomatonDebug.Log("[ChatDirectorBubble] OnResetChatDirectorBubbleClick: back to the default corner");
        _chatDirectorBubbleOffsetX = 0;
        _chatDirectorBubbleOffsetY = 0;
        ApplyChatDirectorBubbleOffset();
        ViewModel?.SaveChatDirectorBubbleOffset(0, 0);
    }

    private void OnChatDirectorBubblePointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!ReferenceEquals(e.Pointer, _chatDirectorBubblePointer))
        {
            return;
        }

        if (!_isDraggingChatDirectorBubble)
        {
            // The Android button may retain the touch capture while it is being
            // dragged. Execute a genuine tap here so opening the panel stays
            // reliable after adding the drag affordance.
            ViewModel?.ToggleChatDirectorVoiceCommand.Execute(null);
        }

        e.Handled = true;
        FinishChatDirectorBubbleDrag();
        _chatDirectorBubblePointer = null;

        // Handling the release keeps it from the button, which would otherwise stay pressed.
        e.Pointer.Capture(null);
    }

    private void OnChatDirectorBubblePointerCaptureLost(object? sender, PointerEventArgs e)
    {
        FinishChatDirectorBubbleDrag();
        _chatDirectorBubblePointer = null;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_subscribedViewModel != null)
        {
            _subscribedViewModel.ProcessingCompleted -= OnProcessingCompleted;
            _subscribedViewModel.RequestScrollToBottom -= OnRequestScrollToBottom;
            _subscribedViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        }

        _subscribedViewModel = ViewModel;
        AttachScrollMessages();
        if (DataContext is MainWindowViewModel newViewModel)
        {
            newViewModel.ProcessingCompleted += OnProcessingCompleted;
            newViewModel.RequestScrollToBottom += OnRequestScrollToBottom;
            newViewModel.PropertyChanged += OnViewModelPropertyChanged;
        }

        RestoreChatDirectorBubbleOffset();
        RestoreScrollPositionForCurrentSession();
    }

    private void AttachScrollMessages()
    {
        if (_scrollMessages != null)
        {
            _scrollMessages.CollectionChanged -= OnScrollMessagesChanged;
        }

        DetachScrollMessageSubscriptions();
        _scrollMessages = ViewModel?.Messages;
        if (_scrollMessages != null)
        {
            _scrollMessages.CollectionChanged += OnScrollMessagesChanged;
            SubscribeScrollMessages();
        }
    }

    private void DetachScrollMessageSubscriptions()
    {
        foreach (var message in _scrollMessageSubscriptions)
        {
            message.PropertyChanged -= OnScrollMessageChanged;
        }

        _scrollMessageSubscriptions.Clear();
    }

    private void SubscribeScrollMessages()
    {
        if (_scrollMessages == null)
        {
            return;
        }

        foreach (var message in _scrollMessages)
        {
            if (_scrollMessageSubscriptions.Add(message))
            {
                message.PropertyChanged += OnScrollMessageChanged;
            }
        }
    }

    private void OnScrollMessagesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            DetachScrollMessageSubscriptions();
        }
        else if (e.OldItems != null)
        {
            foreach (ChatMessage message in e.OldItems)
            {
                message.PropertyChanged -= OnScrollMessageChanged;
                _scrollMessageSubscriptions.Remove(message);
            }
        }

        SubscribeScrollMessages();
        _scrollController?.RequestFollow();
    }

    private void OnScrollMessageChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (ReferenceEquals(sender, _scrollMessages?.LastOrDefault())
            && (e.PropertyName is nameof(ChatMessage.MessageParts) or nameof(ChatMessage.HasAttachments)
                or nameof(ChatMessage.HasGeneratedImages) or nameof(ChatMessage.HasSongs)))
        {
            _scrollController?.RequestFollow();
        }
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MainWindowViewModel.Messages))
        {
            return;
        }

        AttachScrollMessages();
        RestoreScrollPositionForCurrentSession();
    }

    private void OnProcessingCompleted(object? sender, EventArgs e)
    {
        // Focus the appropriate input TextBox after LLM response completes
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            FocusInputTextBox();
        });
    }

    private void FocusInputTextBox()
    {
        if (UseCompactComposer)
        {
            CompactInputTextBox?.Focus();
        }
        else
        {
            InputTextBox?.Focus();
        }
    }

    public void ScrollToBottom()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(ScrollToBottom);
            return;
        }

        if (ViewModel?.IsAtBottom == true && _scrollController?.FollowTail == false)
        {
            _scrollController.Follow();
        }
        else
        {
            _scrollController?.RequestFollow();
        }
    }

    private void OnRequestScrollToBottom(object? sender, EventArgs e)
    {
        ScrollToBottom();
    }

    private void RestoreScrollPositionForCurrentSession()
    {
        var viewModel = ViewModel;
        if (viewModel == null)
        {
            return;
        }

        _scrollController?.Restore(viewModel.IsAtBottom, viewModel.CurrentSessionScrollOffsetY);
    }

    /// <summary>
    /// Ctrl+wheel zooms the transcript text instead of scrolling it.
    ///
    /// Registered on the TUNNELLING pass, which is the whole point: ScrollViewer scrolls
    /// from a class handler on the bubbling pass, and a class handler runs before any
    /// instance handler on the same element. Handling this on the way down is the only
    /// way to consume the event before the scroll happens - on the way up the transcript
    /// has already moved and marking it handled achieves nothing.
    /// </summary>
    private void OnConversationPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (!e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            return;
        }

        // Sign, not magnitude. A high-resolution wheel or precision touchpad reports
        // fractions of a notch, and feeding those straight into the scale gives steps
        // too small to see - which reads as the zoom being broken in one direction.
        ViewModel?.AdjustChatFontScale(Math.Sign(e.Delta.Y));
        e.Handled = true;
    }

    private void OnScrollDownButtonClick(object? sender, RoutedEventArgs e)
    {
        _scrollController?.Follow();
    }

    private void OnScrollUpButtonClick(object? sender, RoutedEventArgs e)
    {
        _scrollController?.Restore(false, 0);
    }

    private void OnInputGotFocus(object? sender, RoutedEventArgs e)
    {
        if (ViewModel?.IsAtBottom == true)
        {
            ScrollToBottom();
        }
    }

    private async void OnLinkClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Avalonia.Controls.Button button || button.CommandParameter is not string rawUrl)
        {
            return;
        }

        await LaunchUrlAsync(rawUrl);
    }

    private async void OnOpenLinksClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.CommandParameter is not ChatMessage message || !message.HasLinks)
        {
            return;
        }

        if (message.Links.Count == 1)
        {
            await LaunchUrlAsync(message.Links[0]);
            return;
        }

        var contextMenu = new ContextMenu
        {
            ItemsSource = BuildLinkMenuItems(message.Links)
        };
        contextMenu.Open(button);
    }

    private void OnOpenToolCallsClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.CommandParameter is not ChatMessage message || !message.HasToolEntries)
        {
            return;
        }

        var owner = TopLevel.GetTopLevel(this) as Window;
        if (owner != null)
        {
            // Desktop: open a separate window
            var window = ToolCallsPopupWindow.Create(message);
            window.Show(owner);
            return;
        }

        // Android / single-window fallback: use overlay
        ViewModel?.OpenToolCallsOverlay(message);
    }

    private void OnNetButtonClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel == null)
        {
            return;
        }

        var owner = TopLevel.GetTopLevel(this) as Window;
        if (owner != null)
        {
            // Desktop: open a separate window
            var window = NetQueueWindow.Create(ViewModel);
            window.Show(owner);
            return;
        }

        // Android / single-window fallback: use overlay
        ViewModel.OpenNetQueueOverlay();
    }

    private static SyslogWindow? _syslogWindow = null;

    private void OnSyslogButtonClick(object? sender, RoutedEventArgs e)
    {
        var owner = TopLevel.GetTopLevel(this) as Window;
        if (owner == null)
        {
            ViewModel?.OpenSyslogOverlay();
            return;
        }

        if (_syslogWindow == null || !_syslogWindow.IsVisible)
        {
            _syslogWindow = new SyslogWindow();
            _syslogWindow.Closed += (s, args) =>
            {
                Core.Services.AutomatonDebug.LogWritten -= _syslogWindow!.AppendLog;
                _syslogWindow = null;
            };
            
            Core.Services.AutomatonDebug.LogWritten += _syslogWindow.AppendLog;
            
            _syslogWindow.Show();
        }
        else
        {
            // Window already open, bring to front
            _syslogWindow.Focus();
        }
    }

    private void OnSyslogOverlayCloseClick(object? sender, RoutedEventArgs e)
    {
        ViewModel?.CloseSyslogOverlay();
    }

    private void OnSyslogOverlayClearClick(object? sender, RoutedEventArgs e)
    {
        ViewModel?.ClearSyslogOverlay();
    }

    private void OnSyslogOverlayWrapClick(object? sender, RoutedEventArgs e)
    {
        ViewModel?.ToggleSyslogOverlayWrap();
    }

    private void OnLoadOlderMessagesPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (ViewModel == null)
        {
            return;
        }

        ViewModel.LoadOlderMessagesCommand.Execute(null);
    }

    private async void OnCopyMessageClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.CommandParameter is not ChatMessage message)
        {
            return;
        }

        var text = BuildClipboardText(message);
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard != null)
        {
            ClipboardExtensions.SetTextAsync(clipboard, text);
        }
    }

    private void OnCopyCodeBlockClick(object? sender, RoutedEventArgs e)
    {
        Automaton.Core.Services.AutomatonDebug.Log("ChatView.OnCopyCodeBlockClick: Entry");

        if (sender is not Button button)
        {
            Automaton.Core.Services.AutomatonDebug.Log("ChatView.OnCopyCodeBlockClick: Exiting - sender is not Button");
            return;
        }

        if (button.CommandParameter is not DisplayMessagePart part)
        {
            Automaton.Core.Services.AutomatonDebug.Log("ChatView.OnCopyCodeBlockClick: Exiting - CommandParameter is not DisplayMessagePart");
            return;
        }

        var text = part.Text;
        if (string.IsNullOrEmpty(text))
        {
            Automaton.Core.Services.AutomatonDebug.Log("ChatView.OnCopyCodeBlockClick: Exiting - code text is empty");
            return;
        }

        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard == null)
        {
            Automaton.Core.Services.AutomatonDebug.Log("ChatView.OnCopyCodeBlockClick: Exiting - clipboard unavailable");
            return;
        }

        ClipboardExtensions.SetTextAsync(clipboard, text);
        Automaton.Core.Services.AutomatonDebug.Log($"ChatView.OnCopyCodeBlockClick: Exiting - copied {text.Length} chars");
    }

    private void OnInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is not TextBox textBox) return;

        var viewModel = ViewModel;
        if (viewModel == null) return;

        if (e.Key == Key.Enter)
        {
            if (e.KeyModifiers == KeyModifiers.Control || !viewModel.IsMultiline)
            {
                viewModel.SendMessageCommand.Execute(null);
                textBox.Clear();
            }
        }
        else if (e.Key == Key.S && e.KeyModifiers.HasFlag(KeyModifiers.Control) && viewModel.IsMultiline)
        {
            // Multiline mode hands Enter to the text, so sending needs a key of its own.
            // Only bound here: in single-line mode Enter already sends, and a second way
            // to do the same thing is just a key that can be pressed by accident.
            // Handled so the keypress stops here rather than reaching anything upstream.
            Automaton.Core.Services.AutomatonDebug.Log(
                $"ChatView.OnInputKeyDown: Ctrl+S send in multiline mode, length={textBox.Text?.Length ?? 0}");
            viewModel.SendMessageCommand.Execute(null);
            textBox.Clear();
            e.Handled = true;
            Automaton.Core.Services.AutomatonDebug.Log("ChatView.OnInputKeyDown: Exiting - Ctrl+S send dispatched");
        }
        else if (e.Key == Key.Up)
        {
            // Step back through this chat's input history. In single-line mode Up has
            // no caret role, so it always navigates. In multiline mode it must not
            // hijack caret movement, so it only engages when the caret is at the very
            // start of the text - or we are already stepping, in which case further
            // up-presses keep walking back into history.
            if (!viewModel.IsMultiline || viewModel.IsNavigatingInputHistory || textBox.SelectionStart <= 0)
            {
                viewModel.NavigateInputHistory(-1);
                e.Handled = true;
            }
        }
        else if (e.Key == Key.Down && viewModel.IsNavigatingInputHistory)
        {
            // Only while stepping: otherwise Down must keep moving the caret in
            // multiline text.
            viewModel.NavigateInputHistory(1);
            e.Handled = true;
        }
    }

    /// <summary>
    /// Intercepts Ctrl+V in the composer on the way down the tree, before TextBox's own
    /// paste can consume it.
    ///
    /// Restricted to the two composer text boxes on purpose: Ctrl+V anywhere else in the
    /// chat view (a code block, the Director transcript) should still paste normally.
    /// </summary>
    private void OnComposerPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Tab && e.KeyModifiers == KeyModifiers.None)
        {
            AcceptReplySuggestionOnTab(e);
            return;
        }

        if (e.Key != Key.V || !e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            return;
        }

        if (e.Source is not TextBox textBox ||
            (!ReferenceEquals(textBox, InputTextBox) && !ReferenceEquals(textBox, CompactInputTextBox)))
        {
            return;
        }

        var viewModel = ViewModel;
        if (viewModel == null)
        {
            return;
        }

        AutomatonDebug.LogInfo("[ChatView] Ctrl+V intercepted on the composer");

        // Handled here, then finished asynchronously. Working out whether the clipboard
        // holds an image needs an await, and the built-in paste would have already run by
        // the time that completed - so it must never be allowed to start.
        e.Handled = true;
        _ = PasteIntoComposerAsync(textBox, viewModel);
    }

    /// <summary>
    /// Tab in the empty composer takes the suggested next reply (SUGGESTREPLY.md) into the box
    /// without sending it. Handled on the way down, because focus navigation would otherwise
    /// take Tab first. With no suggestion showing, Tab is left alone and moves focus as before.
    /// </summary>
    private void AcceptReplySuggestionOnTab(KeyEventArgs e)
    {
        if (e.Source is not TextBox textBox ||
            (!ReferenceEquals(textBox, InputTextBox) && !ReferenceEquals(textBox, CompactInputTextBox)))
        {
            return;
        }

        var viewModel = ViewModel;
        if (viewModel == null || !viewModel.HasReplySuggestion)
        {
            return;
        }

        if (!viewModel.TryAcceptReplySuggestion())
        {
            return;
        }

        e.Handled = true;
        textBox.CaretIndex = textBox.Text?.Length ?? 0;
        AutomatonDebug.Log($"[ReplySuggestion] ChatView.AcceptReplySuggestionOnTab: suggestion placed in the composer, caret={textBox.CaretIndex}");
    }

    /// <summary>
    /// Full replacement for the composer's paste.
    ///
    /// Image first, then files, then text - an image copied from a browser or a snipping
    /// tool usually also puts an HTML or text flavour on the clipboard, and pasting that
    /// markup instead of the picture is never what was meant.
    /// </summary>
    private async System.Threading.Tasks.Task PasteIntoComposerAsync(TextBox textBox, MainWindowViewModel viewModel)
    {
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard == null)
        {
            AutomatonDebug.LogWarning("ChatView.PasteIntoComposerAsync: no clipboard available");
            return;
        }

        try
        {
            using var transfer = await clipboard.TryGetDataAsync();
            if (transfer == null)
            {
                AutomatonDebug.LogWarning("ChatView.PasteIntoComposerAsync: clipboard returned no data");
                return;
            }

            AutomatonDebug.LogInfo(
                $"ChatView.PasteIntoComposerAsync: formats=[{string.Join(", ", transfer.Formats)}]");

            if (transfer.Contains(DataFormat.Bitmap))
            {
                var bitmap = await transfer.TryGetBitmapAsync();
                if (bitmap != null)
                {
                    using (bitmap)
                    {
                        using var stream = new System.IO.MemoryStream();
                        bitmap.Save(stream);
                        var name = $"pasted-{DateTime.Now:yyyyMMdd-HHmmss}.png";
                        await viewModel.AddAttachmentFromBytesAsync(name, stream.ToArray());
                    }
                    return;
                }
            }

            if (transfer.Contains(DataFormat.File))
            {
                var files = await transfer.TryGetFilesAsync();
                var paths = ToLocalPaths(files);
                if (paths.Count > 0)
                {
                    await viewModel.AddAttachmentsFromPathsAsync(paths);
                    return;
                }
            }

            var text = await transfer.TryGetTextAsync();
            if (!string.IsNullOrEmpty(text))
            {
                InsertIntoTextBox(textBox, text);
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"ChatView.PasteIntoComposerAsync: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Replaces the selection, or inserts at the caret when there is none - what the
    /// TextBox's own paste would have done, since we suppressed it.
    /// </summary>
    private static void InsertIntoTextBox(TextBox textBox, string text)
    {
        var current = textBox.Text ?? string.Empty;
        var start = Math.Clamp(Math.Min(textBox.SelectionStart, textBox.SelectionEnd), 0, current.Length);
        var end = Math.Clamp(Math.Max(textBox.SelectionStart, textBox.SelectionEnd), 0, current.Length);

        textBox.Text = current[..start] + text + current[end..];
        textBox.CaretIndex = start + text.Length;
        textBox.SelectionStart = textBox.CaretIndex;
        textBox.SelectionEnd = textBox.CaretIndex;
    }

    private static List<string> ToLocalPaths(IEnumerable<Avalonia.Platform.Storage.IStorageItem?>? items)
    {
        if (items == null)
        {
            return [];
        }

        return items
            .Where(item => item != null)
            .Select(item => item!.TryGetLocalPath())
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => path!)
            .ToList();
    }

    /// <summary>
    /// Files dropped anywhere on the chat view are staged as attachments. The whole view
    /// is the target rather than the text box alone: the box is a small strip at the
    /// bottom, and aiming for it is fussy enough that dropping just fails silently.
    /// </summary>
    private void OnChatDragOver(object? sender, DragEventArgs e)
    {
        var accepted = e.DataTransfer.Contains(DataFormat.File);
        e.DragEffects = accepted ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnChatDrop(object? sender, DragEventArgs e)
    {
        e.Handled = true;

        var viewModel = ViewModel;
        if (viewModel == null || !e.DataTransfer.Contains(DataFormat.File))
        {
            return;
        }

        try
        {
            var paths = ToLocalPaths(e.DataTransfer.TryGetFiles());
            AutomatonDebug.LogInfo($"ChatView.OnChatDrop: {paths.Count} file(s) dropped");
            if (paths.Count > 0)
            {
                await viewModel.AddAttachmentsFromPathsAsync(paths);
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"ChatView.OnChatDrop: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void OnSendButtonPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        var point = e.GetCurrentPoint(sender as Control ?? this);
        if (point.Pointer.Type == PointerType.Mouse && !point.Properties.IsLeftButtonPressed)
        {
            return;
        }

        _lastSendButtonPointerPressTick = Environment.TickCount64;
        ExecuteSendFromComposer();
        e.Handled = true;
    }

    private void OnSendButtonClick(object? sender, RoutedEventArgs e)
    {
        if (Environment.TickCount64 - _lastSendButtonPointerPressTick < 500)
        {
            e.Handled = true;
            return;
        }

        ExecuteSendFromComposer();
    }

    private void ExecuteSendFromComposer()
    {
        var viewModel = ViewModel;
        if (viewModel == null)
        {
            return;
        }

        var inputTextBox = UseCompactComposer ? CompactInputTextBox : InputTextBox;
        viewModel.InputText = inputTextBox?.Text ?? viewModel.InputText;

        if (!viewModel.SendMessageCommand.CanExecute(null))
        {
            return;
        }

        viewModel.SendMessageCommand.Execute(null);
    }

    private void OnAttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        _scrollController ??= new TranscriptScrollController(ConversationScroller,
            (offset, bottom, top, downArrow, upArrow) =>
                ViewModel?.UpdateCurrentSessionScrollState(offset, bottom, top, downArrow, upArrow));
        OnDataContextChanged(this, EventArgs.Empty);
        // The Android host supplies UseCompactComposer from its parent XAML. That
        // value is guaranteed to be settled once this control is attached, which
        // keeps the Director sheet in sync even when the host applies it after
        // construction.
        UpdateChatDirectorPanelLayout();

        Console.WriteLine("[ChatView] OnAttachedToVisualTree");

        var vm = ViewModel;
        if (vm != null)
        {
            Console.WriteLine($"[ChatView] ViewModel attached, Messages count: {vm.Messages.Count}");
        }

        if (Avalonia.Application.Current is { } app)
        {
            app.ActualThemeVariantChanged += OnActualThemeVariantChanged;
        }

        RefreshMessageThemeColors();

        var inputPane = TopLevel.GetTopLevel(this)?.PlatformImpl?.TryGetFeature<IInputPane>();
        if (inputPane == null)
        {
            return;
        }

        _inputPane = inputPane;
        _inputPane.StateChanged += OnInputPaneStateChanged;
        ApplyInputPaneInset(_inputPane);
    }

    private void OnDetachedFromVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (_scrollMessages != null)
        {
            _scrollMessages.CollectionChanged -= OnScrollMessagesChanged;
            _scrollMessages = null;
        }
        DetachScrollMessageSubscriptions();
        _scrollController?.Dispose();
        _scrollController = null;
        if (_subscribedViewModel != null)
        {
            _subscribedViewModel.ProcessingCompleted -= OnProcessingCompleted;
            _subscribedViewModel.RequestScrollToBottom -= OnRequestScrollToBottom;
            _subscribedViewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _subscribedViewModel = null;
        }

        if (Avalonia.Application.Current is { } app)
        {
            app.ActualThemeVariantChanged -= OnActualThemeVariantChanged;
        }

        if (_inputPane != null)
        {
            _inputPane.StateChanged -= OnInputPaneStateChanged;
            _inputPane = null;
        }

        RootGrid.Margin = default;
    }

    private void OnInputPaneStateChanged(object? sender, EventArgs e)
    {
        if (_inputPane == null)
        {
            return;
        }

        ApplyInputPaneInset(_inputPane);
    }

    private void ApplyInputPaneInset(IInputPane inputPane)
    {
        var bottomInset = Math.Max(0, inputPane.OccludedRect.Height);
        RootGrid.Margin = new Thickness(0, 0, 0, bottomInset);

        if (bottomInset > 0)
        {
            ScrollToBottom();
        }
    }

    private void OnActualThemeVariantChanged(object? sender, EventArgs e)
    {
        RefreshMessageThemeColors();
    }

    private void RefreshMessageThemeColors()
    {
        var viewModel = ViewModel;
        if (viewModel == null)
        {
            return;
        }

        foreach (var message in viewModel.Messages)
        {
            message.RefreshThemeColors();
        }
    }

    private static string BuildClipboardText(ChatMessage message)
    {
        if (!string.IsNullOrWhiteSpace(message.Content))
        {
            return message.Content.TrimEnd();
        }

        if (message.ToolEntries.Count > 0)
        {
            return string.Join(
                Environment.NewLine + Environment.NewLine,
                message.ToolEntries.Select(entry =>
                    string.IsNullOrWhiteSpace(entry.Details)
                        ? entry.Summary
                        : $"{entry.Summary}{Environment.NewLine}{entry.Details}")).Trim();
        }

        return string.Empty;
    }

    private IEnumerable<MenuItem> BuildLinkMenuItems(IEnumerable<string> links)
    {
        foreach (var link in links)
        {
            var menuItem = new MenuItem
            {
                Header = link
            };
            menuItem.Click += async (_, _) => await LaunchUrlAsync(link);
            yield return menuItem;
        }
    }

    /// <summary>
    /// Opens a link from a message. Every caller is an async void event handler, where an
    /// exception ends the whole app, so a link that cannot be opened is logged and reported
    /// instead of thrown.
    /// </summary>
    private async Task LaunchUrlAsync(string rawUrl)
    {
        AutomatonDebug.Log($"ChatView.LaunchUrlAsync: Entry - url={rawUrl}");
        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri))
        {
            AutomatonDebug.LogWarning($"ChatView.LaunchUrlAsync: Exit - not an absolute URI: {rawUrl}");
            return;
        }

        try
        {
            if (TopLevel.GetTopLevel(this)?.Launcher is { } launcher)
            {
                var launched = await launcher.LaunchUriAsync(uri);
                AutomatonDebug.Log($"ChatView.LaunchUrlAsync: Exit - launcher returned {launched} for {uri}");
                return;
            }

            Process.Start(new ProcessStartInfo(uri.ToString())
            {
                UseShellExecute = true
            });
            AutomatonDebug.Log($"ChatView.LaunchUrlAsync: Exit - shell asked to open {uri}");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"ChatView.LaunchUrlAsync: could not open {uri}: {ex.GetType().Name}: {ex.Message}");
            Automaton.UI.Services.AppErrorReporter.Report("Could not open link", ex, $"Could not open {uri}: {ex.Message}");
        }
    }
}
