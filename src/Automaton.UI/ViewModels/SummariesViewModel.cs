using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using Automaton.Core.Services;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Automaton.UI.ViewModels;

/// <summary>One compaction summary, as the Summaries page shows it.</summary>
public sealed class SummaryChapterItem
{
    public int Number { get; init; }

    public string Heading { get; init; } = string.Empty;

    public string Title { get; init; } = string.Empty;

    public string Content { get; init; } = string.Empty;

    public string WrittenAt { get; init; } = string.Empty;

    public string Size { get; init; } = string.Empty;
}

/// <summary>
/// The Summaries page: every compaction summary of one conversation, in order, as a person
/// can read it.
///
/// A compaction takes messages out of the model's context and leaves a summary in their
/// place. That used to be invisible - the summary sat inside the system prompt and the one
/// before it was gone. This page is where the loss can be seen: what each compaction kept,
/// and so what the model still knows of the conversation's past.
/// </summary>
public partial class SummariesViewModel : ViewModelBase
{
    private string _stateId = string.Empty;

    [ObservableProperty]
    private ObservableCollection<SummaryChapterItem> _chapters = new();

    [ObservableProperty]
    private string _title = "Summaries";

    [ObservableProperty]
    private string _countText = string.Empty;

    [ObservableProperty]
    private bool _isEmpty = true;

    [ObservableProperty]
    private bool _hasError;

    [ObservableProperty]
    private string _errorMessage = string.Empty;

    public ICommand RefreshCommand { get; }

    public SummariesViewModel()
    {
        RefreshCommand = new AsyncRelayCommand(LoadAsync);
    }

    /// <summary>Shows the summaries of <paramref name="stateId"/>, titled for the conversation they belong to.</summary>
    public Task ShowAsync(string stateId, string conversationName)
    {
        AutomatonDebug.Log($"SummariesViewModel.ShowAsync: Entry - stateId={stateId}, conversation={conversationName}");
        _stateId = stateId ?? string.Empty;
        Title = string.IsNullOrWhiteSpace(conversationName) ? "Summaries" : $"Summaries: {conversationName}";
        return LoadAsync();
    }

    public async Task LoadAsync()
    {
        try
        {
            var stateId = _stateId;
            var chapters = await Task.Run(() => ConversationChapters.LoadForState(stateId)).ConfigureAwait(false);

            // Newest first: the last chapter is the one in the model's context now, and the
            // one a person opening this page most often wants.
            var items = chapters
                .OrderByDescending(chapter => chapter.Number)
                .Select(chapter => new SummaryChapterItem
                {
                    Number = chapter.Number,
                    Heading = chapter.Number == chapters.Count
                        ? $"Chapter {chapter.Number} - in the model's context now"
                        : $"Chapter {chapter.Number}",
                    Title = chapter.Title,
                    Content = chapter.Content.Trim(),
                    WrittenAt = DateTimeOffset.TryParse(chapter.CreatedAt, out var when)
                        ? when.ToLocalTime().ToString("d MMM yyyy HH:mm")
                        : chapter.CreatedAt,
                    Size = $"{chapter.Content.Length:N0} characters"
                })
                .ToList();

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                Chapters = new ObservableCollection<SummaryChapterItem>(items);
                IsEmpty = items.Count == 0;
                CountText = items.Count == 1 ? "1 chapter" : $"{items.Count} chapters";
                HasError = false;
                ErrorMessage = string.Empty;
            });

            AutomatonDebug.Log($"SummariesViewModel.LoadAsync: Exit - {items.Count} chapter(s) for {stateId}");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"SummariesViewModel.LoadAsync: {ex.GetType().Name}: {ex.Message}");
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                HasError = true;
                ErrorMessage = $"Could not read the summaries: {ex.Message}";
            });
        }
    }
}
