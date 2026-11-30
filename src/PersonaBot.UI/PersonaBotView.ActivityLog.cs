using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Microsoft.Data.Sqlite;

namespace PersonaBot;

public sealed partial class PersonaBotView
{
    private FloatingWindow? _activityWindow;

    private static string? StartActivityLog(ChatRun run, string instruction)
    {
        try { return ActivityLog.Start(run.Persona, run.Store.ProjectId, run.ChatId, run.Title, instruction); }
        catch (SqliteException ex)
        {
            Trace.TraceWarning($"Activity log could not record start for chat {run.ChatId}: {ex.Message}");
            return null;
        }
    }

    private static void FinishActivityLog(string id, BookingOutcome outcome, string? detail)
    {
        var status = outcome switch
        {
            BookingOutcome.Failed => ActivityStatus.Failure,
            BookingOutcome.Stopped or BookingOutcome.NeedsAttention => ActivityStatus.NeedsAttention,
            _ => ActivityStatus.Success
        };
        if (outcome == BookingOutcome.Stopped) detail = Loc.Text("The run was stopped.");
        try { ActivityLog.Finish(id, status, detail); }
        catch (SqliteException ex) { Trace.TraceWarning($"Activity log could not record result for {id}: {ex.Message}"); }
    }

    public string? ActivityMachineId(string personaId, string? project)
    {
        if (_machine == null || project == null) return null;
        var persona = Household.FirstOrDefault(persona => persona.Id == personaId);
        return persona != null && CompanionProjectId(persona) == project ? _machine.Id : null;
    }

    private void ShowActivityLog()
    {
        ActivityStatus?[] statuses = [null, .. Enum.GetValues<ActivityStatus>().Select(status => (ActivityStatus?)status)];
        var filter = new ComboBox { ItemsSource = statuses.Select(ActivityLogLabels.Status).ToArray(), SelectedIndex = 0 };
        var search = new TextBox { PlaceholderText = Loc.Text("Search bots, chats, or actions…"),
            MaxLength = ActivityLogQuery.MaxSearchLength, MinWidth = 225 };
        UiKit.FieldLook(filter);
        UiKit.FieldLook(search);
        var controls = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        controls.Children.Add(search);
        Grid.SetColumn(filter, 1);
        controls.Children.Add(filter);
        var rows = new StackPanel { Spacing = 6 };
        var message = new TextBlock { Text = Loc.Text("Loading…"), Foreground = Brush("#A9B5CC"), TextWrapping = TextWrapping.Wrap };
        var count = ActivityLogQuery.PageSize;
        var more = UiKit.TextButton(Loc.Text("Load more"));
        more.IsVisible = false;
        var panel = new StackPanel { Spacing = 10, Children = { controls, message, rows, more } };
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        ActivityLogItem[] previous = [];
        var loading = false;
        var attached = false;

        async Task RefreshAsync()
        {
            if (!attached || loading) return;
            loading = true;
            var query = new ActivityLogQuery(statuses[Math.Max(0, filter.SelectedIndex)], search.Text ?? "", count);
            try
            {
                var page = await Task.Run(() => ActivityLog.Read(query));
                if (!attached || query.Count != count || query.Search != (search.Text ?? "") ||
                    query.Status != statuses[Math.Max(0, filter.SelectedIndex)]) return;
                more.IsVisible = page.HasMore;
                message.Text = page.Items.Count == 0 ? Loc.Text("No activity recorded.") : "";
                message.IsVisible = !string.IsNullOrEmpty(message.Text);
                if (previous.SequenceEqual(page.Items)) return;
                previous = page.Items.ToArray();
                rows.Children.Clear();
                var localProjects = previous.Where(item => item.ChatAvailable)
                    .Select(item => (item.PersonaId, item.ProjectId)).Distinct()
                    .Where(scope => ActivityMachineId(scope.PersonaId, scope.ProjectId) != null).ToHashSet();
                foreach (var item in previous) rows.Children.Add(ActivityRow(item, localProjects.Contains((item.PersonaId, item.ProjectId))));
            }
            catch (Exception ex) when (ex is SqliteException or IOException or InvalidOperationException)
            {
                if (!attached) return;
                Trace.TraceWarning($"Activity log could not be read: {ex.Message}");
                message.Text = Loc.Text("Could not load activity.");
                message.IsVisible = true;
            }
            finally { loading = false; }
        }

        more.Click += (_, _) =>
        {
            count = Math.Min(count + ActivityLogQuery.PageSize, ActivityLogQuery.MaxCount);
            _ = RefreshAsync();
        };
        filter.SelectionChanged += (_, _) => { count = ActivityLogQuery.PageSize; _ = RefreshAsync(); };
        search.TextChanged += (_, _) => count = ActivityLogQuery.PageSize;
        timer.Tick += (_, _) => _ = RefreshAsync();
        panel.AttachedToVisualTree += (_, _) =>
        {
            attached = true;
            timer.Start();
            _ = RefreshAsync();
        };
        panel.DetachedFromVisualTree += (_, _) => { attached = false; timer.Stop(); };
        ShowInActivityWindow(panel);
    }

    private void ShowInActivityWindow(Control content)
    {
        var title = Loc.Text("Activity log");
        if (_platform.PreferCompactLayout || _floatLayer.Parent == null)
        {
            ShowModal(title, content, 900, CloseModal);
            return;
        }

        _activityWindow ??= new FloatingWindow(_floatLayer, title,
            _settings.ActivityWindowWidth ?? _settings.CalendarWindowWidth,
            _settings.ActivityWindowHeight ?? _settings.CalendarWindowHeight,
            _settings.ActivityWindowX ?? _settings.CalendarWindowX,
            _settings.ActivityWindowY ?? _settings.CalendarWindowY, () =>
            {
                (_settings.ActivityWindowWidth, _settings.ActivityWindowHeight, _settings.ActivityWindowX, _settings.ActivityWindowY) =
                    (_activityWindow!.Width, _activityWindow.Height, _activityWindow.X, _activityWindow.Y);
                SaveChatPreferences();
            });
        if (_activityWindow.IsOpen) _activityWindow.Close();
        _activityWindow.Show(content);
    }

    private Control ActivityRow(ActivityLogItem item, bool localProject, bool bookingHistory = false)
    {
        var status = new TextBlock { Text = ActivityLogLabels.Status(item.Status), FontWeight = FontWeight.SemiBold,
            Foreground = Brush(ActivityLogLabels.Colour(item.Status)), VerticalAlignment = VerticalAlignment.Center };
        var header = new DockPanel { LastChildFill = true };
        status.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(status, Dock.Right);
        header.Children.Add(status);
        header.Children.Add(new TextBlock { Text = bookingHistory ? item.StartedAt.ToLocalTime().ToString("g", Loc.Culture) : item.Title,
            FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
        var meta = bookingHistory ? item.ChatTitle : string.Join(" · ", new[] { item.Persona, item.ChatTitle, item.Scheduled ? Loc.Text("Scheduled task") : null,
            (item.FinishedAt ?? item.StartedAt).ToLocalTime().ToString("g", Loc.Culture) }.Where(part => !string.IsNullOrWhiteSpace(part)));
        var body = new StackPanel { Spacing = 4, Children = { header } };
        if (!string.IsNullOrWhiteSpace(meta))
            body.Children.Add(new TextBlock { Text = meta, Foreground = Brush("#A9B5CC"), FontSize = 12, TextWrapping = TextWrapping.Wrap });
        if (!string.IsNullOrWhiteSpace(item.Detail))
            body.Children.Add(new SelectableTextBlock { Text = item.Detail, TextWrapping = TextWrapping.Wrap });
        if (localProject && item.ChatAvailable && item.ChatId is { } chatId && item.ProjectId is { } project)
        {
            var open = Button(Loc.Text("Open chat"), async () =>
            {
                var persona = Household.FirstOrDefault(persona => persona.Id == item.PersonaId);
                if (persona == null || !ChatStore.ExistingChat(project, chatId)) return;
                var window = bookingHistory ? _calendarWindow : _activityWindow;
                if (window?.IsOpen == true) window.Close();
                else CloseModal();
                await OpenBotChatAsync(persona, chatId);
            });
            open.HorizontalAlignment = HorizontalAlignment.Left;
            body.Children.Add(open);
        }
        return new Border { Child = body, Padding = new Thickness(10, 8), CornerRadius = new CornerRadius(7), Background = Brush("#1B263B") };
    }
}
