using Automaton.Core.Models;
using Automaton.Core.Models.Goals;
using Automaton.Core.Services.Goals;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;

namespace PersonaBot;

public sealed partial class PersonaBotView
{
    private readonly StackPanel _commandRows = new() { Spacing = 2 };
    private readonly Border _commandMenu = new()
    {
        IsVisible = false, Margin = new Thickness(12, 0), Padding = new Thickness(4),
        Background = Brush("#111A2E"), BorderBrush = Brush("#2A3853"),
        BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8)
    };
    private IReadOnlyList<ComposerCommands.Entry> _commandMatches = [];
    private int _commandIndex = -1;
    private string? _dismissedCommandInput;

    private void InitializeComposerCommands()
    {
        _commandMenu.Child = new ScrollViewer { Content = _commandRows, MaxHeight = 210 };
        _prompt.TextChanged += (_, _) => RefreshCommandMenu();
        _prompt.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (!_commandMenu.IsVisible || e.KeyModifiers != KeyModifiers.None) return;
            switch (e.Key)
            {
                case Key.Escape:
                    DismissCommandMenu();
                    break;
                case Key.Down:
                case Key.Up:
                    var step = e.Key == Key.Down ? 1 : -1;
                    _commandIndex = _commandIndex < 0 ? (step > 0 ? 0 : _commandMatches.Count - 1)
                        : (_commandIndex + step + _commandMatches.Count) % _commandMatches.Count;
                    for (var i = 0; i < _commandRows.Children.Count; i++)
                        ((Button)_commandRows.Children[i]).Background = i == _commandIndex ? Brush("#263956") : Brushes.Transparent;
                    _commandRows.Children[_commandIndex].BringIntoView();
                    break;
                case Key.Tab:
                    CompleteCommand(_commandMatches[Math.Max(0, _commandIndex)]);
                    break;
                case Key.Enter when _commandIndex >= 0:
                    CompleteCommand(_commandMatches[_commandIndex]);
                    break;
                case Key.Enter when _commandMatches.Count == 1 && ComposerCommands.Parse(_prompt.Text)?.Command == ComposerCommand.Unknown:
                    CompleteCommand(_commandMatches[0]);
                    break;
                default:
                    return;
            }
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
    }

    private void RefreshCommandMenu()
    {
        if (_dismissedCommandInput == _prompt.Text)
        {
            _commandMenu.IsVisible = false;
            return;
        }
        _dismissedCommandInput = null;
        _commandMatches = ComposerCommands.Suggest(_prompt.Text);
        _commandIndex = -1;
        _commandRows.Children.Clear();
        foreach (var match in _commandMatches)
        {
            var row = new StackPanel { Spacing = 2, Children = { GoalText(match.Text, 13, bold: true), GoalText(Loc.Text(match.Description), 12, muted: true) } };
            var item = new Button
            {
                Content = row, Background = Brushes.Transparent, Padding = new Thickness(8, 4),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch
            };
            item.Click += (_, _) => CompleteCommand(match);
            _commandRows.Children.Add(item);
        }
        _commandMenu.IsVisible = _commandMatches.Count > 0;
    }

    private void DismissCommandMenu()
    {
        _dismissedCommandInput = _prompt.Text;
        _commandMenu.IsVisible = false;
    }

    private void CompleteCommand(ComposerCommands.Entry entry)
    {
        _prompt.Text = entry.Command == ComposerCommand.AchieveGoal ? "/goal " : entry.Text;
        _prompt.CaretIndex = _prompt.Text.Length;
        DismissCommandMenu();
        _prompt.Focus();
    }

    private async Task RunComposerCommandAsync(ComposerCommand command, string argument)
    {
        var store = _chatStore;
        switch (command)
        {
            case ComposerCommand.Help:
            case ComposerCommand.Unknown:
                var help = new StackPanel { Spacing = 8 };
                if (command == ComposerCommand.Unknown) help.Children.Add(UiKit.Hint(Loc.Format("Unknown command: {0}", argument)));
                foreach (var entry in ComposerCommands.Entries)
                    help.Children.Add(GoalDetailRow(entry.Text, Loc.Text(entry.Description)));
                help.Children.Add(UiKit.Hint(Loc.Text("Use // to send a message that starts with a slash.")));
                ShowModal(Loc.Text("Slash commands"), help, requestClose: CloseModal);
                break;
            case ComposerCommand.Goals:
                ShowGoalsBoard();
                break;
            case ComposerCommand.AchieveGoal when store != null:
                await StartChatGoalAsync(store, store.ActiveId, argument, SetStatus);
                break;
            case ComposerCommand.GoalStatus or ComposerCommand.PauseGoal or ComposerCommand.ResumeGoal when store != null:
                await RunGoalCommandAsync(command, store);
                break;
            case ComposerCommand.Stop:
                if (_run != null) StopCurrentRun();
                else SetStatus(Loc.Text("There’s no run to stop in this chat."));
                break;
            case ComposerCommand.New:
                await SwitchChatAsync(null);
                break;
            case ComposerCommand.Clear:
                ConfirmClearChat();
                break;
        }
    }

    private async Task<bool> RunGoalCommandAsync(ComposerCommand command, ChatStore store, string? resumeRequest = null,
        bool bareResume = false)
    {
        void AcceptRequest()
        {
            if (resumeRequest != null) _prompt.Text = "";
        }

        var chatId = store.ActiveId;
        var run = _current;
        var runningGoal = run is { GoalId: { } } && !run.Cancel.IsCancellationRequested && !run.Finished.Task.IsCompleted
            ? run.GoalId : null;
        if (command == ComposerCommand.PauseGoal)
        {
            if (runningGoal != null) await PauseDesktopAsync();
            else SetStatus(Loc.Text("There’s no running goal to pause in this chat."));
            return true;
        }
        if (command == ComposerCommand.ResumeGoal && runningGoal != null)
        {
            if (bareResume && !_pauseReady) return false;
            AcceptRequest();
            if (_pauseReady) ResumeDesktop();
            else SetStatus(_pausePending ? Loc.Text("The goal is still pausing.") : Loc.Text("The goal is already running."));
            return true;
        }

        var scope = ChatGoals.ScopeId(store.ProjectId, chatId);
        IReadOnlyList<GoalHeader> choices;
        string? focused;
        try
        {
            var service = ChatGoals.Open();
            choices = service.ListGoals(GoalCaller.ForHuman(scope, scope))
                .Where(row => command == ComposerCommand.GoalStatus ||
                    row.Goal.Status is GoalStatus.Active or GoalStatus.Blocked or GoalStatus.Backlog)
                .Where(row => !bareResume || ChatGoals.RunOf(row.Goal.Id) is { Started: true, State: not GoalRunState.Working })
                .ToArray();
            focused = runningGoal ?? service.GetBinding(scope);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            AcceptRequest();
            SetStatus(ex.Message);
            return true;
        }

        if (bareResume && choices.Count == 0) return false;
        AcceptRequest();
        Task ChooseAsync(GoalHeader row)
        {
            if (!ReferenceEquals(_chatStore, store) || store.ActiveId != chatId) return Task.CompletedTask;
            if (command == ComposerCommand.ResumeGoal)
                return StartChatGoalAsync(store, chatId, resumeRequest ?? $"Work toward goal: {row.Goal.Title}", SetStatus, row.Goal.Id);
            ShowGoalsBoard(row.Goal.Id);
            return Task.CompletedTask;
        }
        var target = choices.FirstOrDefault(row => row.Goal.Id == focused);
        if (target == null && choices.Count == 1) target = choices[0];
        if (target != null)
        {
            await ChooseAsync(target);
            return true;
        }
        if (choices.Count == 0)
        {
            SetStatus(command == ComposerCommand.ResumeGoal ? Loc.Text("There’s no goal to resume in this chat.") : Loc.Text("This chat has no goals yet."));
            return true;
        }
        var picker = new StackPanel { Spacing = 8 };
        foreach (var row in choices)
        {
            var button = UiKit.TextButton(row.Goal.Title);
            button.Click += async (_, _) => await ChooseAsync(row);
            picker.Children.Add(button);
        }
        ShowModal(command == ComposerCommand.ResumeGoal ? Loc.Text("Resume a goal") : Loc.Text("Goal status"), picker, requestClose: CloseModal);
        return true;
    }
}
