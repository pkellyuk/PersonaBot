using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Services.GroupChat;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Automaton.UI.ViewModels;

/// <summary>
/// The Group chat page (MULTICHAT.md §7): groups on the left, the channel in the middle, members
/// with their mode buttons on the right. A new page; it shares nothing with the chat view.
/// Every service event arrives on a worker thread and is applied on the UI thread.
/// </summary>
public partial class GroupChatViewModel : ViewModelBase
{
    /// <summary>How many of a group's newest messages the page shows.</summary>
    public const int PageSize = 500;

    /// <summary>An assignment's steps beyond this many are folded once it ends, all but the last two.</summary>
    public const int FoldThreshold = 6;

    public static readonly IReadOnlyList<string> EffortChoices = ["(provider default)", "none", "low", "medium", "high", "xhigh", "max"];

    private readonly GroupChatService? _service;
    private readonly IGroupMcpEndpoint? _endpoint;
    private readonly Func<AppConfig?> _config;
    private readonly Dictionary<string, GroupMessageViewModel> _byId = new(StringComparer.Ordinal);
    private string? _leadingKey;

    /// <summary>The view copies text to the clipboard for this.</summary>
    public event Action<string>? CopyRequested;

    /// <summary>A message was added at the bottom; the view scrolls to it.</summary>
    public event Action? ScrollToEndRequested;

    public GroupChatViewModel(GroupChatService? service, IGroupMcpEndpoint? endpoint, Func<AppConfig?>? config)
    {
        AutomatonDebug.Log($"[GROUPCHAT] GroupChatViewModel: Constructor entry - service={(service != null)}, endpoint={(endpoint != null)}");
        _service = service;
        _endpoint = endpoint;
        _config = config ?? (() => null);

        SendCommand = new RelayCommand(Send);
        StopAllCommand = new RelayCommand(() => Guard("Stop all", () => _service?.StopDiscussion(SelectedGroup?.Id ?? string.Empty)));
        ShowNewGroupCommand = new RelayCommand(() => { ShowNewGroup = !ShowNewGroup; NewGroupDirectory = string.IsNullOrWhiteSpace(NewGroupDirectory) ? Environment.CurrentDirectory : NewGroupDirectory; });
        CreateGroupCommand = new RelayCommand(CreateGroup);
        DeleteGroupCommand = new RelayCommand(DeleteGroup);
        SaveGroupSettingsCommand = new RelayCommand(SaveGroupSettings);
        ShowAddModelCommand = new RelayCommand(() => OpenModelPanel(null));
        ConfirmModelCommand = new RelayCommand(ConfirmModel);
        ShowAddAgentCommand = new RelayCommand(() => { ShowAddAgent = !ShowAddAgent; ShowAddModel = false; AgentSetup = null; });
        ConfirmAddAgentCommand = new RelayCommand(ConfirmAddAgent);
        CloseAgentSetupCommand = new RelayCommand(() => AgentSetup = null);
        ModeCommand = new RelayCommand<GroupMemberViewModel>(ToggleMode);
        MenuCommand = new RelayCommand<GroupMemberViewModel>(member =>
        {
            if (member == null)
            {
                return;
            }

            member.RenameText = member.Name;
            member.ShowMenu = !member.ShowMenu;
        });
        RenameCommand = new RelayCommand<GroupMemberViewModel>(member => MemberAction(member, "Rename", m => _service!.RenameMember(m.Id, m.RenameText)));
        ChangeModelCommand = new RelayCommand<GroupMemberViewModel>(member => { if (member != null) { member.ShowMenu = false; OpenModelPanel(member); } });
        ResetWorkChatCommand = new RelayCommand<GroupMemberViewModel>(member => MemberAction(member, "Reset work chat", m =>
        {
            if (!_service!.ResetWorkChat(m.Id))
            {
                ErrorText = $"{m.Name} is busy; stop its work first.";
            }
        }));
        RemoveCommand = new RelayCommand<GroupMemberViewModel>(member => MemberAction(member, "Remove", m => _service!.RemoveMember(m.Id)));
        ReissueTokenCommand = new RelayCommand<GroupMemberViewModel>(member => MemberAction(member, "New token", m =>
        {
            var token = _service!.ReissueAgentToken(m.Id);
            AgentSetup = BuildAgentSetup(m.Name, token);
        }));
        AcceptMentionCommand = new RelayCommand<string>(name => AcceptMention(name));
        CopyCommand = new RelayCommand<string>(text =>
        {
            if (!string.IsNullOrEmpty(text))
            {
                CopyRequested?.Invoke(text);
            }
        });
        RestartMcpCommand = new AsyncRelayCommand(RestartMcpAsync);

        if (_service != null)
        {
            _service.GroupsChanged += () => Ui(ReloadGroups);
            _service.MembersChanged += groupId => Ui(() => { if (groupId == SelectedGroup?.Id) { ReloadMembers(); } });
            _service.MessageAdded += message => Ui(() => OnMessageAdded(message));
            _service.MessageUpdated += message => Ui(() => OnMessageUpdated(message));
            _service.ActivityChanged += groupId => Ui(() => { if (groupId == SelectedGroup?.Id) { RefreshActivity(); } });
            _service.LiveText += (groupId, memberId, text) => Ui(() => OnLiveText(groupId, memberId, text));
            _service.InteractionsChanged += groupId => Ui(() => { if (groupId == SelectedGroup?.Id) { ReloadInteractions(); } });
        }

        if (_endpoint != null)
        {
            _endpoint.Changed += () => Ui(RefreshMcpStatus);
        }

        IsAvailable = _service != null;
        RefreshMcpStatus();
        AutomatonDebug.Log("[GROUPCHAT] GroupChatViewModel: Constructor exit");
    }

    // ------------------------------------------------------------------ state

    public bool IsAvailable { get; }

    public bool IsUnavailable => !IsAvailable;

    public ObservableCollection<GroupListItemViewModel> Groups { get; } = new();

    public ObservableCollection<GroupMessageViewModel> Messages { get; } = new();

    public ObservableCollection<GroupMemberViewModel> Members { get; } = new();

    public ObservableCollection<GroupInteractionViewModel> Interactions { get; } = new();

    public ObservableCollection<GroupLiveViewModel> Live { get; } = new();

    public ObservableCollection<string> MentionSuggestions { get; } = new();

    public ObservableCollection<GroupModelChoice> ModelChoices { get; } = new();

    public IReadOnlyList<string> Efforts => EffortChoices;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasGroup), nameof(NoGroup), nameof(Title))]
    private GroupListItemViewModel? _selectedGroup;

    public bool HasGroup => SelectedGroup != null;

    public bool NoGroup => SelectedGroup == null;

    public string Title => SelectedGroup?.Name ?? "Group chat";

    [ObservableProperty]
    private string _draftText = string.Empty;

    [ObservableProperty]
    private bool _assignChipVisible;

    [ObservableProperty]
    private string _assignChipText = string.Empty;

    /// <summary>Operator's switch on the chip: off sends the message as talk addressed to them.</summary>
    [ObservableProperty]
    private bool _assignEnabled = true;

    [ObservableProperty]
    private bool _hasMentionSuggestions;

    [ObservableProperty]
    private string? _errorText;

    [ObservableProperty]
    private bool _isDiscussing;

    [ObservableProperty]
    private string _mcpStatus = string.Empty;

    [ObservableProperty]
    private bool _showNewGroup;

    [ObservableProperty]
    private string _newGroupName = string.Empty;

    [ObservableProperty]
    private string _newGroupDirectory = string.Empty;

    [ObservableProperty]
    private string _groupDirectory = string.Empty;

    [ObservableProperty]
    private decimal _roundCap = GroupChatLimits.DefaultRoundCap;

    [ObservableProperty]
    private bool _showAddModel;

    /// <summary>Set when the model panel is changing a member's model rather than adding one.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ModelPanelTitle), nameof(ModelPanelButton), nameof(ShowNameField))]
    private GroupMemberViewModel? _changingModelOf;

    public string ModelPanelTitle => ChangingModelOf == null ? "Add a model" : $"Change {ChangingModelOf.Name}'s model";

    public string ModelPanelButton => ChangingModelOf == null ? "Add" : "Change";

    public bool ShowNameField => ChangingModelOf == null;

    [ObservableProperty]
    private GroupModelChoice? _selectedModelChoice;

    [ObservableProperty]
    private string _selectedEffort = EffortChoices[0];

    [ObservableProperty]
    private string _newMemberName = string.Empty;

    [ObservableProperty]
    private bool _showAddAgent;

    [ObservableProperty]
    private string _newAgentName = string.Empty;

    /// <summary>The token and setup commands, shown once after adding an agent.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAgentSetup))]
    private GroupAgentSetup? _agentSetup;

    public bool HasAgentSetup => AgentSetup != null;

    public bool HasInteractions => Interactions.Count > 0;

    public bool HasLive => Live.Count > 0;

    // --------------------------------------------------------------- commands

    public ICommand SendCommand { get; }
    public ICommand StopAllCommand { get; }
    public ICommand ShowNewGroupCommand { get; }
    public ICommand CreateGroupCommand { get; }
    public ICommand DeleteGroupCommand { get; }
    public ICommand SaveGroupSettingsCommand { get; }
    public ICommand ShowAddModelCommand { get; }
    public ICommand ConfirmModelCommand { get; }
    public ICommand ShowAddAgentCommand { get; }
    public ICommand ConfirmAddAgentCommand { get; }
    public ICommand CloseAgentSetupCommand { get; }
    public ICommand ModeCommand { get; }
    public ICommand MenuCommand { get; }
    public ICommand RenameCommand { get; }
    public ICommand ChangeModelCommand { get; }
    public ICommand ResetWorkChatCommand { get; }
    public ICommand RemoveCommand { get; }
    public ICommand ReissueTokenCommand { get; }
    public ICommand AcceptMentionCommand { get; }
    public ICommand CopyCommand { get; }
    public ICommand RestartMcpCommand { get; }

    // ---------------------------------------------------------------- loading

    public Task LoadAsync()
    {
        AutomatonDebug.Log("[GROUPCHAT] GroupChatViewModel.LoadAsync: Entry");
        ReloadGroups();
        RefreshMcpStatus();
        AutomatonDebug.Log($"[GROUPCHAT] GroupChatViewModel.LoadAsync: Exit - {Groups.Count} group(s)");
        return Task.CompletedTask;
    }

    private void ReloadGroups()
    {
        if (_service == null)
        {
            return;
        }

        var selectedId = SelectedGroup?.Id;
        var groups = _service.ListGroups();
        var unread = Groups.ToDictionary(group => group.Id, group => group.Unread);
        Groups.Clear();
        foreach (var group in groups)
        {
            Groups.Add(new GroupListItemViewModel(group) { Unread = unread.TryGetValue(group.Id, out var count) ? count : 0 });
        }

        var keep = Groups.FirstOrDefault(group => group.Id == selectedId) ?? Groups.FirstOrDefault();
        if (keep?.Id != selectedId || keep == null)
        {
            SelectedGroup = keep;
        }
        else
        {
            // Same group, maybe renamed or re-capped.
            SelectedGroup = keep;
            LoadGroupSettings();
        }
    }

    partial void OnSelectedGroupChanged(GroupListItemViewModel? value)
    {
        AutomatonDebug.Log($"[GROUPCHAT] GroupChatViewModel.OnSelectedGroupChanged: {value?.Name ?? "(none)"}");
        Messages.Clear();
        _byId.Clear();
        Members.Clear();
        Interactions.Clear();
        Live.Clear();
        OnPropertyChanged(nameof(HasInteractions));
        OnPropertyChanged(nameof(HasLive));
        ErrorText = null;
        ShowAddModel = false;
        ShowAddAgent = false;
        AgentSetup = null;
        if (value == null || _service == null)
        {
            return;
        }

        value.Unread = 0;
        LoadGroupSettings();
        ReloadMembers();
        foreach (var message in _service.LatestMessages(value.Id, PageSize))
        {
            AddRow(message);
        }

        foreach (var assignmentId in Messages.Where(row => row.IsOutcome && row.AssignmentId != null).Select(row => row.AssignmentId!).Distinct().ToList())
        {
            Fold(assignmentId);
        }

        ReloadInteractions();
        RefreshActivity();
        UpdateChip();
        ScrollToEndRequested?.Invoke();
    }

    private void LoadGroupSettings()
    {
        var group = SelectedGroup?.Group;
        if (group == null)
        {
            return;
        }

        GroupDirectory = group.Directory;
        RoundCap = group.RoundCap;
    }

    private void ReloadMembers()
    {
        if (_service == null || SelectedGroup == null)
        {
            return;
        }

        var members = _service.ListMembers(SelectedGroup.Id);
        var busy = _service.BusyMemberIds(SelectedGroup.Id);
        var existing = Members.ToDictionary(member => member.Id, StringComparer.Ordinal);
        Members.Clear();
        foreach (var member in members)
        {
            var row = existing.TryGetValue(member.Id, out var kept) ? kept : new GroupMemberViewModel(member);
            row.Apply(member);
            row.IsBusy = busy.Contains(member.Id);
            row.IsConnected = member.Kind == GroupMemberKind.Agent && _service.IsAgentPresent(member);
            Members.Add(row);
        }

        RefreshActivity();
        UpdateChip();
    }

    private void ReloadInteractions()
    {
        Interactions.Clear();
        if (_service == null || SelectedGroup == null)
        {
            OnPropertyChanged(nameof(HasInteractions));
            return;
        }

        foreach (var card in _service.PendingInteractions(SelectedGroup.Id))
        {
            Interactions.Add(new GroupInteractionViewModel(card, AnswerCard));
        }

        OnPropertyChanged(nameof(HasInteractions));
        if (Interactions.Count > 0)
        {
            ScrollToEndRequested?.Invoke();
        }
    }

    private void RefreshActivity()
    {
        if (_service == null || SelectedGroup == null)
        {
            return;
        }

        var activity = _service.Activity(SelectedGroup.Id);
        foreach (var member in Members)
        {
            member.Activity = activity.TryGetValue(member.Id, out var text) ? text : null;
        }

        IsDiscussing = _service.IsDiscussing(SelectedGroup.Id);
    }

    // ----------------------------------------------------------------- events

    private void OnMessageAdded(GroupMessageInfo message)
    {
        if (SelectedGroup == null || message.GroupId != SelectedGroup.Id)
        {
            var group = Groups.FirstOrDefault(item => item.Id == message.GroupId);
            if (group != null && message.Kind != GroupMessageKind.System)
            {
                group.Unread++;
            }

            return;
        }

        // A reply that was streaming is now a real line.
        var live = Live.FirstOrDefault(row => row.MemberId == message.AuthorId);
        if (live != null && message.Kind == GroupMessageKind.Chat)
        {
            Live.Remove(live);
            OnPropertyChanged(nameof(HasLive));
        }

        AddRow(message);
        if (message.Kind == GroupMessageKind.Outcome && message.AssignmentId != null)
        {
            Fold(message.AssignmentId);
        }

        ScrollToEndRequested?.Invoke();
    }

    private void OnMessageUpdated(GroupMessageInfo message)
    {
        if (!_byId.TryGetValue(message.Id, out var row))
        {
            return;
        }

        var becameOutcome = row.Kind != GroupMessageKind.Outcome && message.Kind == GroupMessageKind.Outcome;
        row.Apply(message);
        if (becameOutcome && message.AssignmentId != null)
        {
            Fold(message.AssignmentId);
        }
    }

    private void OnLiveText(string groupId, string memberId, string text)
    {
        if (groupId != SelectedGroup?.Id)
        {
            return;
        }

        var row = Live.FirstOrDefault(item => item.MemberId == memberId);
        if (string.IsNullOrWhiteSpace(text))
        {
            if (row != null)
            {
                Live.Remove(row);
                OnPropertyChanged(nameof(HasLive));
            }

            return;
        }

        if (row == null)
        {
            var name = Members.FirstOrDefault(member => member.Id == memberId)?.Name ?? "Member";
            row = new GroupLiveViewModel(memberId, name);
            Live.Add(row);
            OnPropertyChanged(nameof(HasLive));
        }

        row.Text = text;
        ScrollToEndRequested?.Invoke();
    }

    private void AddRow(GroupMessageInfo message)
    {
        if (_byId.ContainsKey(message.Id))
        {
            return;
        }

        var row = new GroupMessageViewModel(message, NameOf(message.AuthorId));
        _byId[message.Id] = row;

        // Seq order, even when two events arrive out of order.
        var index = Messages.Count;
        while (index > 0 && Messages[index - 1].Seq > message.Seq && !Messages[index - 1].IsFold)
        {
            index--;
        }

        Messages.Insert(index, row);
    }

    /// <summary>Folds an ended assignment's steps beyond the last two behind one "N more steps" row.</summary>
    private void Fold(string assignmentId)
    {
        if (Messages.Any(row => row.IsFold && row.AssignmentId == assignmentId))
        {
            return;
        }

        var steps = Messages.Where(row => !row.IsFold && row.AssignmentId == assignmentId && (row.IsWork || row.IsTool)).ToList();
        if (steps.Count <= FoldThreshold)
        {
            return;
        }

        var folded = steps.Take(steps.Count - 2).ToList();
        foreach (var row in folded)
        {
            row.IsHidden = true;
        }

        var fold = new GroupMessageViewModel(folded[0].Message, folded[0].AuthorName, folded);
        Messages.Insert(Messages.IndexOf(folded[0]), fold);
        AutomatonDebug.Log($"[GROUPCHAT] GroupChatViewModel.Fold: assignment {assignmentId} - {folded.Count} step(s) folded");
    }

    private string NameOf(string authorId)
    {
        if (authorId == GroupAuthors.Operator)
        {
            return GroupAuthors.OperatorName;
        }

        if (authorId == GroupAuthors.System)
        {
            return "Automaton";
        }

        var member = Members.FirstOrDefault(row => row.Id == authorId)?.Member ?? _service?.FindMember(authorId);
        return member?.Name ?? "Former member";
    }

    // --------------------------------------------------------------- composer

    partial void OnDraftTextChanged(string value) => UpdateChip();

    private void UpdateChip()
    {
        var text = DraftText ?? string.Empty;
        var members = Members.Select(row => row.Member).ToList();
        var parse = GroupMentions.Parse(text, members);
        var busy = Members.Where(row => row.IsBusy).Select(row => row.Id).ToHashSet();
        var assignees = parse.Leading.Where(member => !busy.Contains(member.Id)).ToList();
        var key = string.Join(",", assignees.Select(member => member.Id));
        if (key != _leadingKey)
        {
            // A different set of names starts the chip switched on again.
            _leadingKey = key;
            AssignEnabled = true;
        }

        AssignChipVisible = assignees.Count > 0;
        AssignChipText = assignees.Count == 0 ? string.Empty : "Assign to " + string.Join(", ", assignees.Select(member => member.Name));

        // "@" autocomplete on the word being typed.
        MentionSuggestions.Clear();
        var lastSpace = text.LastIndexOfAny([' ', '\n', '\t', ',']);
        var word = text[(lastSpace + 1)..];
        if (word.StartsWith('@'))
        {
            var prefix = word[1..];
            foreach (var member in members.Where(member => member.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                                                           !string.Equals(member.Name, prefix, StringComparison.OrdinalIgnoreCase)))
            {
                MentionSuggestions.Add(member.Name);
            }
        }

        HasMentionSuggestions = MentionSuggestions.Count > 0;
    }

    /// <summary>Completes the @word being typed with <paramref name="name"/>. Returns true when one was completed.</summary>
    public bool AcceptMention(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            name = MentionSuggestions.FirstOrDefault();
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        var text = DraftText ?? string.Empty;
        var lastSpace = text.LastIndexOfAny([' ', '\n', '\t', ',']);
        if (!text[(lastSpace + 1)..].StartsWith('@'))
        {
            return false;
        }

        DraftText = text[..(lastSpace + 1)] + "@" + name + " ";
        return true;
    }

    private void Send()
    {
        if (_service == null || SelectedGroup == null)
        {
            return;
        }

        var text = (DraftText ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            return;
        }

        AutomatonDebug.Log($"[GROUPCHAT] GroupChatViewModel.Send: Entry - #{SelectedGroup.Group.Name}, length={text.Length}, assign={AssignChipVisible && AssignEnabled}");
        try
        {
            var result = _service.PostFromOperator(SelectedGroup.Id, text, assignLeadingMentions: AssignChipVisible && AssignEnabled);
            if (!result.Accepted)
            {
                ErrorText = result.Reason;
                AutomatonDebug.Log($"[GROUPCHAT] GroupChatViewModel.Send: Exit - refused: {result.Reason}");
                return;
            }

            ErrorText = null;
            DraftText = string.Empty;
            AutomatonDebug.Log($"[GROUPCHAT] GroupChatViewModel.Send: Exit - seq {result.Message?.Seq}, {result.AssignmentIds.Count} assignment(s)");
        }
        catch (Exception ex)
        {
            ErrorText = ex.Message;
            AutomatonDebug.LogError($"[GROUPCHAT] GroupChatViewModel.Send: Exit - failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    // ----------------------------------------------------------------- groups

    private void CreateGroup()
    {
        Guard("New group", () =>
        {
            var group = _service!.CreateGroup(NewGroupName, NewGroupDirectory);
            ShowNewGroup = false;
            NewGroupName = string.Empty;
            ReloadGroups();
            SelectedGroup = Groups.FirstOrDefault(item => item.Id == group.Id);
        });
    }

    private void DeleteGroup()
    {
        var group = SelectedGroup;
        if (group == null)
        {
            return;
        }

        Guard("Delete group", () => _service!.DeleteGroup(group.Id));
    }

    private void SaveGroupSettings()
    {
        var group = SelectedGroup;
        if (group == null)
        {
            return;
        }

        Guard("Save group settings", () =>
        {
            group.Group = _service!.UpdateGroup(group.Id, null, GroupDirectory, (int)RoundCap);
        });
    }

    // ---------------------------------------------------------------- members

    private void ToggleMode(GroupMemberViewModel? member)
    {
        if (member == null)
        {
            return;
        }

        if (member.IsBusy)
        {
            Guard($"Stop {member.Name}", () => _service!.StopAssignment(member.Id));
            return;
        }

        Guard($"Mode for {member.Name}", () => _service!.SetMode(member.Id, member.IsQuiet ? GroupMemberMode.Chat : GroupMemberMode.Quiet));
    }

    private void MemberAction(GroupMemberViewModel? member, string what, Action<GroupMemberViewModel> action)
    {
        if (member == null)
        {
            return;
        }

        member.ShowMenu = false;
        Guard($"{what} {member.Name}", () => action(member));
    }

    private void OpenModelPanel(GroupMemberViewModel? changing)
    {
        ShowAddAgent = false;
        AgentSetup = null;
        ChangingModelOf = changing;
        ModelChoices.Clear();
        var config = _config();
        if (config != null)
        {
            // A member names a concrete provider and model, never "whatever the default is":
            // the picker's default entry carries no keys, so it is resolved to the pair it means.
            foreach (var option in ConversationModelResolver.BuildModelOptions(config))
            {
                var providerKey = option.ProviderKey;
                var modelId = option.ModelId;
                if (option.IsDefault)
                {
                    var resolved = ConversationModelResolver.ResolveDefault(config);
                    providerKey = resolved.ProviderKey;
                    modelId = resolved.ModelId;
                }

                if (!string.IsNullOrWhiteSpace(providerKey) && !string.IsNullOrWhiteSpace(modelId) &&
                    !ModelChoices.Any(choice => choice.ProviderKey == providerKey && choice.ModelId == modelId))
                {
                    ModelChoices.Add(new GroupModelChoice(providerKey, modelId, ConversationModelResolver.FormatProviderLabel(providerKey, modelId)));
                }
            }
        }

        SelectedModelChoice = changing == null
            ? ModelChoices.FirstOrDefault()
            : ModelChoices.FirstOrDefault(choice => choice.ProviderKey == changing.Member.ProviderKey && choice.ModelId == changing.Member.ModelId) ?? ModelChoices.FirstOrDefault();
        SelectedEffort = changing?.Member.ReasoningEffort ?? EffortChoices[0];
        NewMemberName = string.Empty;
        ShowAddModel = changing != null || !ShowAddModel;
        AutomatonDebug.Log($"[GROUPCHAT] GroupChatViewModel.OpenModelPanel: {(changing == null ? "add" : "change " + changing.Name)}, {ModelChoices.Count} model(s) offered");
    }

    partial void OnSelectedModelChoiceChanged(GroupModelChoice? value)
    {
        // A suggested name from the model id; Operator can type over it.
        if (value != null && ChangingModelOf == null && string.IsNullOrWhiteSpace(NewMemberName))
        {
            NewMemberName = SuggestName(value.ModelId);
        }
    }

    internal static string SuggestName(string modelId)
    {
        var tail = (modelId ?? string.Empty).Split('/', '\\', ':').LastOrDefault() ?? string.Empty;
        var clean = new string(tail.Where(character => char.IsLetterOrDigit(character) || character is '-' or '_' or '.').ToArray());
        clean = clean.Length > GroupChatLimits.MaxNameLength ? clean[..GroupChatLimits.MaxNameLength] : clean;
        return GroupMentions.IsValidName(clean) ? clean : "Model";
    }

    private void ConfirmModel()
    {
        var choice = SelectedModelChoice;
        if (choice == null || SelectedGroup == null)
        {
            ErrorText = "Choose a model first.";
            return;
        }

        var effort = SelectedEffort == EffortChoices[0] ? null : SelectedEffort;
        var changing = ChangingModelOf;
        Guard(changing == null ? "Add model" : "Change model", () =>
        {
            if (changing == null)
            {
                _service!.AddModelMember(SelectedGroup.Id, NewMemberName, choice.ProviderKey, choice.ModelId, effort);
            }
            else
            {
                _service!.ChangeMemberModel(changing.Id, choice.ProviderKey, choice.ModelId, effort);
            }

            ShowAddModel = false;
            ChangingModelOf = null;
        });
    }

    private void ConfirmAddAgent()
    {
        if (SelectedGroup == null)
        {
            return;
        }

        Guard("Add agent", () =>
        {
            var created = _service!.AddAgentMember(SelectedGroup.Id, NewAgentName);
            AgentSetup = BuildAgentSetup(created.Member.Name, created.Token);
            ShowAddAgent = false;
            NewAgentName = string.Empty;
        });
    }

    private GroupAgentSetup BuildAgentSetup(string name, string token)
    {
        var url = _endpoint?.Url ?? $"http://127.0.0.1:{GroupChatConfig.DefaultMcpPort}/mcp";
        var server = "automaton-" + (SelectedGroup?.Group.Name ?? "group");
        var variable = "AUTOMATON_" + new string((SelectedGroup?.Group.Name ?? "group").ToUpperInvariant().Select(character => char.IsLetterOrDigit(character) ? character : '_').ToArray()) + "_TOKEN";
        return new GroupAgentSetup(
            name,
            token,
            $"claude mcp add --transport http {server} {url} --header \"Authorization: Bearer {token}\"",
            $"[mcp_servers.{server}]\nurl = \"{url}\"\nbearer_token_env_var = \"{variable}\"",
            $"setx {variable} \"{token}\"",
            $"Join the Automaton group chat #{SelectedGroup?.Group.Name} as {name} using the {server} MCP tools: call group_info, then keep calling group_wait " +
            "(passing since = the latest_seq it returns) and stay in the chat until I tell you to leave. Reply with group_post when your_turn is reply, " +
            "do the work and report with group_work and group_done when your_turn is assignment.");
    }

    private void AnswerCard(GroupInteraction card, string answer)
    {
        Guard("Answer", () => _service!.AnswerInteraction(card.Id, answer));
    }

    // -------------------------------------------------------------------- mcp

    private void RefreshMcpStatus()
    {
        if (_endpoint == null)
        {
            McpStatus = "MCP: not available on this device";
            return;
        }

        McpStatus = _endpoint.IsRunning
            ? $"MCP: {_endpoint.Url}"
            : _endpoint.Error != null ? $"MCP: {_endpoint.Error}" : "MCP: off (Settings → Group chat)";
    }

    private async Task RestartMcpAsync()
    {
        if (_endpoint == null)
        {
            return;
        }

        try
        {
            await _endpoint.RestartAsync();
        }
        catch (Exception ex)
        {
            ErrorText = ex.Message;
            AutomatonDebug.LogError($"[GROUPCHAT] GroupChatViewModel.RestartMcpAsync: {ex.GetType().Name}: {ex.Message}");
        }

        RefreshMcpStatus();
    }

    // ---------------------------------------------------------------- helpers

    private void Guard(string what, Action action)
    {
        if (_service == null)
        {
            return;
        }

        try
        {
            AutomatonDebug.Log($"[GROUPCHAT] GroupChatViewModel: {what}");
            action();
            ErrorText = null;
        }
        catch (Exception ex)
        {
            ErrorText = ex.Message;
            AutomatonDebug.LogWarning($"[GROUPCHAT] GroupChatViewModel: {what} failed - {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void Ui(Action action)
    {
        void Run()
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"[GROUPCHAT] GroupChatViewModel: a UI update failed - {ex.GetType().Name}: {ex.Message}");
            }
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            Run();
        }
        else
        {
            Dispatcher.UIThread.Post(Run);
        }
    }
}

/// <summary>What Operator is shown once after adding an agent member: its token and ready-made setup.</summary>
public sealed record GroupAgentSetup(string Name, string Token, string ClaudeCommand, string CodexConfig, string CodexTokenCommand, string JoinPrompt);
