using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using Automaton.Core.Services;
using Automaton.UI.Surfaces;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Automaton.UI.ViewModels;

/// <summary>
/// One row of the dialog's invite list. The row carries its own End command, so the list's
/// template binds to the row alone and needs no reach back up to the dialog.
/// </summary>
public sealed class GuestInviteRowViewModel
{
    public GuestInviteRowViewModel(WebUiGuestInviteRow row, IRelayCommand endCommand)
    {
        Row = row ?? throw new ArgumentNullException(nameof(row));
        EndCommand = endCommand ?? throw new ArgumentNullException(nameof(endCommand));
    }

    public WebUiGuestInviteRow Row { get; }

    public string Id => Row.Id;

    public string GuestName => Row.GuestName;

    public string Status => Row.Status;

    public string Detail => Row.Detail;

    public bool CanEnd => Row.CanEnd;

    public IRelayCommand EndCommand { get; }
}

/// <summary>
/// The desktop's "Invite a guest" dialog: make a single-use link into one chat, and see
/// and end the chat's invites (GUESTS.md).
/// </summary>
/// <remarks>
/// The work is done by <see cref="MainWindowViewModel"/>, handed in as delegates, so the
/// dialog and the WebUI's menu share one set of rules.
/// </remarks>
public partial class GuestInviteDialogViewModel : ObservableObject
{
    private readonly Func<string, bool, Task<WebUiGuestInviteResult>> _create;
    private readonly Func<IReadOnlyList<WebUiGuestInviteRow>> _list;
    private readonly Func<string, bool> _end;
    private readonly Action _close;

    public GuestInviteDialogViewModel(
        string chatName,
        Func<string, bool, Task<WebUiGuestInviteResult>> create,
        Func<IReadOnlyList<WebUiGuestInviteRow>> list,
        Func<string, bool> end,
        Action close,
        string? unavailableReason = null)
    {
        _create = create ?? throw new ArgumentNullException(nameof(create));
        _list = list ?? throw new ArgumentNullException(nameof(list));
        _end = end ?? throw new ArgumentNullException(nameof(end));
        _close = close ?? throw new ArgumentNullException(nameof(close));

        ChatName = string.IsNullOrWhiteSpace(chatName) ? "this chat" : chatName;
        IsAvailable = unavailableReason is null;
        Error = unavailableReason ?? string.Empty;
        Refresh();
    }

    /// <summary>The chat the guest would join.</summary>
    public string ChatName { get; }

    /// <summary>False when this chat cannot have guests; <see cref="Error"/> says why.</summary>
    public bool IsAvailable { get; }

    /// <summary>The name the guest is known by - to the assistant and in the chat.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCreate))]
    private string _guestName = string.Empty;

    /// <summary>Let the guest see the chat from before the invite.</summary>
    [ObservableProperty]
    private bool _showHistory;

    /// <summary>The link just made. Shown once: only a hash of it is kept.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLink))]
    private string _link = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    private string _error = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasWarning))]
    private string _warning = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCreate))]
    private bool _isCreating;

    /// <summary>Set by the view after the link is copied, as feedback.</summary>
    [ObservableProperty]
    private string _copyLabel = "Copy";

    public bool HasLink => !string.IsNullOrEmpty(Link);

    public bool HasError => !string.IsNullOrEmpty(Error);

    public bool HasWarning => !string.IsNullOrEmpty(Warning);

    public bool CanCreate => IsAvailable && !IsCreating && !string.IsNullOrWhiteSpace(GuestName);

    /// <summary>The chat's invites, newest first, each with its own End.</summary>
    public ObservableCollection<GuestInviteRowViewModel> Invites { get; } = new();

    public bool HasInvites => Invites.Count > 0;

    [RelayCommand]
    private async Task CreateAsync()
    {
        AutomatonDebug.Log($"GuestInviteDialogViewModel.CreateAsync: Entry - guest='{GuestName}', showHistory={ShowHistory}");
        if (!CanCreate)
        {
            return;
        }

        IsCreating = true;
        Error = string.Empty;
        Warning = string.Empty;
        Link = string.Empty;
        CopyLabel = "Copy";
        try
        {
            var result = await _create(GuestName, ShowHistory);
            if (!result.Ok)
            {
                Error = result.Error ?? "The invite could not be made.";
                AutomatonDebug.Log($"GuestInviteDialogViewModel.CreateAsync: Exit - refused: {Error}");
                return;
            }

            Link = result.Link ?? string.Empty;
            Warning = result.Warning ?? string.Empty;
            GuestName = string.Empty;
            ShowHistory = false;
            AutomatonDebug.Log("GuestInviteDialogViewModel.CreateAsync: Exit - invite made");
        }
        catch (Exception ex)
        {
            Error = "The invite could not be made: " + ex.Message;
            AutomatonDebug.LogError($"GuestInviteDialogViewModel.CreateAsync: {ex}");
        }
        finally
        {
            IsCreating = false;
            Refresh();
        }
    }

    [RelayCommand]
    private void End(WebUiGuestInviteRow? row)
    {
        if (row is null)
        {
            return;
        }

        AutomatonDebug.Log($"GuestInviteDialogViewModel.End: invite {row.Id} ('{row.GuestName}')");
        _end(row.Id);
        Refresh();
    }

    [RelayCommand]
    private void Close()
    {
        Link = string.Empty;
        _close();
    }

    /// <summary>Re-reads the chat's invites.</summary>
    public void Refresh()
    {
        try
        {
            var rows = _list();
            Invites.Clear();
            foreach (var row in rows)
            {
                Invites.Add(new GuestInviteRowViewModel(row, new RelayCommand(() => End(row))));
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"GuestInviteDialogViewModel.Refresh: {ex.Message}");
        }

        OnPropertyChanged(nameof(HasInvites));
    }
}
