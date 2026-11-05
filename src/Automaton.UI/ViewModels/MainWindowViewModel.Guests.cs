using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Services.Guests;
using Automaton.UI.Models;
using Automaton.UI.Surfaces;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.DependencyInjection;

namespace Automaton.UI.ViewModels;

/// <summary>
/// Inviting a guest into one chat, from the desktop's tree menu or the WebUI's (GUESTS.md).
/// </summary>
/// <remarks>
/// Both menus come here, so the rules - only this machine's own chats, a name that can
/// be told apart from the chat's other guests, the warning when guests cannot reach the
/// link yet - are the same wherever the invite is made.
/// </remarks>
public partial class MainWindowViewModel
{
    /// <summary>True while the desktop's invite dialog is open.</summary>
    [ObservableProperty]
    private bool _showGuestInviteDialog;

    /// <summary>The desktop's invite dialog, while it is open.</summary>
    [ObservableProperty]
    private GuestInviteDialogViewModel? _guestInviteDialog;

    /// <summary>True when guests can be invited into this tree node: a chat on this machine.</summary>
    public static bool CanInviteGuest(MenuItemModel? item) =>
        item?.Thread is not null && string.Equals(item.ViewType, "ProjectThread", StringComparison.Ordinal);

    /// <summary>Opens the desktop's invite dialog for <paramref name="item"/>.</summary>
    public void OpenGuestInviteDialog(MenuItemModel? item)
    {
        AutomatonDebug.Log($"[Guests] OpenGuestInviteDialog: Entry - '{item?.Label}'");
        if (item is null)
        {
            return;
        }

        // Opened even when the chat cannot have guests, so the reason is said where the
        // person is looking rather than the menu item silently doing nothing.
        var target = ResolveGuestChat(item);
        GuestInviteDialog = new GuestInviteDialogViewModel(
            target.ChatName,
            (name, history) => CreateGuestInviteAsync(item, name, history),
            () => ListGuestInviteRows(item),
            id => EndGuestInvite(id),
            () => ShowGuestInviteDialog = false,
            target.StateId is null ? target.Error ?? "Guests cannot be invited into this chat." : null);
        ShowGuestInviteDialog = true;
        AutomatonDebug.Log($"[Guests] OpenGuestInviteDialog: Exit - open for {target.StateId ?? "(none)"}{(target.Error is null ? string.Empty : " - " + target.Error)}");
    }

    /// <summary>Makes an invite into <paramref name="item"/>'s chat.</summary>
    internal async Task<WebUiGuestInviteResult> CreateGuestInviteAsync(MenuItemModel item, string guestName, bool showHistory)
    {
        AutomatonDebug.Log($"[Guests] CreateGuestInviteAsync: Entry - '{item?.Label}', guest='{guestName}', showHistory={showHistory}");
        if (item is null)
        {
            return WebUiGuestInviteResult.Failed("Pick a chat first.");
        }

        var invites = _serviceProvider?.GetService<GuestInviteService>();
        if (invites is null)
        {
            AutomatonDebug.LogWarning("[Guests] CreateGuestInviteAsync: Exit - no GuestInviteService registered");
            return WebUiGuestInviteResult.Failed("Guest invites are not available in this build.");
        }

        var target = ResolveGuestChat(item);
        if (target.StateId is null)
        {
            return WebUiGuestInviteResult.Failed(target.Error ?? "Guests cannot be invited into this chat.");
        }

        if (GuestMessageFormat.NormalizeName(guestName) is null)
        {
            return WebUiGuestInviteResult.Failed("Give the guest a name. The assistant and the chat use it to tell them apart.");
        }

        string? anchor;
        try
        {
            anchor = await FindLastMessageIdAsync(target.StateId);
        }
        catch (InvalidOperationException ex)
        {
            return WebUiGuestInviteResult.Failed(ex.Message);
        }

        GuestInviteCreated created;
        try
        {
            created = invites.Create(target.StateId, target.ChatName, guestName, showHistory, anchor);
        }
        catch (ArgumentException ex)
        {
            AutomatonDebug.Log($"[Guests] CreateGuestInviteAsync: Exit - refused: {ex.Message}");
            return WebUiGuestInviteResult.Failed(StripParameterName(ex.Message));
        }

        var connection = _serviceProvider?.GetService<ConnectionConfigService>()?.LoadOrCreate();
        var linkBase = GuestInviteService.ResolveLinkBase(connection?.Master.GuestLinkBase, Environment.MachineName, connection?.Master.ListenPort ?? 8443);
        var link = GuestInviteService.BuildLink(linkBase, created.Token);

        string? warning = null;
        if (connection is null || connection.Mode != ConnectionMode.Master || !connection.Master.WebUiEnabled)
        {
            warning = "Guests can only join while this machine is the master and is serving the web interface (Settings → Master Mode).";
        }
        else if (string.IsNullOrWhiteSpace(connection.Master.GuestLinkBase))
        {
            warning = "This link uses this machine's own name. Set a guest link address in Settings → Master Mode for guests outside your network.";
        }

        AutomatonDebug.Log($"[Guests] CreateGuestInviteAsync: Exit - invite {created.Invite.Id} for '{created.Invite.GuestName}' into {target.StateId}, link base {linkBase}, warning={(warning ?? "none")}");
        return new WebUiGuestInviteResult(true, link, null, warning);
    }

    /// <summary>The invites into <paramref name="item"/>'s chat, for the owner's list.</summary>
    internal IReadOnlyList<WebUiGuestInviteRow> ListGuestInviteRows(MenuItemModel item)
    {
        var invites = _serviceProvider?.GetService<GuestInviteService>();
        if (invites is null || item is null)
        {
            return Array.Empty<WebUiGuestInviteRow>();
        }

        var target = ResolveGuestChat(item);
        if (target.StateId is null)
        {
            return Array.Empty<WebUiGuestInviteRow>();
        }

        var now = invites.Now;
        return invites.ListForChat(target.StateId).Select(invite => ToRow(invite, now)).ToList();
    }

    /// <summary>Ends an invite. True when it was still standing.</summary>
    internal bool EndGuestInvite(string inviteId)
    {
        var invites = _serviceProvider?.GetService<GuestInviteService>();
        if (invites is null || string.IsNullOrWhiteSpace(inviteId))
        {
            return false;
        }

        var ended = invites.Revoke(inviteId);
        AutomatonDebug.Log($"[Guests] EndGuestInvite: invite {inviteId} {(ended ? "ended" : "was not standing")}");
        return ended;
    }

    /// <inheritdoc />
    public async Task<WebUiGuestInviteResult> InviteGuestAsync(string key, string guestName, bool showHistory)
    {
        var item = await Dispatcher.UIThread.InvokeAsync(() => FindNode(key));
        if (item is null)
        {
            return WebUiGuestInviteResult.Failed("That chat is no longer in the list.");
        }

        return await CreateGuestInviteAsync(item, guestName, showHistory);
    }

    /// <inheritdoc />
    public IReadOnlyList<WebUiGuestInviteRow> ListGuestInvites(string key)
    {
        var item = Dispatcher.UIThread.CheckAccess() ? FindNode(key) : Dispatcher.UIThread.Invoke(() => FindNode(key));
        return item is null ? Array.Empty<WebUiGuestInviteRow>() : ListGuestInviteRows(item);
    }

    /// <inheritdoc />
    public Task<WebUiActionResult> EndGuestInviteAsync(string inviteId)
    {
        return Task.FromResult(EndGuestInvite(inviteId)
            ? WebUiActionResult.Success()
            : WebUiActionResult.Failed("That invite had already ended."));
    }

    /// <summary>
    /// The chat behind a tree node, or why guests cannot join it. Only a chat on this
    /// machine qualifies: a guest's turn must run where its no-tools rule is enforced.
    /// </summary>
    private (string? StateId, string ChatName, string? Error) ResolveGuestChat(MenuItemModel item)
    {
        if (item.RemoteThreadId is not null || item.Device is not null)
        {
            return (null, item.Label ?? string.Empty, "Guests can only be invited into chats on this machine.");
        }

        var thread = item.Thread;
        if (thread is null)
        {
            return (null, item.Label ?? string.Empty, "Pick a chat to invite a guest into.");
        }

        var stateId = _serviceProvider?.GetService<CalendarService>()?.ResolveThreadStateId(thread.Id);
        if (string.IsNullOrWhiteSpace(stateId))
        {
            stateId = string.IsNullOrWhiteSpace(thread.StateFilePath) ? null : thread.StateFilePath;
        }

        if (stateId is null)
        {
            return (null, thread.Name, "This chat has not been saved yet. Send a message in it first.");
        }

        return (stateId, thread.Name, null);
    }

    /// <summary>The id of the chat's last saved message, which the invite hides history up to.</summary>
    private static async Task<string?> FindLastMessageIdAsync(string stateId)
    {
        try
        {
            var state = await new ConversationPersistenceService(stateId).LoadStateAsync();
            var last = state?.Messages?.LastOrDefault(message => !string.IsNullOrEmpty(message?.Id))?.Id;
            AutomatonDebug.Log($"[Guests] FindLastMessageIdAsync: {stateId} has {state?.Messages?.Count ?? 0} saved message(s), last={last ?? "(none)"}");
            return last;
        }
        catch (Exception ex)
        {
            // Without an anchor the guest would see the whole chat, which is the one thing
            // the default promises not to do - so this is refused further up instead.
            AutomatonDebug.LogError($"[Guests] FindLastMessageIdAsync: could not read {stateId} - {ex.Message}");
            throw new InvalidOperationException("Could not read this chat to make the invite. Try again.", ex);
        }
    }

    private static WebUiGuestInviteRow ToRow(GuestInviteRecord invite, DateTimeOffset now)
    {
        var status = invite.StatusAt(now);
        string detail = status switch
        {
            GuestInviteStatus.Waiting => "Not joined yet. The link works until " + Local(invite.ExpiresAt, "d MMM HH:mm") + ".",
            GuestInviteStatus.Joined => "Joined " + Local(invite.ClaimedAt, "d MMM HH:mm")
                                        + (string.IsNullOrWhiteSpace(invite.ClaimedFrom) ? string.Empty : " from " + invite.ClaimedFrom)
                                        + (invite.LastSeenAt is null ? string.Empty : ", last seen " + Local(invite.LastSeenAt, "d MMM HH:mm"))
                                        + ". Ends " + Local(invite.ExpiresAt, "d MMM") + ".",
            _ => invite.RevokedAt is not null ? "Ended " + Local(invite.RevokedAt, "d MMM HH:mm") + "." : "Expired " + Local(invite.ExpiresAt, "d MMM HH:mm") + ".",
        };

        return new WebUiGuestInviteRow(invite.Id, invite.GuestName, status.ToString(), detail);
    }

    private static string Local(DateTimeOffset? value, string format) =>
        value is null ? "?" : value.Value.ToLocalTime().ToString(format, CultureInfo.CurrentCulture);

    /// <summary>An ArgumentException's message without the " (Parameter 'x')" .NET adds.</summary>
    private static string StripParameterName(string message)
    {
        var at = message.IndexOf(" (Parameter '", StringComparison.Ordinal);
        return at < 0 ? message : message[..at];
    }
}
