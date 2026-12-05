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
            ShowModal(Loc.Text("Goals"), UiKit.Hint(Loc.Text("Open a saved chat to track goals.")));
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
        var criterionDraft = "";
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

        bool CanStart() => CheckGoalStart(store, chat.Id, ReportError);

        Task StartGoalAsync(string outcome, TrackedGoal? goal = null, IReadOnlyList<string>? criteria = null) =>
            StartChatGoalAsync(store, chat.Id, outcome, ReportError, goal?.Id, criteria);

        void Navigate(string? id = null)
        {
            selected = id;
            enteringGoal = confirmingRemoval = false;
            criterionDraft = "";
            Run(Refresh);
            if (form.FindAncestorOfType<ScrollViewer>() is { } scroll) scroll.Offset = default;
        }

        void ShowStart()
        {
            if (!CanStart()) return;
            enteringGoal = true;
            var input = new TextBox
            {
                PlaceholderText = Loc.Text("Describe the outcome you want PersonaBot to reach"),
                AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 100
            };
            var criteria = new TextBox
            {
                PlaceholderText = Loc.Text("One per line, for example: The order confirmation page shows an order number"),
                AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 90
            };
            var suggest = UiKit.TextButton(Loc.Text("Suggest criteria"), ButtonKind.Secondary);
            var suggesting = UiKit.Hint("");
            suggesting.VerticalAlignment = VerticalAlignment.Center;
            var start = UiKit.TextButton(Loc.Text("Start goal"), ButtonKind.Primary);
            start.IsEnabled = suggest.IsEnabled = false;
            var drafting = false;
            input.TextChanged += (_, _) =>
            {
                start.IsEnabled = !string.IsNullOrWhiteSpace(input.Text);
                suggest.IsEnabled = start.IsEnabled && !drafting;
            };
            suggest.Click += async (_, _) =>
            {
                var outcome = input.Text?.Trim();
                if (string.IsNullOrEmpty(outcome) || drafting) return;
                drafting = true;
                suggest.IsEnabled = false;
                suggesting.Text = Loc.Text("Drafting criteria…");
                ReportError(null);
                try
                {
                    var drafted = await ChatGoals.SuggestCriteriaAsync(_settings, outcome, _lifetime.Token);
                    // Keep what the person has already written, and add only what is new.
                    var lines = ChatGoals.ParseCriteria(criteria.Text).Concat(drafted).Distinct(StringComparer.Ordinal);
                    criteria.Text = string.Join("\n", lines);
                    suggesting.Text = drafted.Count == 0 ? Loc.Text("No criteria came back. Write your own above.") : Loc.Text("Edit these until they say what you mean.");
                }
                catch (OperationCanceledException) { suggesting.Text = ""; }
                catch (Exception ex)
                {
                    Trace.TraceWarning($"PersonaBotView.ShowGoalsBoard: criteria could not be drafted: {ex.Message}");
                    suggesting.Text = "";
                    ReportError(Loc.Format("Criteria could not be drafted: {0}", ex.Message));
                }
                finally
                {
                    drafting = false;
                    suggest.IsEnabled = !string.IsNullOrWhiteSpace(input.Text);
                }
            };
            start.Click += async (_, _) =>
            {
                if (!string.IsNullOrWhiteSpace(input.Text))
                    await StartGoalAsync(input.Text.Trim(), null, ChatGoals.ParseCriteria(criteria.Text));
            };
            content.Content = new StackPanel
            {
                Spacing = 12,
                Children =
                {
                    GoalText(Loc.Text("Achieve goal"), 21, bold: true),
                    UiKit.Hint(Loc.Text("PersonaBot will track progress in this chat and keep working until the goal is achieved, blocked, or paused.")),
                    input,
                    GoalText(Loc.Text("Success criteria"), 16, bold: true),
                    UiKit.Hint(Loc.Text("Say how you will know the goal is achieved. PersonaBot must prove each one as written and cannot reword or remove them. Leave this empty to let it write its own.")),
                    criteria,
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { suggest, suggesting } },
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children =
                        { start, Button(Loc.Text("Cancel"), () => Navigate()) } }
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
            header.Children.Add(Button(Loc.Text("Achieve goal"), ShowStart, ButtonKind.Primary, UiIcons.Goals));
            if (rows.Any(row => row.Goal.Status == GoalStatus.Completed))
                header.Children.Add(Button(Loc.Text("Clear achieved…"), ConfirmClearAchieved));
            var board = new StackPanel { Spacing = 15 };
            board.Children.Add(header);
            if (rows.Count == 0)
            {
                board.Children.Add(GoalSurface(new StackPanel
                {
                    Spacing = 7,
                    Children = { UiIcons.Icon(UiIcons.Goals, accent, 24), GoalText(Loc.Text("No goals yet"), 18, bold: true),
                        UiKit.Hint(Loc.Text("Set an outcome with Achieve goal, or ask PersonaBot to track one in this chat.")) }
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
            body.Children.Add(Button(Loc.Text("All goals"), () => Navigate(), ButtonKind.Secondary, UiIcons.ChevronLeft));
            var overview = new StackPanel { Spacing = 8 };
            var run = FindRun(goal.Id);
            overview.Children.Add(GoalStatusBadge(goal, accent, GoalRunLabel(run)));
            if (run == null && goal.Status == GoalStatus.Active && ChatGoals.RunOf(goal.Id) is { State: not GoalRunState.Working, Reason: { } reason })
                overview.Children.Add(GoalText(reason, 13, muted: true));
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
                    var start = UiKit.TextButton(Loc.Text("Start goal"), ButtonKind.Primary);
                    start.Click += async (_, _) => await StartGoalAsync($"Work toward goal: {goal.Title}", goal);
                    actions.Children.Add(start);
                }
                else if (!run.Cancel.IsCancellationRequested)
                {
                    if (ReferenceEquals(run, _current) && !_pausePending)
                    {
                        if (_pauseReady)
                            actions.Children.Add(Button(Loc.Text("Resume goal"), () =>
                            {
                                if (FindRun(goal.Id) is { } live && ReferenceEquals(live, _current) &&
                                    !live.Cancel.IsCancellationRequested && _pauseReady)
                                    ResumeDesktop();
                            }, ButtonKind.Primary));
                        else
                        {
                            var pause = UiKit.TextButton(Loc.Text("Pause goal"));
                            pause.Click += async (_, _) =>
                            {
                                if (FindRun(goal.Id) is { } live && ReferenceEquals(live, _current) && !live.Cancel.IsCancellationRequested)
                                    await PauseDesktopAsync();
                            };
                            actions.Children.Add(pause);
                        }
                    }
                    actions.Children.Add(Button(Loc.Text("Stop goal"), () => StopGoalRun(goal.Id)));
                }
            }
            actions.Children.Add(Button(Loc.Text("Delete goal…"), () => ConfirmDelete(goal)));
            overview.Children.Add(actions);
            body.Children.Add(GoalSurface(overview, new Thickness(16)));

            var tasks = new StackPanel { Spacing = 8 };
            foreach (var task in goal.Tasks)
            {
                var status = task.Status switch
                {
                    GoalTaskStatus.Todo => Loc.Text("To do"), GoalTaskStatus.Doing => Loc.Text("In progress"), GoalTaskStatus.Done => Loc.Text("Done"),
                    GoalTaskStatus.Blocked => Loc.Text("Blocked"), GoalTaskStatus.Skipped => Loc.Text("Skipped"), _ => task.Status.ToString()
                };
                var notes = new[] { task.BlockedReason, task.Note, task.Evidence }
                    .Where(text => !string.IsNullOrWhiteSpace(text)).Distinct();
                tasks.Children.Add(GoalDetailRow($"{task.ShortId}  ·  {status}", task.Description, string.Join("\n", notes)));
            }
            body.Children.Add(GoalSection(Loc.Text("Tasks"), tasks, Loc.Text("No tasks recorded.")));

            var criteria = new StackPanel { Spacing = 8 };
            var open = goal.Status is not (GoalStatus.Completed or GoalStatus.Cancelled);
            foreach (var criterion in goal.Criteria)
            {
                var met = criterion.Status == GoalCriterionStatus.NotMet ? Loc.Text("Not met") : criterion.Status.ToString();
                var author = criterion.Author == GoalAuthor.Model ? Loc.Text("set by PersonaBot") : Loc.Text("set by you");
                var row = GoalDetailRow($"{criterion.ShortId}  ·  {met}  ·  {author}", criterion.Description,
                    string.Join("\n", new[] { criterion.CheckCommand, criterion.Evidence }.Where(s => !string.IsNullOrWhiteSpace(s))));
                if (!open)
                {
                    criteria.Children.Add(row);
                    continue;
                }
                var remove = Button(Loc.Text("Remove"), () =>
                {
                    if (Run(() => service.RemoveCriterion(caller, goal.Id, criterion.ShortId))) Run(Refresh);
                });
                AutomationProperties.SetName(remove, Loc.Format("Remove criterion {0}", criterion.ShortId));
                remove.VerticalAlignment = VerticalAlignment.Center;
                remove.Margin = new Thickness(8, 0, 0, 0);
                DockPanel.SetDock(remove, Dock.Right);
                criteria.Children.Add(new DockPanel { Children = { remove, row } });
            }
            body.Children.Add(GoalSection(Loc.Text("Success criteria"), criteria, Loc.Text("No criteria recorded.")));
            if (open)
            {
                // The person's own criteria: PersonaBot has to prove these as written.
                var add = new TextBox { PlaceholderText = Loc.Text("Add a success criterion"), Text = criterionDraft };
                var addButton = UiKit.TextButton(Loc.Text("Add criterion"), ButtonKind.Secondary);
                addButton.IsEnabled = criterionDraft.Trim().Length > 0;
                add.TextChanged += (_, _) =>
                {
                    criterionDraft = add.Text ?? "";
                    addButton.IsEnabled = criterionDraft.Trim().Length > 0;
                };
                addButton.Click += (_, _) =>
                {
                    var text = criterionDraft.Trim();
                    if (text.Length == 0 || !Run(() => service.AddCriterion(caller, goal.Id, new GoalCriterionDraft { Description = text }))) return;
                    criterionDraft = "";
                    Run(Refresh);
                };
                Grid.SetColumn(addButton, 1);
                body.Children.Add(new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8, Children = { add, addButton } });
            }

            var journal = new StackPanel { Spacing = 8 };
            foreach (var entry in service.ReadJournal(caller, goal.Id, maxEntries: 20))
                journal.Children.Add(GoalDetailRow($"{entry.CreatedAt.ToLocalTime():g}  ·  {entry.Kind}", entry.Content));
            body.Children.Add(GoalSection(Loc.Text("Activity"), journal, Loc.Text("No activity recorded.")));

            return body;
        }

        ChatRun? StopGoalRun(string id)
        {
            var run = FindRun(id);
            if (run == null) return null;
            run.Cancel.Cancel();
            NotifyRunChanged(run);
            return run;
        }

        void ConfirmDelete(TrackedGoal goal)
        {
            ShowRemoval(Loc.Format("Delete “{0}”?", goal.Title),
                Loc.Text("This removes the goal, its tasks, criteria and activity. Any running work on this goal will stop."),
                Loc.Text("Delete goal"), () => Navigate(goal.Id), async () =>
                {
                    if (StopGoalRun(goal.Id) is { } run) await run.Finished.Task;
                    if (Run(() => service.DeleteGoal(caller, goal.Id))) Navigate();
                });
        }

        void ConfirmClearAchieved() => ShowRemoval(Loc.Text("Clear achieved goals?"),
            Loc.Text("This removes achieved goals, their tasks, criteria and activity from this chat."),
            Loc.Text("Clear achieved goals"), () => Navigate(), () =>
            {
                if (Run(() => service.ClearCompletedGoals(caller))) Navigate();
                return Task.CompletedTask;
            });

        void ShowRemoval(string title, string description, string verb, Action cancel, Func<Task> remove)
        {
            confirmingRemoval = true;
            var actions = new WrapPanel { ItemSpacing = 8, LineSpacing = 8 };
            actions.Children.Add(Button(Loc.Text("Cancel"), cancel));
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
            // A half-typed criterion is not thrown away by a repaint.
            if (enteringGoal || confirmingRemoval || refreshQueued || criterionDraft.Length > 0 || !form.IsAttachedToVisualTree()) return;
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
                if (!enteringGoal && !confirmingRemoval && criterionDraft.Length == 0 && form.IsAttachedToVisualTree()) Run(Refresh);
            }, DispatcherPriority.Background);
        });
        form.AttachedToVisualTree += (_, _) =>
        {
            GoalTrackingService.GoalChanged += OnGoalChanged;
            GoalRunChanged += OnGoalChanged;
            ChatGoals.RunStateChanged += OnGoalChanged;
        };
        form.DetachedFromVisualTree += (_, _) =>
        {
            GoalTrackingService.GoalChanged -= OnGoalChanged;
            GoalRunChanged -= OnGoalChanged;
            ChatGoals.RunStateChanged -= OnGoalChanged;
            RefreshGoalBar();
        };
        Run(Refresh);
        ShowModal(Loc.Text("Goals"), form, 1040, CloseModal);
    }

    private bool CheckGoalStart(ChatStore store, string chatId, Action<string> report)
    {
        if (!ComposerReady || _chat is not { Guide: false } || !ReferenceEquals(_chatStore, store) || store.ActiveId != chatId)
        {
            report(Loc.Text("Open this chat outside Guide Me to start its goal."));
            return false;
        }
        if (_run != null || _pausePending || _manualInput.CurrentCount == 0)
        {
            report(Loc.Text("Wait for the current instruction to finish or stop it first."));
            return false;
        }
        return true;
    }

    private async Task StartChatGoalAsync(ChatStore store, string chatId, string outcome, Action<string> report,
        string? goalId = null, IReadOnlyList<string>? criteria = null, Action<BookingOutcome, string?>? managedRunEnded = null)
    {
        if (!CheckGoalStart(store, chatId, report)) return;
        try
        {
            var scope = ChatGoals.ScopeId(store.ProjectId, chatId);
            var caller = GoalCaller.ForHuman(scope, scope);
            var service = ChatGoals.Open();
            var goal = goalId == null
                ? service.CreateGoal(caller, new GoalDraft
                {
                    Description = outcome,
                    WorkingFolder = GuestAccount.For(_persona, CurrentProfile).Home,
                    Criteria = (criteria ?? []).Select(text => new GoalCriterionDraft { Description = text }).ToList()
                })
                : service.GetGoal(caller, goalId);
            if (goal.Status is not (GoalStatus.Active or GoalStatus.Blocked or GoalStatus.Backlog))
                throw new GoalRuleException(Loc.Text("This goal cannot be started in its current state."));
            if (goal.Status != GoalStatus.Active)
                service.SetGoalStatus(caller, goal.Id, GoalStatus.Active);
            service.Bind(caller, scope, goal.Id);
            if (managedRunEnded == null) CloseModal();
            await StartRunAsync(outcome, null, goalId: goal.Id, ended: managedRunEnded, managedGoal: managedRunEnded != null);
        }
        catch (Exception ex) when (ex is GoalRuleException or GoalNotFoundException or ArgumentException
            or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            report(ex.Message);
        }
    }

    private Action? _refreshGoalBar;
    private event Action<string>? GoalRunChanged;

    private string? GoalRunLabel(ChatRun? run)
    {
        if (run?.GoalId == null || run.Finished.Task.IsCompleted) return null;
        return RunStatus(run).Label;
    }

    /// <summary>Shows or hides the active-goal bar for the open chat, after switching chats or changing goals.</summary>
    private void RefreshGoalBar() => _refreshGoalBar?.Invoke();

    /// <summary>
    /// A glowing bar above the transcript while the open chat has an active goal. It names the goal and opens its
    /// details when pressed: green and pulsing while a run works on it, amber while paused, red once stopped.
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
        ToolTip.SetTip(bar, Loc.Text("Open this goal"));
        string? goalId = null;
        var colour = Color.Parse("#4F8CFF");
        var hovered = false;
        var queued = false;
        var working = false;
        var clock = Stopwatch.StartNew();

        DispatcherTimer pulse = null!;

        void Paint()
        {
            // Working: one slow beat every two seconds, the glow swelling and the edge brightening. Otherwise a steady glow.
            var beat = working ? 0.5 + 0.5 * Math.Sin(clock.Elapsed.TotalSeconds * Math.PI) : 0.45;
            glow.BoxShadow = new BoxShadows(new BoxShadow
            {
                Blur = 6 + 12 * beat, Spread = beat,
                Color = Color.FromArgb((byte)(60 + 120 * beat), colour.R, colour.G, colour.B)
            });
            glow.BorderBrush = new SolidColorBrush(colour, 0.55 + 0.45 * beat);
        }

        pulse = new DispatcherTimer(TimeSpan.FromMilliseconds(50), DispatcherPriority.Background, (_, _) => Paint());
        pulse.Stop();

        void Fill()
        {
            // The run state's colour over the chat's dark surface, fading left to right.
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
            var run = new GoalRun(GoalRunState.Paused, null);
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
                    if (row != null) run = ChatGoals.RunOf(row.Goal.Id);
                    // The run is still alive while the person holds the AI, but nothing is being worked on.
                    if (run.State == GoalRunState.Working && _run != null && (_pauseReady || _pausePending) &&
                        _chat?.RunGoalIds.Contains(row!.Goal.Id) == true)
                        run = new GoalRun(GoalRunState.Paused, Loc.Text("You paused the AI."));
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
            // A goal run on screen reports its own state; otherwise the saved record says how the last run ended.
            var (state, stateColour) = GoalRunLook(_current?.GoalId == goalId ? GoalRunLabel(_current) : null, run);
            working = state == "Working";
            if (working && bar.IsAttachedToVisualTree()) pulse.Start();
            else pulse.Stop();

            // Green while a run works on it, amber while paused, red once stopped.
            colour = Color.Parse(stateColour);
            var heading = state switch
            {
                "Working" => Loc.Text("Working on goal"),
                "Paused" => Loc.Text("Goal paused"),
                "Pausing" => Loc.Text("Goal pausing"),
                "Stopping" => Loc.Text("Goal stopping"),
                "Stopped" => Loc.Text("Goal stopped"),
                _ => Loc.Text("Goal ready to start")
            };
            ToolTip.SetTip(bar, run.Reason == null ? Loc.Text("Open this goal") : Loc.Format("{0} Open this goal.", run.Reason));
            var accent = new SolidColorBrush(colour);
            var icon = UiIcons.Icon(UiIcons.Goals, accent, 18);
            icon.VerticalAlignment = VerticalAlignment.Center;
            var label = GoalText(heading, 12, bold: true);
            label.Foreground = accent;
            label.VerticalAlignment = VerticalAlignment.Center;
            var progress = GoalText(row.Progress.Total == 0 ? Loc.Text("No plan yet") : Loc.Format("{0}/{1} tasks", row.Progress.Done, row.Progress.Total), 12, muted: true);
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
            AutomationProperties.SetName(bar, Loc.Format("{0}: {1}, {2}. Open goal.", heading, row.Goal.Title, row.Progress.Describe()));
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
            ChatGoals.RunStateChanged += OnGoalChanged;
            _refreshGoalBar = Refresh;
            Refresh();
        };
        bar.DetachedFromVisualTree += (_, _) =>
        {
            GoalTrackingService.GoalChanged -= OnGoalChanged;
            GoalRunChanged -= OnGoalChanged;
            ChatGoals.RunStateChanged -= OnGoalChanged;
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
        var status = GoalStatusBadge(goal, accent, runLabel);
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
        AutomationProperties.SetName(card, $"{goal.Title}, {GoalStateLook(goal, accent, runLabel).Label}, {row.Progress.Describe()}");
        card.Click += (_, _) => open();
        return card;
    }

    private static Control GoalProgressView(GoalProgress progress, IBrush colour)
    {
        var tasks = progress.Total == 0 ? Loc.Text("No plan yet") : Loc.Format("{0}/{1} tasks finished", progress.Done, progress.Total);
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
            counts.Children.Add(GoalText(Loc.Format("{0}/{1} criteria met", progress.CriteriaMet, progress.CriteriaTotal), 12, muted: true));
        panel.Children.Add(counts);
        return panel;
    }

    /// <summary>An active goal is labelled by whether a run is working on it; any other goal by its status.</summary>
    private static (string Label, IBrush Brush) GoalStateLook(TrackedGoal goal, IBrush accent, string? runLabel)
    {
        if (goal.Status != GoalStatus.Active) return (GoalStatusLabel(goal.Status, null), GoalStatusBrush(goal.Status, accent));
        var (label, colour) = GoalRunLook(runLabel, ChatGoals.RunOf(goal.Id));
        return (Loc.Text(label), Brush(colour));
    }

    /// <summary>
    /// Green while worked on, amber while paused or waiting to start, red when stopping or stopped. A live run's own
    /// label wins; without one, the saved record says how the last run ended.
    /// </summary>
    private static (string Label, string Colour) GoalRunLook(string? liveLabel, GoalRun saved) => liveLabel switch
    {
        "Working" => (liveLabel, "#34D399"),
        "Paused" or "Pausing" => (liveLabel, "#FBBF24"),
        "Stopping" => (liveLabel, "#F87171"),
        _ => saved.State switch
        {
            // English, like the live labels above: callers compare them, then show them with Loc.Text.
            GoalRunState.Working => (Loc.Mark("Working"), "#34D399"),
            GoalRunState.Stopped => (Loc.Mark("Stopped"), "#F87171"),
            _ => (saved.Started ? Loc.Mark("Paused") : Loc.Mark("Ready to start"), "#FBBF24")
        }
    };

    private static Control GoalStatusBadge(TrackedGoal goal, IBrush accent, string? runLabel)
    {
        var look = GoalStateLook(goal, accent, runLabel);
        var label = GoalText(look.Label, 12, bold: true);
        label.Foreground = look.Brush;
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
        GoalStatus.Active => runLabel != null ? Loc.Text(runLabel) : Loc.Text("Ready to start"), GoalStatus.AwaitingReview => Loc.Text("Awaiting review"),
        GoalStatus.Completed => Loc.Text("Achieved"), GoalStatus.Backlog => Loc.Text("Backlog"), GoalStatus.Blocked => Loc.Text("Blocked"),
        GoalStatus.Cancelled => Loc.Text("Cancelled"), _ => status.ToString()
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
