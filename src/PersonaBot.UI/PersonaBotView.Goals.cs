using System.Diagnostics;
using Automaton.Core.Models;
using Automaton.Core.Models.Goals;
using Automaton.Core.Services.Goals;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace PersonaBot;

public sealed partial class PersonaBotView
{
    private void ShowGoalsBoard() => ShowGoalsBoard(null);

    /// <summary>Opens the goals board; with <paramref name="openGoalId"/>, straight onto that goal's details.</summary>
    private void ShowGoalsBoard(string? openGoalId)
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

        var selected = openGoalId;
        bool enteringGoal = false, confirmingRemoval = false, refreshQueued = false;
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

        bool IsCurrentChat() => ReferenceEquals(_chatStore, store) && store.ActiveId == chat.Id;

        ChatRun? FindRun(string goalId)
        {
            var run = IsCurrentChat() ? _current : BackgroundRunFor(store, chat.Id);
            return run is { } && run.GoalId == goalId && !run.Finished.Task.IsCompleted ? run : null;
        }

        bool CanStart()
        {
            if (!ComposerReady || _chat is not { Guide: false } || !IsCurrentChat())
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
                if (goal.Status is not (GoalStatus.Active or GoalStatus.Blocked or GoalStatus.Backlog))
                    throw new GoalRuleException("This goal cannot be started in its current state.");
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
            enteringGoal = confirmingRemoval = false;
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
            var header = new WrapPanel { ItemSpacing = 8, LineSpacing = 8 };
            var chatName = GoalText(subtitle, 14, muted: true);
            chatName.VerticalAlignment = VerticalAlignment.Center;
            header.Children.Add(chatName);
            header.Children.Add(Button("Achieve goal", ShowStart, ButtonKind.Primary, UiIcons.Goals));
            if (rows.Any(row => row.Goal.Status == GoalStatus.Completed))
                header.Children.Add(Button("Clear achieved…", ConfirmClearAchieved));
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
                    grid.Children.Add(GoalCard(row, accent, GoalRunLabel(FindRun(row.Goal.Id)), () => Navigate(row.Goal.Id)));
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
            var run = FindRun(goal.Id);
            overview.Children.Add(GoalStatusBadge(goal.Status, accent, GoalRunLabel(run)));
            overview.Children.Add(GoalText(goal.Title, 25, bold: true));
            if (goal.Description != goal.Title) overview.Children.Add(GoalText(goal.Description, 14));
            overview.Children.Add(GoalProgressView(progress, GoalStatusBrush(goal.Status, accent)));
            if (!string.IsNullOrWhiteSpace(goal.ReviewSummary))
                overview.Children.Add(GoalText(goal.ReviewSummary, 13, muted: true));
            var actions = new WrapPanel { ItemSpacing = 8, LineSpacing = 8 };
            if (goal.Status is GoalStatus.Active or GoalStatus.Blocked or GoalStatus.Backlog)
            {
                if (run == null)
                {
                    var start = UiKit.TextButton("Start goal", ButtonKind.Primary);
                    start.Click += async (_, _) => await StartGoalAsync($"Work toward goal: {goal.Title}", goal);
                    actions.Children.Add(start);
                }
                else if (!run.Cancel.IsCancellationRequested)
                {
                    if (ReferenceEquals(run, _current) && !_pausePending)
                    {
                        if (_pauseReady)
                            actions.Children.Add(Button("Resume goal", () =>
                            {
                                if (FindRun(goal.Id) is { } live && ReferenceEquals(live, _current) &&
                                    !live.Cancel.IsCancellationRequested && _pauseReady)
                                    ResumeDesktop();
                            }, ButtonKind.Primary));
                        else
                        {
                            var pause = UiKit.TextButton("Pause goal");
                            pause.Click += async (_, _) =>
                            {
                                if (FindRun(goal.Id) is { } live && ReferenceEquals(live, _current) && !live.Cancel.IsCancellationRequested)
                                    await PauseDesktopAsync();
                            };
                            actions.Children.Add(pause);
                        }
                    }
                    actions.Children.Add(Button("Stop goal", () => StopGoalRun(goal.Id)));
                }
            }
            actions.Children.Add(Button("Delete goal…", () => ConfirmDelete(goal)));
            overview.Children.Add(actions);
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

            return body;
        }

        ChatRun? StopGoalRun(string id)
        {
            var run = FindRun(id);
            if (run == null) return null;
            run.Cancel.Cancel();
            NotifyGoalRunChanged(run);
            return run;
        }

        void ConfirmDelete(TrackedGoal goal)
        {
            ShowRemoval($"Delete “{goal.Title}”?",
                "This removes the goal, its tasks, criteria and activity. Any running work on this goal will stop.",
                "Delete goal", () => Navigate(goal.Id), async () =>
                {
                    if (StopGoalRun(goal.Id) is { } run) await run.Finished.Task;
                    if (Run(() => service.DeleteGoal(caller, goal.Id))) Navigate();
                });
        }

        void ConfirmClearAchieved() => ShowRemoval("Clear achieved goals?",
            "This removes achieved goals, their tasks, criteria and activity from this chat.",
            "Clear achieved goals", () => Navigate(), () =>
            {
                if (Run(() => service.ClearCompletedGoals(caller))) Navigate();
                return Task.CompletedTask;
            });

        void ShowRemoval(string title, string description, string verb, Action cancel, Func<Task> remove)
        {
            confirmingRemoval = true;
            var actions = new WrapPanel { ItemSpacing = 8, LineSpacing = 8 };
            actions.Children.Add(Button("Cancel", cancel));
            var confirm = UiKit.TextButton(verb, ButtonKind.Destroy);
            confirm.Click += async (_, _) =>
            {
                actions.IsEnabled = false;
                try { await remove(); }
                finally { actions.IsEnabled = true; }
            };
            actions.Children.Add(confirm);
            content.Content = new StackPanel
            {
                Spacing = 12,
                Children = { GoalText(title, 21, bold: true), UiKit.Hint(description), actions }
            };
            if (form.FindAncestorOfType<ScrollViewer>() is { } scroll) scroll.Offset = default;
        }

        void OnGoalChanged(string id) => Dispatcher.UIThread.Post(() =>
        {
            if (enteringGoal || confirmingRemoval || refreshQueued || !form.IsAttachedToVisualTree()) return;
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
                if (!enteringGoal && !confirmingRemoval && form.IsAttachedToVisualTree()) Run(Refresh);
            }, DispatcherPriority.Background);
        });
        form.AttachedToVisualTree += (_, _) =>
        {
            GoalTrackingService.GoalChanged += OnGoalChanged;
            GoalRunChanged += OnGoalChanged;
        };
        form.DetachedFromVisualTree += (_, _) =>
        {
            GoalTrackingService.GoalChanged -= OnGoalChanged;
            GoalRunChanged -= OnGoalChanged;
            RefreshGoalBar();
        };
        Run(Refresh);
        ShowModal("Goals", form, 1040, CloseModal);
    }

    private Action? _refreshGoalBar;
    private event Action<string>? GoalRunChanged;

    private void NotifyGoalRunChanged(ChatRun? run)
    {
        if (run?.GoalId is { } id) GoalRunChanged?.Invoke(id);
    }

    private string? GoalRunLabel(ChatRun? run)
    {
        if (run?.GoalId == null || run.Finished.Task.IsCompleted) return null;
        if (run.Cancel.IsCancellationRequested) return "Stopping";
        if (ReferenceEquals(run, _current) && _pausePending) return "Pausing";
        return run.Chat.Control.IsPaused ? "Paused" : "Working";
    }

    /// <summary>Shows or hides the active-goal bar for the open chat, after switching chats or changing goals.</summary>
    private void RefreshGoalBar() => _refreshGoalBar?.Invoke();

    /// <summary>
    /// Opens the active goal's details. Pulses while the goal is running.
    /// </summary>
    private Control BuildGoalBar()
    {
        var glow = new Border { CornerRadius = new CornerRadius(9), BorderThickness = new Thickness(1), Padding = new Thickness(12, 8) };
        var bar = new Button
        {
            Content = glow, IsVisible = false, Padding = new Thickness(0), Margin = new Thickness(14, 12, 14, 8),
            HorizontalAlignment = HorizontalAlignment.Stretch, Cursor = new Cursor(StandardCursorType.Hand),
            Template = new FuncControlTemplate<Button>((button, _) => new ContentPresenter
            {
                Name = "PART_ContentPresenter", [!ContentPresenter.ContentProperty] = button[!ContentControl.ContentProperty]
            })
        };
        ToolTip.SetTip(bar, "Open this goal");
        string? goalId = null;
        var colour = Color.Parse("#4F8CFF");
        var hovered = false;
        var queued = false;
        var working = false;
        var clock = Stopwatch.StartNew();

        void Paint()
        {
            // One slow beat every two seconds: the glow swells and the edge brightens, then both ease back.
            var beat = working ? 0.5 + 0.5 * Math.Sin(clock.Elapsed.TotalSeconds * Math.PI) : 0;
            glow.BoxShadow = new BoxShadows(new BoxShadow
            {
                Blur = 6 + 12 * beat, Spread = beat,
                Color = Color.FromArgb((byte)(60 + 120 * beat), colour.R, colour.G, colour.B)
            });
            glow.BorderBrush = new SolidColorBrush(colour, 0.55 + 0.45 * beat);
        }

        var pulse = new DispatcherTimer(TimeSpan.FromMilliseconds(50), DispatcherPriority.Background, (_, _) => Paint());
        pulse.Stop();

        void Fill()
        {
            // The persona's colour over the chat's dark surface, fading left to right.
            Color Tint(double amount) => Color.FromRgb(
                (byte)(0x16 + (colour.R - 0x16) * amount), (byte)(0x23 + (colour.G - 0x23) * amount), (byte)(0x3A + (colour.B - 0x3A) * amount));
            var lift = hovered ? 0.1 : 0;
            glow.Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
                GradientStops = { new GradientStop(Tint(0.34 + lift), 0), new GradientStop(Tint(0.12 + lift), 1) }
            };
        }

        void Refresh()
        {
            queued = false;
            GoalHeader? row = null;
            var store = _chatStore;
            if (!_preview && store != null && !string.IsNullOrEmpty(store.ActiveId))
            {
                try
                {
                    var scope = ChatGoals.ScopeId(store.ProjectId, store.ActiveId);
                    var service = ChatGoals.Open();
                    var active = service.ListGoals(GoalCaller.ForHuman(scope, scope), GoalStatus.Active);
                    // The goal this chat last worked toward comes first when several are active.
                    var bound = active.Count > 1 ? service.GetBinding(scope) : null;
                    row = active.FirstOrDefault(item => item.Goal.Id == bound) ?? active.FirstOrDefault();
                }
                catch (Exception ex) when (ex is GoalRuleException or GoalNotFoundException or ArgumentException
                    or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
                {
                    // An unreadable goal store must not stop the chat showing.
                    Trace.TraceWarning($"PersonaBotView.RefreshGoalBar: {ex.Message}");
                }
            }
            if (row?.Goal.Id != goalId) Trace.WriteLine($"PersonaBotView.RefreshGoalBar: active goal is now {row?.Goal.Id ?? "(none)"}");
            goalId = row?.Goal.Id;
            bar.IsVisible = row != null;
            if (row == null)
            {
                pulse.Stop();
                return;
            }
            var state = _current?.GoalId == goalId ? GoalRunLabel(_current) : null;
            working = state == "Working";
            if (working && bar.IsAttachedToVisualTree()) pulse.Start();
            else pulse.Stop();

            if (!Color.TryParse(_persona.Colour, out colour)) colour = Color.Parse("#4F8CFF");
            var accent = new SolidColorBrush(colour);
            var icon = UiIcons.Icon(UiIcons.Goals, accent, 18);
            icon.VerticalAlignment = VerticalAlignment.Center;
            var caption = state == null ? "Active goal" : $"Goal {state.ToLowerInvariant()}";
            var label = GoalText(caption, 12, bold: true);
            label.Foreground = accent;
            label.VerticalAlignment = VerticalAlignment.Center;
            var progress = GoalText(row.Progress.Total == 0 ? "No plan yet" : $"{row.Progress.Done}/{row.Progress.Total} tasks", 12, muted: true);
            progress.TextWrapping = TextWrapping.NoWrap;
            progress.VerticalAlignment = VerticalAlignment.Center;
            var arrow = UiIcons.Icon(UiIcons.ChevronRight, Brush("#A9B5CC"), 14);
            arrow.VerticalAlignment = VerticalAlignment.Center;
            var title = GoalText(row.Goal.Title, 14, bold: true);
            title.TextWrapping = TextWrapping.NoWrap;
            title.TextTrimming = TextTrimming.CharacterEllipsis;
            title.VerticalAlignment = VerticalAlignment.Center;
            var line = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto,Auto"), ColumnSpacing = 8 };
            Control[] cells = [icon, label, title, progress, arrow];
            for (var column = 0; column < cells.Length; column++)
            {
                Grid.SetColumn(cells[column], column);
                line.Children.Add(cells[column]);
            }
            glow.Child = line;
            AutomationProperties.SetName(bar, $"{caption}: {row.Goal.Title}, {row.Progress.Describe()}. Open goal.");
            Fill();
            Paint();
        }

        void OnGoalChanged(string _) => Dispatcher.UIThread.Post(() =>
        {
            // A working run changes its goal often: one repaint covers a burst of changes.
            if (queued || !bar.IsAttachedToVisualTree()) return;
            queued = true;
            Dispatcher.UIThread.Post(Refresh, DispatcherPriority.Background);
        });

        bar.Click += (_, _) =>
        {
            Trace.WriteLine($"PersonaBotView.GoalBar: clicked, opening goal {goalId ?? "(none)"}");
            ShowGoalsBoard(goalId);
        };
        bar.PointerEntered += (_, _) => { hovered = true; Fill(); };
        bar.PointerExited += (_, _) => { hovered = false; Fill(); };
        bar.AttachedToVisualTree += (_, _) =>
        {
            GoalTrackingService.GoalChanged += OnGoalChanged;
            GoalRunChanged += OnGoalChanged;
            _refreshGoalBar = Refresh;
            Refresh();
        };
        bar.DetachedFromVisualTree += (_, _) =>
        {
            GoalTrackingService.GoalChanged -= OnGoalChanged;
            GoalRunChanged -= OnGoalChanged;
            if (_refreshGoalBar == Refresh) _refreshGoalBar = null;
            pulse.Stop();
        };
        return bar;
    }

    private sealed class GoalCardGrid : UniformGrid
    {
        protected override Size MeasureOverride(Size availableSize)
        {
            Columns = availableSize.Width >= 830 ? 3 : availableSize.Width >= 535 ? 2 : 1;
            return base.MeasureOverride(availableSize);
        }
    }

    private static Button GoalCard(GoalHeader row, IBrush accent, string? runLabel, Action open)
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
        var status = GoalStatusBadge(goal.Status, accent, runLabel);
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
        AutomationProperties.SetName(card, $"{goal.Title}, {GoalStatusLabel(goal.Status, runLabel)}, {row.Progress.Describe()}");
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

    private static Control GoalStatusBadge(GoalStatus status, IBrush accent, string? runLabel)
    {
        var label = GoalText(GoalStatusLabel(status, runLabel), 12, bold: true);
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

    private static string GoalStatusLabel(GoalStatus status, string? runLabel) => status switch
    {
        GoalStatus.Active => runLabel ?? "Ready to start", GoalStatus.AwaitingReview => "Awaiting review",
        GoalStatus.Completed => "Achieved", _ => status.ToString()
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
