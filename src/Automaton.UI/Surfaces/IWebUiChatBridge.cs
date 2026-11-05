using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Automaton.UI.Surfaces;

/// <summary>
/// The master's chat and navigation tree, as seen by browsers on the WebUI.
/// </summary>
/// <remarks>
/// <para>
/// The WebUI is deliberately a <em>view of the master</em>, not a second client
/// with its own conversation: a browser sees the session the desktop window is
/// showing, a message typed in the browser is sent as though it had been typed
/// into the desktop composer, and picking a chat in the browser moves the
/// desktop to it. This interface is that whole contract.
/// </para>
/// <para>
/// It lives in <c>Automaton.UI</c> because only the view-model layer owns the
/// session, the tree and the send path, while the HTTP/WebSocket plumbing that
/// consumes it lives in <c>Automaton.Desktop</c> - preserving the
/// Desktop -&gt; UI -&gt; Core layering.
/// </para>
/// </remarks>
public interface IWebUiChatBridge
{
    /// <summary>
    /// The current conversation as a Shell <c>TranscriptReset</c> payload.
    /// Safe to call from any thread.
    /// </summary>
    string BuildTranscriptJson();

    /// <summary>
    /// The master's navigation tree - local projects and their threads, plus
    /// connected devices and theirs - as a <c>TreeUpdate</c> payload.
    /// </summary>
    string BuildTreeJson();

    /// <summary>
    /// Raised (debounced) whenever the transcript changes - a new message, a
    /// streaming delta, or a switch to a different session.
    /// </summary>
    event EventHandler? TranscriptChanged;

    /// <summary>
    /// Raised when the tree's shape or selection changes: a thread added or
    /// removed, a device connecting, or a different chat becoming current.
    /// </summary>
    event EventHandler? TreeChanged;

    /// <summary>
    /// Whether the master is generating, and what it is doing, as a
    /// <c>GenerationStatus</c> payload.
    /// </summary>
    string BuildStatusJson();

    /// <summary>
    /// Raised when generation starts or stops, or the status line changes.
    /// </summary>
    event EventHandler? StatusChanged;

    /// <summary>
    /// The models the active chat can be switched to, as a <c>ModelsUpdate</c>
    /// payload, with the current one marked.
    /// </summary>
    string BuildModelsJson();

    /// <summary>
    /// Raised when the model list or the chosen model changes - including while
    /// generation starts and stops, which is when switching becomes unavailable.
    /// </summary>
    event EventHandler? ModelsChanged;

    /// <summary>
    /// Switches the active chat to a model, by the key
    /// <see cref="BuildModelsJson"/> gave it. Scoped to the current chat, exactly
    /// as the desktop picker is.
    /// </summary>
    Task SelectModelAsync(string key);

    /// <summary>
    /// The active chat's thinking effort, as an <c>EffortUpdate</c> payload.
    /// </summary>
    string BuildEffortJson();

    /// <summary>Raised when the effort level changes, or a different chat becomes current.</summary>
    event EventHandler? EffortChanged;

    /// <summary>
    /// Steps the active chat to the next thinking effort, as the desktop's own
    /// button does. Like that one, the level belongs to the chat.
    /// </summary>
    Task CycleEffortAsync();

    /// <summary>
    /// Sends <paramref name="text"/> as a user message on the master's active
    /// session, exactly as the desktop composer would.
    /// </summary>
    /// <returns>
    /// Whether the message was accepted, and if not, a reason fit to show the
    /// person who typed it. A browser must never be left guessing whether its
    /// message went anywhere.
    /// </returns>
    Task<WebUiSendResult> SendAsync(string text);

    /// <summary>
    /// Navigates the master to a tree node, by the same selection key the
    /// desktop sidebar uses. The desktop window follows.
    /// </summary>
    Task SelectNodeAsync(string key);

    /// <summary>
    /// Navigates the master to a stored conversation by its persistence state
    /// id - the key the calendar and the search index hold, rather than a tree
    /// selection key. The desktop window follows, exactly as it does when the
    /// desktop's own Calendar or search dialog opens a chat.
    /// </summary>
    Task OpenConversationAsync(string stateId);

    /// <summary>Cancels generation in progress, as the desktop Stop button would.</summary>
    void Stop();

    /// <summary>
    /// The permission the master is currently waiting on, as a
    /// <c>PermissionRequest</c> payload, or a cleared one when there is none.
    /// </summary>
    string BuildPermissionJson();

    /// <summary>Raised when a permission is asked for, or stops being asked for.</summary>
    event EventHandler? PermissionChanged;

    /// <summary>
    /// Answers the permission the master is waiting on. Whichever surface
    /// answers first settles it; the other's prompt closes.
    /// </summary>
    Task RespondToPermissionAsync(bool granted);

    /// <summary>
    /// The question the master is currently waiting on, as a
    /// <c>QuestionRequest</c> payload, or a cleared one when there is none.
    /// </summary>
    string BuildQuestionJson();

    /// <summary>Raised when a question is asked, or stops being asked.</summary>
    event EventHandler? QuestionChanged;

    /// <summary>
    /// Answers the question the master is waiting on.
    /// </summary>
    /// <param name="selectedOptions">Labels the person picked, if any.</param>
    /// <param name="freeText">What they typed, if anything.</param>
    Task AnswerQuestionAsync(IReadOnlyList<string> selectedOptions, string freeText);

    /// <summary>
    /// Which of the tree actions apply to a node, so the browser's menu offers
    /// only what would actually work.
    /// </summary>
    WebUiNodeActions DescribeNodeActions(string key);

    /// <summary>
    /// Creates a chat. <paramref name="key"/> may name a project or one of its
    /// chats; either way the chat is created in that project.
    /// </summary>
    Task<WebUiActionResult> CreateChatAsync(string key);

    /// <summary>Renames a chat.</summary>
    Task<WebUiActionResult> RenameChatAsync(string key, string newName);

    /// <summary>
    /// Deletes a chat. The caller must have confirmed already - this raises no
    /// prompt of its own.
    /// </summary>
    Task<WebUiActionResult> DeleteChatAsync(string key);

    /// <summary>
    /// The files staged to go with the next message, as an
    /// <c>AttachmentsUpdate</c> payload.
    /// </summary>
    string BuildAttachmentsJson();

    /// <summary>Raised when a file is staged, removed, or the staging is cleared.</summary>
    event EventHandler? AttachmentsChanged;

    /// <summary>
    /// Stages a file uploaded from a browser against the current chat. The bytes
    /// are validated and prepared by the same code the desktop uses, so an
    /// oversized or unreadable file is reported the same way.
    /// </summary>
    Task<WebUiAttachResult> AttachAsync(string fileName, byte[] bytes);

    /// <summary>Unstages one file by its id.</summary>
    Task RemoveAttachmentAsync(string id);

    /// <summary>Unstages everything.</summary>
    Task ClearAttachmentsAsync();

    /// <summary>
    /// The bytes behind an image in the transcript, by the id the transcript
    /// gave it, or <see langword="null"/> if it cannot be produced.
    /// </summary>
    /// <remarks>
    /// Serving these on request is what keeps a screenshot out of the transcript
    /// payload, which is re-sent on every streamed delta. When the image belongs
    /// to a conversation on another device this asks that device for it, so a
    /// screenshot taken remotely can still be looked at here.
    /// </remarks>
    Task<WebUiImage?> GetTranscriptImageAsync(string id);

    /// <summary>
    /// The file behind a song in the transcript, by the file name the transcript
    /// gave it, or <see langword="null"/>. Only songs in the conversation being
    /// shown, and only files inside the music folder, are reachable.
    /// </summary>
    Task<string?> GetTranscriptSongPathAsync(string name) => Task.FromResult<string?>(null);

    /// <summary>
    /// The file behind an image generate_image made in the conversation on show, by file name, if it
    /// is inside the image library; null otherwise.
    /// </summary>
    Task<string?> GetTranscriptGeneratedPathAsync(string name) => Task.FromResult<string?>(null);

    /// <summary>
    /// What clearing the current chat would destroy, so the browser can name it
    /// in its own confirmation rather than raising one on the desktop.
    /// </summary>
    /// <summary>
    /// Makes a guest invite into the chat at tree <paramref name="key"/> (GUESTS.md). The
    /// default declines, so a bridge without guests offers none.
    /// </summary>
    Task<WebUiGuestInviteResult> InviteGuestAsync(string key, string guestName, bool showHistory) =>
        Task.FromResult(WebUiGuestInviteResult.Failed("Guest invites are not available here."));

    /// <summary>The invites into the chat at tree <paramref name="key"/>, newest first.</summary>
    IReadOnlyList<WebUiGuestInviteRow> ListGuestInvites(string key) => Array.Empty<WebUiGuestInviteRow>();

    /// <summary>Ends one guest invite; its guest is put out at once.</summary>
    Task<WebUiActionResult> EndGuestInviteAsync(string inviteId) =>
        Task.FromResult(WebUiActionResult.Failed("Guest invites are not available here."));

    WebUiClearTarget DescribeClearTarget();

    /// <summary>
    /// Empties the current chat. The caller must have confirmed already - this
    /// raises no prompt of its own.
    /// </summary>
    Task ClearChatAsync();
}

/// <summary>An image from the transcript, ready to serve.</summary>
public sealed record WebUiImage(byte[] Bytes, string MediaType);

/// <summary>The outcome of making a guest invite (GUESTS.md).</summary>
/// <param name="Ok">True when an invite was made.</param>
/// <param name="Link">The link to hand the guest; shown once, never stored.</param>
/// <param name="Error">Why no invite was made.</param>
/// <param name="Warning">Made, but guests cannot reach it yet - and why.</param>
public readonly record struct WebUiGuestInviteResult(bool Ok, string? Link, string? Error, string? Warning)
{
    public static WebUiGuestInviteResult Failed(string error) => new(false, null, error, null);
}

/// <summary>One invite into a chat, as the owner's list shows it.</summary>
/// <param name="Id">The invite id, for ending it.</param>
/// <param name="GuestName">Who it is for.</param>
/// <param name="Status"><c>Waiting</c>, <c>Joined</c> or <c>Ended</c>.</param>
/// <param name="Detail">A short line on when and from where.</param>
public sealed record WebUiGuestInviteRow(string Id, string GuestName, string Status, string Detail)
{
    public bool CanEnd => !string.Equals(Status, "Ended", StringComparison.Ordinal);
}

/// <summary>Which tree actions a node supports, and what to call it in the menu.</summary>
/// <param name="Label">The node's name, for the menu heading and confirmations.</param>
/// <param name="CanCreateChat">True for a project, or a chat inside one.</param>
/// <param name="CanRename">True for a chat.</param>
/// <param name="CanDelete">True for a chat.</param>
/// <param name="MessageCount">How many messages a delete would destroy; 0 when unknown.</param>
public readonly record struct WebUiNodeActions(
    string Label,
    bool CanCreateChat,
    bool CanRename,
    bool CanDelete,
    int MessageCount,
    bool CanInviteGuest = false);

/// <summary>The outcome of a tree action.</summary>
public readonly record struct WebUiActionResult(bool Ok, string? Error)
{
    public static WebUiActionResult Success() => new(true, null);

    public static WebUiActionResult Failed(string error) => new(false, error);
}

/// <summary>The outcome of staging a file uploaded from a browser.</summary>
/// <param name="Accepted">True when the file was staged, even with a warning.</param>
/// <param name="Error">Why it was refused, phrased for the person who chose it.</param>
public readonly record struct WebUiAttachResult(bool Accepted, string? Error)
{
    public static WebUiAttachResult Ok() => new(true, null);

    public static WebUiAttachResult Rejected(string error) => new(false, error);
}

/// <summary>What a Clear would destroy, for the browser's confirmation.</summary>
/// <param name="CanClear">False when there is no chat open to clear.</param>
/// <param name="ChatName">The chat's name, so the prompt names what is at stake.</param>
/// <param name="MessageCount">How many messages would go.</param>
public readonly record struct WebUiClearTarget(bool CanClear, string ChatName, int MessageCount);

/// <summary>The outcome of a message sent from a browser.</summary>
/// <param name="Accepted">True when the message reached the composer.</param>
/// <param name="Reason">Why it did not, phrased for the person who typed it.</param>
public readonly record struct WebUiSendResult(bool Accepted, string? Reason)
{
    public static WebUiSendResult Ok() => new(true, null);

    public static WebUiSendResult Rejected(string reason) => new(false, reason);
}
