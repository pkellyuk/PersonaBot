using Automaton.Core.Models;
using Automaton.Core.Models.Goals;
using Automaton.Core.Services.Goals;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace PersonaBot;

public sealed partial class PersonaBotView
{
    private void ShowGoalsBoard()
    {
        var store = _chatStore;
        var chat = store?.Chats.FirstOrDefault(item => item.Id == store.ActiveId);
        if (store == null || chat == null || _preview)
        {
            ShowModal("Goals", UiKit.Hint("Open a saved chat to track goals."));
            return;
        }

        var scope = ChatGoals.ScopeId(store.ProjectId, chat.Id);
        var caller = GoalCaller.ForHuman(scope, scope);
        var service = ChatGoals.Open();
        var form = new StackPanel { Spacing = 12 };
        var error = new TextBlock { Foreground = Brushes.Salmon, TextWrapping = TextWrapping.Wrap, IsVisible = false };
        var content = new ContentControl();
        form.Children.Add(error);
        form.Children.Add(content);

        string? selected = null;
        bool enteringGoal = false, confirmingDelete = false, refreshQueued = false;
        var visibleGoalIds = new HashSet<string>(StringComparer.Ordinal);
        var accent = Brush(_persona.Colour);
        var subtitle = $"{_persona.Name}  ·  {chat.Title}";

        void ReportError(string? message)
        {
            error.Text = message;
            error.IsVisible = message != null;
        }

        bool Run(Action action)
        {
            try { ReportError(null); action(); return true; }
            catch (Exception ex) when (ex is GoalRuleException or GoalNotFoundException or ArgumentException
                or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
            {
                ReportError(ex.Message);
                return false;
            }
        }

        bool CanStart()
        {
            if (!ComposerReady || _chat is not { Guide: false } || !ReferenceEquals(_chatStore, store) || store.ActiveId != chat.Id)
            {
                ReportError("Open this chat outside Guide Me to start its goal.");
                return false;
            }
            if (_run != null || _pausePending || _manualInput.CurrentCount == 0)
            {
                ReportError("Wait for the current instruction to finish or stop it first.");
                return false;
            }
            return true;
        }

        async Task StartGoalAsync(string outcome, TrackedGoal? goal = null)
        {
            if (!CanStart()) return;
            if (!Run(() =>
            {
                if (goal == null)
                    goal = service.CreateGoal(caller, new GoalDraft
                    {
                        Description = outcome,
                        WorkingFolder = GuestAccount.For(_persona, CurrentProfile).Home
                    });
                else
                    goal = service.GetGoal(caller, goal.Id);
                if (goal.Status is GoalStatus.Completed or GoalStatus.Cancelled)
                    throw new GoalRuleException("This goal has already ended.");
                if (goal.Status != GoalStatus.Active)
                    goal = service.SetGoalStatus(caller, goal.Id, GoalStatus.Active);
                service.Bind(caller, scope, goal.Id);
            })) return;
            CloseModal();
            await StartRunAsync(outcome, null, goalId: goal!.Id);
        }

        void Navigate(string? id = null)
        {
            selected = id;
            enteringGoal = confirmingDelete = false;
            Run(Refresh);
            if (form.FindAncestorOfType<ScrollViewer>() is { } scroll) scroll.Offset = default;
        }

        void ShowStart()
        {
            if (!CanStart()) return;
            enteringGoal = true;
            var input = new TextBox
            {
                PlaceholderText = "Describe the outcome you want PersonaBot to reach",
                AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 100
            };
            var start = UiKit.TextButton("Start goal", ButtonKind.Primary);
            start.IsEnabled = false;
            input.TextChanged += (_, _) => start.IsEnabled = !string.IsNullOrWhiteSpace(input.Text);
            start.Click += async (_, _) =>
            {
                if (!string.IsNullOrWhiteSpace(input.Text)) await StartGoalAsync(input.Text.Trim());
            };
            content.Content = new StackPanel
            {
                Spacing = 12,
                Children =
                {
                    GoalText("Achieve goal", 21, bold: true),
                    UiKit.Hint("PersonaBot will track progress in this chat and keep working until the goal is achieved, blocked, or paused."),
                    input,
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children =
                        { start, Button("Cancel", () => Navigate()) } }
                }
            };
            input.Focus();
        }

        void Refresh()
        {
            if (selected is { } id)
            {
                try { content.Content = Details(service.GetGoal(caller, id)); return; }
                catch (GoalNotFoundException) { selected = null; }
            }
            var rows = service.ListGoals(caller).OrderBy(row => GoalBoardOrder(row.Goal.Status)).ToList();
            visibleGoalIds = rows.Select(row => row.Goal.Id).ToHashSet(StringComparer.Ordinal);
            var start = Button("Achieve goal", ShowStart, ButtonKind.Primary, UiIcons.Goals);
            var header = new DockPanel();
            DockPanel.SetDock(start, Dock.Right);
            header.Children.Add(start);
            var chatName = GoalText(subtitle, 14, muted: true);
            chatName.VerticalAlignment = VerticalAlignment.Center;
            chatName.Margin = new Thickness(0, 0, 12, 0);
            header.Children.Add(chatName);
            var board = new StackPanel { Spacing = 15 };
            board.Children.Add(header);
            if (rows.Count == 0)
            {
                board.Children.Add(GoalSurface(new StackPanel
                {
                    Spacing = 7,
                    Children = { UiIcons.Icon(UiIcons.Goals, accent, 24), GoalText("No goals yet", 18, bold: true),
                        UiKit.Hint("Set an outcome with Achieve goal, or ask PersonaBot to track one in this chat.") }
                }, new Thickness(22)));
            }
            else
            {
                var grid = new GoalCardGrid { ColumnSpacing = 12, RowSpacing = 12 };
                foreach (var row in rows)
                    grid.Children.Add(GoalCard(row, accent, () => Navigate(row.Goal.Id)));
                board.Children.Add(grid);
            }
            content.Content = board;
        }

        Control Details(TrackedGoal goal)
        {
            var progress = GoalProgress.For(goal);
            var body = new StackPanel { Spacing = 14 };
            body.Children.Add(Button("All goals", () => Navigate(), ButtonKind.Secondary, UiIcons.ChevronLeft));
            var overview = new StackPanel { Spacing = 8 };
            overview.Children.Add(GoalStatusBadge(goal.Status, accent));
            overview.Children.Add(GoalText(goal.Title, 25, bold: true));
            if (goal.Description != goal.Title) overview.Children.Add(GoalText(goal.Description, 14));
            overview.Children.Add(GoalProgressView(progress, GoalStatusBrush(goal.Status, accent)));
            if (!string.IsNullOrWhiteSpace(goal.ReviewSummary))
                overview.Children.Add(GoalText(goal.ReviewSummary, 13, muted: true));
            body.Children.Add(GoalSurface(overview, new Thickness(16)));

            var tasks = new StackPanel { Spacing = 8 };
            foreach (var task in goal.Tasks)
            {
                var status = task.Status switch
                {
                    GoalTaskStatus.Todo => "To do", GoalTaskStatus.Doing => "In progress", _ => task.Status.ToString()
                };
                var notes = new[] { task.BlockedReason, task.Note, task.Evidence }
                    .Where(text => !string.IsNullOrWhiteSpace(text)).Distinct();
                tasks.Children.Add(GoalDetailRow($"{task.ShortId}  ·  {status}", task.Description, string.Join("\n", notes)));
            }
            body.Children.Add(GoalSection("Tasks", tasks, "No tasks recorded."));

            var criteria = new StackPanel { Spacing = 8 };
            foreach (var criterion in goal.Criteria)
                criteria.Children.Add(GoalDetailRow($"{criterion.ShortId}  ·  {criterion.Status}", criterion.Description,
                    string.Join("\n", new[] { criterion.CheckCommand, criterion.Evidence }.Where(s => !string.IsNullOrWhiteSpace(s)))));
            body.Children.Add(GoalSection("Success criteria", criteria, "No criteria recorded."));

            var journal = new StackPanel { Spacing = 8 };
            foreach (var entry in service.ReadJournal(caller, goal.Id, maxEntries: 20))
                journal.Children.Add(GoalDetailRow($"{entry.CreatedAt.ToLocalTime():g}  ·  {entry.Kind}", entry.Content));
            body.Children.Add(GoalSection("Activity", journal, "No activity recorded."));

            var actions = new WrapPanel { ItemSpacing = 8, LineSpacing = 8 };
            if (goal.Status is GoalStatus.Active or GoalStatus.Blocked or GoalStatus.Backlog)
            {
                var resume = UiKit.TextButton("Continue goal", ButtonKind.Primary);
                resume.Click += async (_, _) => await StartGoalAsync($"Continue goal: {goal.Title}", goal);
                actions.Children.Add(resume);
            }
            actions.Children.Add(Button("Delete goal…", () => ConfirmDelete(goal)));
            body.Children.Add(actions);
            return body;
        }

        void ConfirmDelete(TrackedGoal goal)
        {
            confirmingDelete = true;
            var actions = new WrapPanel { ItemSpacing = 8, LineSpacing = 8 };
            actions.Children.Add(Button("Keep goal", () => Navigate(goal.Id)));
            actions.Children.Add(Button("Delete goal", () =>
            {
                if (Run(() => service.DeleteGoal(caller, goal.Id))) Navigate();
            }, ButtonKind.Destroy));
            content.Content = new StackPanel
            {
                Spacing = 12,
                Children = { GoalText($"Delete “{goal.Title}”?", 21, bold: true),
                    UiKit.Hint("This also removes its tasks, criteria and activity from the chat."), actions }
            };
            if (form.FindAncestorOfType<ScrollViewer>() is { } scroll) scroll.Offset = default;
        }

        void OnGoalChanged(string id) => Dispatcher.UIThread.Post(() =>
        {
            if (enteringGoal || confirmingDelete || refreshQueued || !form.IsAttachedToVisualTree()) return;
            if (selected != null && selected != id) return;
            if (selected == null && !visibleGoalIds.Contains(id))
            {
                var belongsHere = false;
                if (!Run(() => belongsHere = service.FindProjectOfGoal(id) == scope) || !belongsHere) return;
            }
            refreshQueued = true;
            Dispatcher.UIThread.Post(() =>
            {
                refreshQueued = false;
                if (!enteringGoal && !confirmingDelete && form.IsAttachedToVisualTree()) Run(Refresh);
            }, DispatcherPriority.Background);
        });
        form.AttachedToVisualTree += (_, _) => GoalTrackingService.GoalChanged += OnGoalChanged;
        form.DetachedFromVisualTree += (_, _) => GoalTrackingService.GoalChanged -= OnGoalChanged;
        Run(Refresh);
        ShowModal("Goals", form, 1040, CloseModal);
    }

    private sealed class GoalCardGrid : UniformGrid
    {
        protected override Size MeasureOverride(Size availableSize)
        {
            Columns = availableSize.Width >= 830 ? 3 : availableSize.Width >= 535 ? 2 : 1;
            return base.MeasureOverride(availableSize);
        }
    }

    private static Button GoalCard(GoalHeader row, IBrush accent, Action open)
    {
        var goal = row.Goal;
        var title = GoalText(goal.Title, 17, bold: true);
        title.MaxLines = 2;
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        var description = GoalText(goal.Description == goal.Title ? "" : goal.Description, 13, muted: true);
        description.MinHeight = 34;
        description.MaxLines = 2;
        description.TextTrimming = TextTrimming.CharacterEllipsis;
        var heading = new DockPanel();
        var status = GoalStatusBadge(goal.Status, accent);
        DockPanel.SetDock(status, Dock.Left);
        heading.Children.Add(status);
        var arrow = UiIcons.Icon(UiIcons.ChevronRight, Brush("#8E9AB3"), 14);
        arrow.HorizontalAlignment = HorizontalAlignment.Right;
        heading.Children.Add(arrow);
        var body = new StackPanel { Spacing = 10, Children =
            { heading, title, description, GoalProgressView(row.Progress, GoalStatusBrush(goal.Status, accent)) } };
        var card = new Button
        {
            Content = body, Padding = new Thickness(14), HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Top, Background = Brush("#16233A"),
            BorderBrush = Brush("#2A3853"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(9),
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        AutomationProperties.SetName(card, $"{goal.Title}, {GoalStatusLabel(goal.Status)}, {row.Progress.Describe()}");
        card.Click += (_, _) => open();
        return card;
    }

    private static Control GoalProgressView(GoalProgress progress, IBrush colour)
    {
        var tasks = progress.Total == 0 ? "No plan yet" : $"{progress.Done}/{progress.Total} tasks finished";
        var panel = new StackPanel { Spacing = 6 };
        if (progress.Percent is { } percent)
            panel.Children.Add(new ProgressBar
            {
                Value = percent, Height = 5, MinHeight = 0, Foreground = colour, Background = Brush("#0B1222"),
                HorizontalAlignment = HorizontalAlignment.Stretch
            });
        var counts = new WrapPanel { ItemSpacing = 12, LineSpacing = 4 };
        counts.Children.Add(GoalText(tasks, 12, muted: true));
        if (progress.CriteriaTotal > 0)
            counts.Children.Add(GoalText($"{progress.CriteriaMet}/{progress.CriteriaTotal} criteria met", 12, muted: true));
        panel.Children.Add(counts);
        return panel;
    }

    private static Control GoalStatusBadge(GoalStatus status, IBrush accent)
    {
        var label = GoalText(GoalStatusLabel(status), 12, bold: true);
        label.Foreground = GoalStatusBrush(status, accent);
        return new Border { Child = label, Padding = new Thickness(8, 4), CornerRadius = new CornerRadius(5),
            Background = Brush("#0B1222"), HorizontalAlignment = HorizontalAlignment.Left };
    }

    private static IBrush GoalStatusBrush(GoalStatus status, IBrush accent) => status switch
    {
        GoalStatus.Active => accent,
        GoalStatus.Completed => Brush("#70D7B8"),
        GoalStatus.Blocked or GoalStatus.AwaitingReview => Brush("#F4BF73"),
        _ => Brush("#A9B5CC")
    };

    private static string GoalStatusLabel(GoalStatus status) => status switch
    {
        GoalStatus.AwaitingReview => "Awaiting review", GoalStatus.Completed => "Achieved", _ => status.ToString()
    };

    private static int GoalBoardOrder(GoalStatus status) => status switch
    {
        GoalStatus.Active => 0, GoalStatus.Blocked or GoalStatus.AwaitingReview => 1,
        GoalStatus.Backlog => 2, GoalStatus.Completed => 3, _ => 4
    };

    private static Control GoalSection(string title, StackPanel entries, string empty)
    {
        if (entries.Children.Count == 0) entries.Children.Add(UiKit.Hint(empty));
        return new StackPanel { Spacing = 7, Children = { GoalText(title, 16, bold: true), entries } };
    }

    private static Control GoalDetailRow(string label, string description, string? evidence = null)
    {
        var row = new StackPanel { Spacing = 4, Children =
            { GoalText(label, 12, muted: true), GoalText(description, 14) } };
        if (!string.IsNullOrWhiteSpace(evidence)) row.Children.Add(GoalText(evidence, 12, muted: true));
        return GoalSurface(row, new Thickness(12, 8));
    }

    private static Border GoalSurface(Control body, Thickness padding) => new()
    {
        Child = body, Padding = padding, CornerRadius = new CornerRadius(9), Background = Brush("#16233A"),
        BorderBrush = Brush("#2A3853"), BorderThickness = new Thickness(1)
    };

    private static TextBlock GoalText(string text, double size, bool bold = false, bool muted = false) => new()
    {
        Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap,
        FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal,
        Foreground = Brush(muted ? "#A9B5CC" : "#E6EDF8")
    };
}
