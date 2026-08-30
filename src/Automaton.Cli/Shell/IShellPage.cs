using Terminal.Gui;

namespace Automaton.Cli.Shell;

/// <summary>
/// Commands the shell dispatches to the active page in response to global keys
/// (spec §3.6 event/command boundary). The chat page implements these today;
/// future pages (Goals, Calendar, ...) implement their own subset.
/// </summary>
internal enum ShellCommand
{
    ShowModelPicker,
    CycleReasoningEffort,
    TogglePermissionMode,
    ToggleAutomationMode,
    DismissCodePreview,
    ToggleCodePreview,
}

/// <summary>
/// Contract for a page hosted inside the shell's <see cref="ContentHost"/>.
/// The shell owns the tree pane, the status bar and the top-level key routing;
/// pages own their content view and respond to shell commands.
/// </summary>
internal interface IShellPage
{
    /// <summary>Stable page id used by the <c>ShellNavigator</c> (e.g. "chat").</summary>
    string Id { get; }

    /// <summary>Display title for the page.</summary>
    string Title { get; }

    /// <summary>Root view hosted by the content host. Must be non-null once the page is initialized.</summary>
    View Root { get; }

    /// <summary>Called by the content host when the page becomes visible.</summary>
    void OnNavigatedTo();

    /// <summary>Called by the content host when the page is replaced.</summary>
    void OnNavigatedFrom();

    /// <summary>Moves focus into the page's primary content area.</summary>
    void FocusContent();

    /// <summary>
    /// First-line key handling for keys that belong to a page-level dialog
    /// (e.g. the compaction dialog). Returned true means the key was consumed.
    /// </summary>
    bool HandleDialogKeys(View.KeyEventEventArgs args);

    /// <summary>
    /// Fallback key handling for keys not claimed by the shell (transcript
    /// navigation, Esc handling, F4/F9 code preview, typing redirection).
    /// </summary>
    void HandleGlobalKeyFallback(View.KeyEventEventArgs args);

    /// <summary>Executes a shell-level command routed to this page (spec §3.6).</summary>
    void HandleShellCommand(ShellCommand command);

    /// <summary>Notifies the page that the application input loop is ending.</summary>
    void SignalInputLoopEnd();
}
