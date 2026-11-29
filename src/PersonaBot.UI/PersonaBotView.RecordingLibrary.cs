using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace PersonaBot;

public sealed partial class PersonaBotView
{
    private Action? _refreshRecordingLibrary;

    private void ShowRecordingLibrary()
    {
        var store = _recordings;
        var chatId = _chatStore?.ActiveId;
        if (store == null || chatId == null)
        {
            ShowModal(Loc.Text("Recordings"), UiKit.Hint(Loc.Text("Open a saved chat to browse its recordings.")));
            return;
        }

        _recordingWindow?.Close();
        var heading = GoalText(_chatStore!.Chats.FirstOrDefault(chat => chat.Id == chatId)?.Title ?? Loc.Text("This chat"), 15, bold: true);
        var search = UiKit.FieldLook(new TextBox { PlaceholderText = Loc.Text("Search notes and visual tags…") });
        AutomationProperties.SetName(search, Loc.Text("Search recordings"));
        var category = RecordingCategoryPicker(Loc.Text("All categories"));
        var priority = RecordingPriorityPicker(Loc.Text("Any priority"));
        // In RecordingIssueFilter's order: any, each status, then recordings that have none.
        var issueStatus = RecordingPicker(Loc.Text("Issue status"),
            [Loc.Text("Any issue status"), .. Enum.GetValues<RecordingIssueStatus>().Select(RecordingIssueStatusLabel), Loc.Text("No issue status")]);
        var kind = RecordingPicker(Loc.Text("Media type"), [Loc.Text("All media"), Loc.Text("Screenshots"), Loc.Text("Videos")]);
        var sort = RecordingPicker(Loc.Text("Sort"), [Loc.Text("Newest first"), Loc.Text("Oldest first"), Loc.Text("Highest priority"), Loc.Text("Lowest priority"), Loc.Text("Category")]);
        var filters = new WrapPanel { ItemSpacing = 8, LineSpacing = 6, Children = { category, priority, issueStatus, kind, sort } };
        var count = GoalText("", 12, muted: true);
        var classify = UiKit.TextButton(Loc.Text("Classify uncategorized screenshots"));
        ToolTip.SetTip(classify, Loc.Text("Send uncategorized screenshots and their capture details from this chat to the configured AI model."));
        var cancelReview = UiKit.TextButton(Loc.Text("Cancel review"));
        cancelReview.IsVisible = false;
        var reviewStatus = GoalText("", 12, muted: true);
        reviewStatus.IsVisible = false;
        var reviewActions = new WrapPanel { ItemSpacing = 8, LineSpacing = 5, Children = { classify, cancelReview, count } };
        var rows = new ListBox
        {
            Background = Brushes.Transparent, SelectionMode = SelectionMode.Single,
            ItemTemplate = new FuncDataTemplate<Recording>((item, _) => item == null ? null : RecordingLibraryRow(item))
        };
        AutomationProperties.SetName(rows, Loc.Text("Recordings in this chat"));
        var listPane = GoalSurface(rows, new Thickness(4));
        var viewer = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
        var preview = GoalSurface(viewer, new Thickness(12));
        var panes = new Grid { ColumnDefinitions = new ColumnDefinitions("320,*"), ColumnSpacing = 12, RowSpacing = 8 };
        Grid.SetColumn(preview, 1);
        panes.Children.Add(listPane);
        panes.Children.Add(preview);
        panes.SizeChanged += (_, e) =>
        {
            var stacked = e.NewSize.Width < 690;
            if ((panes.ColumnDefinitions.Count == 1) == stacked) return;
            panes.ColumnDefinitions = new ColumnDefinitions(stacked ? "*" : "320,*");
            panes.RowDefinitions = new RowDefinitions(stacked ? "155,*" : "*");
            Grid.SetColumn(preview, stacked ? 0 : 1);
            Grid.SetRow(preview, stacked ? 1 : 0);
        };

        var main = new DockPanel
        {
            Height = Math.Clamp((_workspace?.Bounds.Height ?? 750) - 130, 370, 900),
            Children = { new StackPanel { Spacing = 8, Margin = new Thickness(0, 0, 0, 8),
                Children = { heading, search, filters, reviewActions, reviewStatus } }, panes }
        };
        DockPanel.SetDock(main.Children[0], Dock.Top);
        CancellationTokenSource? pending = null;
        CancellationTokenSource? activeReview = null;
        IReadOnlyDictionary<string, int> matchedFrames = new Dictionary<string, int>();
        (Recording Recording, int Frame)? previewed = null;
        Func<bool>? hasUnsavedDetails = null;
        void Open() => ShowModal(Loc.Text("Recordings"), main, 1360, CloseModal);

        void PreviewSelection()
        {
            if (rows.SelectedItem is not Recording recording)
            {
                previewed = null;
                hasUnsavedDetails = null;
                viewer.Content = GoalText(Loc.Text("Select a recording to preview it."), 14, muted: true);
                return;
            }
            var selection = (recording, matchedFrames.GetValueOrDefault(recording.Id));
            if (previewed == selection ||
                (previewed?.Recording.Id == recording.Id && hasUnsavedDetails?.Invoke() == true)) return;
            try
            {
                viewer.Content = BuildRecordingViewer(recording, selection.Item2, out hasUnsavedDetails, Open);
                previewed = selection;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                viewer.Content = GoalText(Loc.Format("Could not open the recording. {0}", ex.Message), 14, muted: true);
            }
        }

        async Task RefreshAsync()
        {
            pending?.Cancel();
            using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            pending = request;
            var query = search.Text ?? "";
            RecordingCategory? selectedCategory = category.SelectedIndex <= 0 ? null : (RecordingCategory)(category.SelectedIndex - 1);
            int? selectedPriority = priority.SelectedIndex <= 0 ? null : priority.SelectedIndex - 1;
            RecordingKind? selectedKind = kind.SelectedIndex <= 0 ? null : (RecordingKind)(kind.SelectedIndex - 1);
            var selectedIssue = (RecordingIssueFilter)Math.Max(0, issueStatus.SelectedIndex);
            var order = (RecordingSort)sort.SelectedIndex;
            try
            {
                await Task.Delay(150, request.Token);
                var matches = await Task.Run(() => RecordingBrowse.Find(store.List(null, int.MaxValue, chatId: chatId),
                    query, selectedCategory, selectedPriority, selectedKind, selectedIssue, order, request.Token), request.Token);
                if (request.IsCancellationRequested || _chatStore?.ActiveId != chatId) return;
                var selectedId = (rows.SelectedItem as Recording)?.Id;
                matchedFrames = matches.ToDictionary(match => match.Recording.Id, match => match.Frame);
                rows.SelectionChanged -= OnSelectionChanged;
                rows.ItemsSource = matches.Select(match => match.Recording).ToArray();
                rows.SelectedItem = matches.FirstOrDefault(match => match.Recording.Id == selectedId).Recording
                    ?? matches.FirstOrDefault().Recording;
                rows.SelectionChanged += OnSelectionChanged;
                count.Text = matches.Count == 0 ? Loc.Text("No recordings match.") : Loc.Plural(matches.Count, "{0} recording", "{0} recordings");
                PreviewSelection();
            }
            catch (OperationCanceledException) when (request.IsCancellationRequested) { }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
            {
                count.Text = Loc.Format("Could not load recordings. {0}", ex.Message);
            }
            finally
            {
                if (ReferenceEquals(pending, request)) pending = null;
            }
        }

        void Refresh() => _ = RefreshAsync();
        classify.Click += async (_, _) =>
        {
            if (activeReview != null || _chatStore?.ActiveId != chatId) return;
            using var review = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            activeReview = review;
            classify.IsEnabled = false;
            cancelReview.IsVisible = true;
            reviewStatus.Text = Loc.Text("Finding uncategorized screenshots in this chat…");
            reviewStatus.IsVisible = true;
            var progress = new Progress<RecordingReviewProgress>(item =>
            {
                if (ReferenceEquals(activeReview, review) && !review.IsCancellationRequested && item.Total > 0)
                    reviewStatus.Text = Loc.Format("Reviewed {0}/{1} · {2} classified", item.Reviewed, item.Total, item.Classified);
            });
            try
            {
                var result = await Task.Run(() => RecordingReview.ReviewAsync(store, chatId, _settings, progress, review.Token), review.Token);
                reviewStatus.Text = result.Total == 0 ? Loc.Text("There are no uncategorized screenshots in this chat.")
                    : Loc.Format("Classified {0} of {1} screenshots. {2} skipped.", result.Classified, result.Total, result.Skipped);
            }
            catch (OperationCanceledException) when (review.IsCancellationRequested)
            {
                reviewStatus.Text = Loc.Text("Review cancelled. Saved classifications have been kept.");
            }
            catch (Exception ex)
            {
                reviewStatus.Text = Loc.Format("Review couldn’t finish. {0}", ex.Message);
            }
            finally
            {
                activeReview = null;
                classify.IsEnabled = true;
                cancelReview.IsVisible = false;
                if (main.IsAttachedToVisualTree()) RefreshTimeline();
            }
        };
        cancelReview.Click += (_, _) => activeReview?.Cancel();
        void OnSelectionChanged(object? sender, SelectionChangedEventArgs args) => PreviewSelection();
        rows.SelectionChanged += OnSelectionChanged;
        search.TextChanged += (_, _) => Refresh();
        foreach (var filter in new[] { category, priority, issueStatus, kind, sort }) filter.SelectionChanged += (_, _) => Refresh();
        main.AttachedToVisualTree += (_, _) =>
        {
            _refreshRecordingLibrary = Refresh;
            Refresh();
        };
        main.DetachedFromVisualTree += (_, _) =>
        {
            pending?.Cancel();
            activeReview?.Cancel();
            _refreshRecordingLibrary = null;
            previewed = null;
            hasUnsavedDetails = null;
            viewer.Content = null;
        };
        Open();
    }

    private static Control RecordingLibraryRow(Recording recording)
    {
        var image = new Image { Width = 82, Height = 50, Stretch = Stretch.UniformToFill };
        var thumb = new Border { Child = image, CornerRadius = new CornerRadius(4), ClipToBounds = true, Background = Brush("#0B1222") };
        var path = recording.FramePath(1);
        image.AttachedToVisualTree += (_, _) => image.Source = File.Exists(path) ? Thumbnail(path) : null;
        image.DetachedFromVisualTree += (_, _) =>
        {
            (image.Source as Avalonia.Media.Imaging.Bitmap)?.Dispose();
            image.Source = null;
        };
        var title = GoalText(recording.Reason, 13, bold: true);
        title.MaxLines = 2;
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        var classification = recording.Classification;
        var label = GoalText($"{RecordingClassification.DisplayLabel(classification.Category)} · {classification.Priority}/10", 11, muted: true);
        var media = recording.Kind == RecordingKind.Screenshot ? Loc.Text("Screenshot") : recording.IsLive ? Loc.Text("Recording…") : Clock(recording.Duration);
        var caption = GoalText(string.Create(Loc.Culture, $"{recording.StartedAt.ToLocalTime():dd MMM HH:mm} · {media}"), 11, muted: true);
        var text = new StackPanel { Spacing = 2, Children = { title, label, caption } };
        if (recording.IssueStatus is { } issueStatus)
            text.Children.Insert(2, GoalText(RecordingIssueStatusLabel(issueStatus), 11, muted: true));
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 8, Children = { thumb, text } };
        Grid.SetColumn(text, 1);
        return row;
    }

    private Control BuildRecordingDetailsEditor(Recording recording, out Func<bool> hasUnsavedDetails)
    {
        var category = RecordingCategoryPicker();
        var priority = RecordingPriorityPicker();
        var issueStatus = RecordingPicker(Loc.Text("Issue status"),
            [Loc.Text("No issue status"), .. Enum.GetValues<RecordingIssueStatus>().Select(RecordingIssueStatusLabel)]);
        var issueNotes = UiKit.FieldLook(new TextBox
        {
            Text = recording.IssueNotes, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 60, MaxHeight = 105
        });
        AutomationProperties.SetName(issueNotes, Loc.Text("Issue notes"));
        category.SelectedIndex = (int)recording.Classification.Category;
        priority.SelectedIndex = recording.Classification.Priority;
        issueStatus.SelectedIndex = recording.IssueStatus is { } currentStatus ? (int)currentStatus + 1 : 0;
        var save = UiKit.TextButton(Loc.Text("Save"), ButtonKind.Secondary);
        var feedback = GoalText("", 12, muted: true);
        var pickers = new WrapPanel { ItemSpacing = 8, LineSpacing = 5, Children =
        {
            new StackPanel { Spacing = 3, Children = { GoalText(Loc.Text("Category"), 11, muted: true), category } },
            new StackPanel { Spacing = 3, Children = { GoalText(Loc.Text("Priority"), 11, muted: true), priority } },
            new StackPanel { Spacing = 3, Children = { GoalText(Loc.Text("Issue status"), 11, muted: true), issueStatus } }
        }};
        var edit = new StackPanel { Spacing = 4, Children =
        {
            pickers, GoalText(Loc.Text("Issue notes"), 11, muted: true), issueNotes,
            new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { save, feedback } }
        }};
        (RecordingClassification Classification, RecordingIssueStatus? Status, string Notes) ReadEditor() =>
            (new RecordingClassification((RecordingCategory)category.SelectedIndex, priority.SelectedIndex),
                issueStatus.SelectedIndex <= 0 ? null : (RecordingIssueStatus)(issueStatus.SelectedIndex - 1), issueNotes.Text ?? "");
        var baseline = recording;
        hasUnsavedDetails = () => ReadEditor() != (baseline.Classification, baseline.IssueStatus, baseline.IssueNotes);
        save.Click += (_, _) =>
        {
            if (_recordings is not { } store) return;
            try
            {
                var values = ReadEditor();
                store.SaveDetails(baseline, values.Classification, values.Status, values.Notes);
                baseline = baseline with { Classification = values.Classification, IssueStatus = values.Status, IssueNotes = values.Notes };
                feedback.Text = Loc.Text("Saved");
                RefreshTimeline();
            }
            catch (Exception ex) when (ex is ArgumentException or Microsoft.Data.Sqlite.SqliteException)
            {
                feedback.Text = ex.Message;
            }
        };
        return edit;
    }

    private static string RecordingIssueStatusLabel(RecordingIssueStatus status) => status switch
    {
        RecordingIssueStatus.Open => Loc.TextFor("issue status", "Open"),
        RecordingIssueStatus.InProgress => Loc.Text("In progress"),
        _ => Loc.Text("Closed")
    };

    private static ComboBox RecordingCategoryPicker(string? any = null) => RecordingPicker(Loc.Text("Category"),
        (any == null ? Array.Empty<string>() : [any]).Concat(Enum.GetValues<RecordingCategory>().Select(RecordingClassification.DisplayLabel)).ToArray());

    private static ComboBox RecordingPriorityPicker(string? any = null) => RecordingPicker(Loc.Text("Priority"),
        (any == null ? Array.Empty<string>() : [any]).Concat(Enumerable.Range(0, 11).Select(priority => $"{priority}/10")).ToArray());

    private static ComboBox RecordingPicker(string name, IReadOnlyList<string> options)
    {
        var box = new ComboBox { ItemsSource = options, SelectedIndex = 0 };
        AutomationProperties.SetName(box, name);
        return box;
    }
}
