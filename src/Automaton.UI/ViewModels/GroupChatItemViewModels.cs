using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows.Input;
using Automaton.Core.Services.GroupChat;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Automaton.UI.ViewModels;

/// <summary>Member name colours for the group chat page: one per member, picked from its id.</summary>
public static class GroupChatColours
{
    private static readonly IBrush[] Palette =
    [
        new SolidColorBrush(Color.Parse("#4FA3E0")),
        new SolidColorBrush(Color.Parse("#E07B4F")),
        new SolidColorBrush(Color.Parse("#5BBF73")),
        new SolidColorBrush(Color.Parse("#B07BE0")),
        new SolidColorBrush(Color.Parse("#D9B23A")),
        new SolidColorBrush(Color.Parse("#E05F8A")),
        new SolidColorBrush(Color.Parse("#3FBFB2")),
        new SolidColorBrush(Color.Parse("#8C9BE0"))
    ];

    public static readonly IBrush Operator = new SolidColorBrush(Color.Parse("#E8E8E8"));

    public static readonly IBrush System = new SolidColorBrush(Color.Parse("#888888"));

    public static IBrush For(string? authorId)
    {
        if (authorId == GroupAuthors.Operator)
        {
            return Operator;
        }

        if (string.IsNullOrEmpty(authorId) || authorId == GroupAuthors.System)
        {
            return System;
        }

        // A stable hash: string.GetHashCode differs between runs.
        var hash = 0;
        foreach (var character in authorId)
        {
            hash = unchecked(hash * 31 + character);
        }

        return Palette[(hash & 0x7fffffff) % Palette.Length];
    }
}

/// <summary>One group in the list on the left.</summary>
public partial class GroupListItemViewModel : ObservableObject
{
    public GroupListItemViewModel(GroupChatInfo group)
    {
        Group = group ?? throw new ArgumentNullException(nameof(group));
        _name = "#" + group.Name;
    }

    public GroupChatInfo Group { get; set; }

    public string Id => Group.Id;

    [ObservableProperty]
    private string _name;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUnread))]
    private int _unread;

    public bool HasUnread => Unread > 0;
}

/// <summary>One line in the transcript, or a fold that stands for several.</summary>
public partial class GroupMessageViewModel : ObservableObject
{
    public GroupMessageViewModel(GroupMessageInfo message, string authorName)
    {
        Message = message ?? throw new ArgumentNullException(nameof(message));
        AuthorName = authorName ?? string.Empty;
        AuthorBrush = GroupChatColours.For(message.AuthorId);
        _text = message.Text;
        _detail = message.Detail;
        ToggleDetailCommand = new RelayCommand(() => ShowDetail = !ShowDetail);
        ToggleFoldCommand = new RelayCommand(ToggleFold);
    }

    /// <summary>A fold row: "Qwen: 14 more steps ▸".</summary>
    public GroupMessageViewModel(GroupMessageInfo anchor, string authorName, IReadOnlyList<GroupMessageViewModel> folded)
        : this(anchor, authorName)
    {
        Folded = folded ?? throw new ArgumentNullException(nameof(folded));
        IsFold = true;
        _text = $"{authorName}: {folded.Count} more step{(folded.Count == 1 ? string.Empty : "s")}";
    }

    public GroupMessageInfo Message { get; private set; }

    public long Seq => Message.Seq;

    public string? AssignmentId => Message.AssignmentId;

    public string AuthorId => Message.AuthorId;

    public string AuthorName { get; }

    public IBrush AuthorBrush { get; }

    public string Time => Message.CreatedUtc.ToLocalTime().ToString("HH:mm");

    public string TimeTip => Message.CreatedUtc.ToLocalTime().ToString("ddd d MMM yyyy HH:mm:ss");

    public GroupMessageKind Kind => Message.Kind;

    public bool IsFold { get; }

    public IReadOnlyList<GroupMessageViewModel> Folded { get; } = Array.Empty<GroupMessageViewModel>();

    public bool IsChat => !IsFold && Kind is GroupMessageKind.Chat or GroupMessageKind.Assignment;

    public bool IsAssignment => !IsFold && Kind == GroupMessageKind.Assignment;

    public bool IsWork => !IsFold && Kind == GroupMessageKind.Work;

    public bool IsTool => !IsFold && Kind == GroupMessageKind.Tool;

    public bool IsOutcome => !IsFold && Kind == GroupMessageKind.Outcome;

    public bool IsSystem => !IsFold && Kind == GroupMessageKind.System;

    /// <summary>Work, tool and outcome lines are the worker's; they carry the "@Name ›" prefix.</summary>
    public bool IsWorkerLine => IsWork || IsTool || IsOutcome || IsFold;

    /// <summary>Text rendered as markdown: talk, work and outcomes.</summary>
    public bool IsMarkdown => IsChat || IsWork || IsOutcome;

    public string WorkPrefix => $"@{AuthorName} ›";

    public string OutcomeLabel => Message.Detail switch
    {
        "failed" => "Failed",
        "stopped" => "Stopped",
        "interrupted" => "Interrupted",
        _ => "Done"
    };

    public bool HasDetail => IsTool && !string.IsNullOrWhiteSpace(Detail);

    [ObservableProperty]
    private string _text;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDetail))]
    private string? _detail;

    [ObservableProperty]
    private bool _showDetail;

    /// <summary>Hidden inside a fold.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsShown))]
    private bool _isHidden;

    public bool IsShown => !IsHidden;

    [ObservableProperty]
    private bool _isUnfolded;

    public ICommand ToggleDetailCommand { get; }

    public ICommand ToggleFoldCommand { get; }

    public void Apply(GroupMessageInfo message)
    {
        if (message == null)
        {
            throw new ArgumentNullException(nameof(message));
        }

        var kindChanged = message.Kind != Message.Kind;
        Message = message;
        if (!IsFold)
        {
            Text = message.Text;
        }

        Detail = message.Detail;
        if (kindChanged)
        {
            foreach (var name in new[] { nameof(Kind), nameof(IsChat), nameof(IsWork), nameof(IsTool), nameof(IsOutcome), nameof(IsSystem), nameof(IsWorkerLine), nameof(IsMarkdown), nameof(OutcomeLabel), nameof(HasDetail) })
            {
                OnPropertyChanged(name);
            }
        }
    }

    private void ToggleFold()
    {
        if (!IsFold)
        {
            return;
        }

        IsUnfolded = !IsUnfolded;
        foreach (var row in Folded)
        {
            row.IsHidden = !IsUnfolded;
        }

        Text = IsUnfolded
            ? $"{AuthorName}: hide {Folded.Count} step{(Folded.Count == 1 ? string.Empty : "s")}"
            : $"{AuthorName}: {Folded.Count} more step{(Folded.Count == 1 ? string.Empty : "s")}";
    }
}

/// <summary>A member in the panel on the right.</summary>
public partial class GroupMemberViewModel : ObservableObject
{
    public GroupMemberViewModel(GroupMemberInfo member)
    {
        Member = member ?? throw new ArgumentNullException(nameof(member));
        NameBrush = GroupChatColours.For(member.Id);
    }

    public GroupMemberInfo Member { get; private set; }

    public string Id => Member.Id;

    public string Name => Member.Name;

    public IBrush NameBrush { get; }

    public bool IsAgent => Member.Kind == GroupMemberKind.Agent;

    public string Subtitle => IsAgent ? "external agent (MCP)" : $"{Member.ModelId}{(string.IsNullOrWhiteSpace(Member.ReasoningEffort) ? string.Empty : " · " + Member.ReasoningEffort)}";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ModeButtonText), nameof(ModeTip), nameof(IsNotBusy))]
    private bool _isBusy;

    public bool IsNotBusy => !IsBusy;

    [ObservableProperty]
    private string? _activity;

    [ObservableProperty]
    private bool _isConnected;

    [ObservableProperty]
    private bool _showMenu;

    [ObservableProperty]
    private string _renameText = string.Empty;

    public bool IsQuiet => Member.Mode == GroupMemberMode.Quiet;

    public string ModeButtonText => IsBusy ? "Busy ■" : IsQuiet ? "Quiet" : "Chat";

    public string ModeTip => IsBusy
        ? "Working on an assignment. Click to stop it."
        : IsQuiet ? "Sees everything, answers only when you address it. Click to let it chat." : "Takes part in the discussion. Click to make it quiet.";

    public void Apply(GroupMemberInfo member)
    {
        Member = member ?? throw new ArgumentNullException(nameof(member));
        OnPropertyChanged(nameof(Member));
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(Subtitle));
        OnPropertyChanged(nameof(IsQuiet));
        OnPropertyChanged(nameof(ModeButtonText));
        OnPropertyChanged(nameof(ModeTip));
    }
}

/// <summary>A worker's permission prompt or question, answered in the channel.</summary>
public sealed class GroupInteractionViewModel
{
    public GroupInteractionViewModel(GroupInteraction card, Action<GroupInteraction, string> answer)
    {
        Card = card ?? throw new ArgumentNullException(nameof(card));
        if (answer == null)
        {
            throw new ArgumentNullException(nameof(answer));
        }

        Options = new ObservableCollection<GroupInteractionOption>(card.Options.Select(option => new GroupInteractionOption(option, new RelayCommand(() => answer(card, option)))));
        SendTypedCommand = new RelayCommand(() =>
        {
            if (!string.IsNullOrWhiteSpace(TypedAnswer))
            {
                answer(card, TypedAnswer.Trim());
            }
        });
    }

    public GroupInteraction Card { get; }

    public string Title => Card.Kind == "permission" ? $"{Card.MemberName} needs permission" : $"{Card.MemberName} asks";

    public string Prompt => Card.Prompt;

    public IBrush NameBrush => GroupChatColours.For(Card.MemberId);

    public ObservableCollection<GroupInteractionOption> Options { get; }

    /// <summary>A question can be answered in words as well as by a choice.</summary>
    public bool AcceptsTyping => Card.Kind == "question";

    public string TypedAnswer { get; set; } = string.Empty;

    public ICommand SendTypedCommand { get; }
}

public sealed record GroupInteractionOption(string Label, ICommand Command);

/// <summary>A member's reply as it is being written.</summary>
public partial class GroupLiveViewModel : ObservableObject
{
    public GroupLiveViewModel(string memberId, string name)
    {
        MemberId = memberId;
        Name = name;
        NameBrush = GroupChatColours.For(memberId);
    }

    public string MemberId { get; }

    public string Name { get; }

    public IBrush NameBrush { get; }

    [ObservableProperty]
    private string _text = string.Empty;
}

/// <summary>A model the Add model panel offers.</summary>
public sealed record GroupModelChoice(string ProviderKey, string ModelId, string Label)
{
    public override string ToString() => Label;
}
