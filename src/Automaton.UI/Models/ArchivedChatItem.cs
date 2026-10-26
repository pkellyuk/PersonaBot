using System;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Automaton.UI.Models;

/// <summary>One row of the Archived chats list: an archived chat on this device or a peer.</summary>
public partial class ArchivedChatItem : ObservableObject
{
    /// <summary>The device the chat is on; null for this device.</summary>
    public string? DeviceId { get; init; }

    public string DeviceName { get; init; } = string.Empty;

    public string ThreadId { get; init; } = string.Empty;

    public string Name { get; init; } = string.Empty;

    public string ProjectName { get; init; } = string.Empty;

    /// <summary>When it was archived, as stored (ISO 8601), or empty when not recorded.</summary>
    public string ArchivedAt { get; init; } = string.Empty;

    public bool IsLocal => DeviceId == null;

    /// <summary>"Project · Device · archived 3 Oct 14:20", for the line under the name.</summary>
    public string Detail
    {
        get
        {
            var archived = DateTime.TryParse(ArchivedAt, null, System.Globalization.DateTimeStyles.RoundtripKind, out var at)
                ? $" · archived {at.ToLocalTime():d MMM HH:mm}"
                : string.Empty;
            return $"{ProjectName} · {DeviceName}{archived}";
        }
    }

    /// <summary>A restore is in flight, so its button is disabled.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRestore))]
    private bool _isRestoring;

    public bool CanRestore => !IsRestoring;
}
