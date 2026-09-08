using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Automaton.Core.Services;
using Automaton.Core.Services.Search;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Automaton.UI.ViewModels;

/// <summary>
/// Backs the Ctrl+Shift+F conversation search dialog: runs a full-text query over stored
/// conversations, groups the matching messages by conversation on the left, and loads the
/// selected conversation's transcript on the right.
/// </summary>
public partial class ConversationSearchViewModel : ViewModelBase
{
    /// <summary>
    /// Upper bound on matching messages pulled back per search. Well past what anyone reads,
    /// but low enough that a one-word query against a large index stays responsive.
    /// </summary>
    private const int MaxHits = 400;

    private readonly object _searchLock = new();
    private CancellationTokenSource? _searchCancellation;

    [ObservableProperty]
    private string _query = string.Empty;

    [ObservableProperty]
    private ObservableCollection<ConversationHitGroupViewModel> _groups = new();

    [ObservableProperty]
    private bool _isSearching;

    [ObservableProperty]
    private string _statusText = "Type a search term and press Enter.";

    [ObservableProperty]
    private bool _hasSearched;

    [ObservableProperty]
    private ObservableCollection<TranscriptMessageViewModel> _transcriptMessages = new();

    [ObservableProperty]
    private string _transcriptTitle = string.Empty;

    [ObservableProperty]
    private string _transcriptSubtitle = string.Empty;

    [ObservableProperty]
    private bool _hasTranscript;

    [ObservableProperty]
    private bool _isLoadingTranscript;

    [ObservableProperty]
    private string _transcriptPlaceholder = "Select a match to read its conversation.";

    /// <summary>
    /// Terms highlighted in the transcript pane. Rebuilt on each search.
    /// </summary>
    [ObservableProperty]
    private IReadOnlyList<string> _highlightTerms = Array.Empty<string>();

    /// <summary>
    /// The TreeView's selected node, which is either a group or a hit.
    /// </summary>
    [ObservableProperty]
    private object? _selectedNode;

    // ── What to search ─────────────────────────────────────────────────────
    // Three independent sources, none exclusive and each usable alone: keywords in raw
    // messages, keywords in compaction summaries, and matches by meaning over everything. They
    // are remembered in the Settings table so the dialog opens the way it was last used.

    private const string IncludeRawKey = "search.dialog.includeRaw";
    private const string IncludeCompressedKey = "search.dialog.includeCompressed";
    private const string UseSemanticKey = "search.dialog.useSemantic";
    private bool _loadingSwitches;

    /// <summary>Search the messages as they were sent.</summary>
    [ObservableProperty]
    private bool _includeRaw = true;

    /// <summary>Search the summaries compaction wrote.</summary>
    [ObservableProperty]
    private bool _includeCompressed = true;

    /// <summary>Merge in hits found by meaning, when an embedding model is configured.</summary>
    [ObservableProperty]
    private bool _useSemantic = true;

    /// <summary>False when no embedding model is configured, which greys the switch out.</summary>
    public bool SemanticAvailable { get; private set; }

    public string SemanticToolTip => SemanticAvailable
        ? "Messages and summaries that mean what you typed, even when they share no word with it. Works on its own or with the keyword boxes."
        : "No embedding model is configured in Model Studio, so search is by keyword only.";

    /// <summary>The origins keyword search should read, from the two switches.</summary>
    private IReadOnlyCollection<string> SelectedOrigins()
    {
        var origins = new List<string>(2);
        if (IncludeRaw)
        {
            origins.Add(SearchOrigins.Raw);
        }

        if (IncludeCompressed)
        {
            origins.Add(SearchOrigins.Compressed);
        }

        return origins;
    }

    private void LoadSwitches()
    {
        _loadingSwitches = true;
        try
        {
            var db = ConfigDatabase.Instance;
            IncludeRaw = ReadSwitch(db, IncludeRawKey, true);
            IncludeCompressed = ReadSwitch(db, IncludeCompressedKey, true);
            UseSemantic = ReadSwitch(db, UseSemanticKey, true);
            var sort = db.GetSettingValue(SortModeKey);
            SortMode = SortOptions.Contains(sort ?? string.Empty) ? sort! : SortRelevance;
            SortDescending = ReadSwitch(db, SortDescendingKey, true);
            SemanticAvailable = ConversationSearchService.Instance.SemanticAvailable;
            OnPropertyChanged(nameof(SemanticAvailable));
            OnPropertyChanged(nameof(SemanticToolTip));
            AutomatonDebug.Log($"ConversationSearchViewModel.LoadSwitches: raw={IncludeRaw}, compressed={IncludeCompressed}, semantic={UseSemantic}, semanticAvailable={SemanticAvailable}");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"ConversationSearchViewModel.LoadSwitches: {ex.Message}; using defaults");
        }
        finally
        {
            _loadingSwitches = false;
        }
    }

    private static bool ReadSwitch(ConfigDatabase db, string key, bool fallback)
    {
        var value = db.GetSettingValue(key);
        return bool.TryParse(value, out var parsed) ? parsed : fallback;
    }

    private void SaveSwitch(string key, bool value)
    {
        if (_loadingSwitches)
        {
            return;
        }

        try
        {
            ConfigDatabase.Instance.SetSettingValue(key, value ? "true" : "false");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"ConversationSearchViewModel.SaveSwitch: {key}: {ex.Message}");
        }

        // A change with a query in the box re-runs it, so the list reflects the switch at once.
        if (!string.IsNullOrWhiteSpace(Query) && HasSearched)
        {
            _ = SearchAsync();
        }
    }

    partial void OnIncludeRawChanged(bool value) => SaveSwitch(IncludeRawKey, value);

    // ── Order ──────────────────────────────────────────────────────────────
    // The list is regrouped once per search; sorting only reorders what is there. Relevance is
    // the fused rank the search returned; the rest are what the reader can see on a row.

    public const string SortRelevance = "Relevance";
    public const string SortDate = "Date";
    public const string SortImportance = "Importance";
    public const string SortMatches = "Matches";
    public const string SortTitle = "Title";

    private const string SortModeKey = "search.dialog.sort";
    private const string SortDescendingKey = "search.dialog.sortDescending";

    public IReadOnlyList<string> SortOptions { get; } = new[] { SortRelevance, SortDate, SortImportance, SortMatches, SortTitle };

    [ObservableProperty]
    private string _sortMode = SortRelevance;

    /// <summary>Descending puts the most relevant, newest, most important, most-matched or Z first.</summary>
    [ObservableProperty]
    private bool _sortDescending = true;

    public string SortDirectionLabel => SortDescending ? "Descending" : "Ascending";

    private List<ConversationHitGroupViewModel> _allGroups = new();

    partial void OnSortModeChanged(string value)
    {
        SaveSortSetting(SortModeKey, value ?? SortRelevance);
        ApplySort();
    }

    partial void OnSortDescendingChanged(bool value)
    {
        OnPropertyChanged(nameof(SortDirectionLabel));
        SaveSortSetting(SortDescendingKey, value ? "true" : "false");
        ApplySort();
    }

    [RelayCommand]
    private void ToggleSortDirection()
    {
        SortDescending = !SortDescending;
    }

    private void SaveSortSetting(string key, string value)
    {
        if (_loadingSwitches)
        {
            return;
        }

        try
        {
            ConfigDatabase.Instance.SetSettingValue(key, value);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"ConversationSearchViewModel.SaveSortSetting: {key}: {ex.Message}");
        }
    }

    /// <summary>Reorders the groups in place by the current mode and direction.</summary>
    private void ApplySort()
    {
        if (_allGroups.Count == 0)
        {
            return;
        }

        AutomatonDebug.Log($"ConversationSearchViewModel.ApplySort: Entry - mode={SortMode}, descending={SortDescending}, groups={_allGroups.Count}");
        var ordered = SortGroups(_allGroups, SortMode, SortDescending);

        foreach (var group in ordered)
        {
            group.SortHits(SortMode, SortDescending);
        }

        Groups = new ObservableCollection<ConversationHitGroupViewModel>(ordered);
        AutomatonDebug.Log("ConversationSearchViewModel.ApplySort: Exit");
    }

    /// <summary>The ordering rule, pure so it can be tested without a window.</summary>
    public static List<ConversationHitGroupViewModel> SortGroups(IReadOnlyList<ConversationHitGroupViewModel> groups, string mode, bool descending)
    {
        if (groups == null)
        {
            return new List<ConversationHitGroupViewModel>();
        }

        IOrderedEnumerable<ConversationHitGroupViewModel> ordered = mode switch
        {
            // Relevance: the search's own order; descending means best first, which is the
            // natural reading, so it inverts on ascending.
            SortDate => descending ? groups.OrderByDescending(g => g.LastActive) : groups.OrderBy(g => g.LastActive),
            SortImportance => descending ? groups.OrderByDescending(g => g.MaxImportance) : groups.OrderBy(g => g.MaxImportance),
            SortMatches => descending ? groups.OrderByDescending(g => g.Hits.Count) : groups.OrderBy(g => g.Hits.Count),
            SortTitle => descending
                ? groups.OrderByDescending(g => g.Title, StringComparer.CurrentCultureIgnoreCase)
                : groups.OrderBy(g => g.Title, StringComparer.CurrentCultureIgnoreCase),
            _ => descending ? groups.OrderBy(g => g.BestRank) : groups.OrderByDescending(g => g.BestRank),
        };

        // Ties fall back to relevance, so two conversations updated the same day still show
        // the better match first.
        return ordered.ThenBy(g => g.BestRank).ToList();
    }

    // ── Selection and tagging ──────────────────────────────────────────────
    // The tree allows a multiple selection; SelectedNode (the tree's SelectedItem) still drives
    // the transcript pane, and SelectedNodes is what a tag applies to.

    public ObservableCollection<object> SelectedNodes { get; } = new();

    /// <summary>The 0..10 scale the context menu offers, top first.</summary>
    public IReadOnlyList<TagChoice> TagChoices { get; } = Enumerable.Range(ConfigDatabase.MinMemoryScore, ConfigDatabase.MaxMemoryScore - ConfigDatabase.MinMemoryScore + 1)
        .Reverse()
        .Select(score => new TagChoice(score))
        .ToList();

    /// <summary>Every hit the selection covers: hits chosen directly, plus every hit of a chosen group.</summary>
    private List<ConversationHitViewModel> SelectedHits()
    {
        var hits = new List<ConversationHitViewModel>();
        var seen = new HashSet<ConversationHitViewModel>();
        foreach (var node in SelectedNodes.ToList())
        {
            switch (node)
            {
                case ConversationHitViewModel hit when seen.Add(hit):
                    hits.Add(hit);
                    break;
                case ConversationHitGroupViewModel group:
                    foreach (var member in group.Hits)
                    {
                        if (seen.Add(member))
                        {
                            hits.Add(member);
                        }
                    }

                    break;
            }
        }

        if (hits.Count == 0 && SelectedNode is ConversationHitViewModel single && seen.Add(single))
        {
            hits.Add(single);
        }

        return hits;
    }

    /// <summary>Tags every selected memory with <paramref name="score"/>, 0 (irrelevant) to 10 (important).</summary>
    [RelayCommand]
    private void TagSelected(object? score)
    {
        var parsed = score switch
        {
            int i => i,
            TagChoice choice => choice.Score,
            string s when int.TryParse(s, out var v) => v,
            _ => -1,
        };

        AutomatonDebug.Log($"ConversationSearchViewModel.TagSelected: Entry - score={parsed}, selected={SelectedNodes.Count}");
        if (parsed < ConfigDatabase.MinMemoryScore || parsed > ConfigDatabase.MaxMemoryScore)
        {
            AutomatonDebug.LogWarning($"ConversationSearchViewModel.TagSelected: Exit - '{score}' is not a score");
            return;
        }

        ApplyTag(parsed);
    }

    /// <summary>The most of one memory that is placed in the chat; a 400 KB tool dump is not a memory.</summary>
    private const int MaxCharsPerMemory = 12_000;

    /// <summary>
    /// Puts every selected memory into the current chat's input, full text where it is stored
    /// and the snippet where it is not, each headed by conversation, date, role and origin so
    /// the model knows what it is reading.
    /// </summary>
    [RelayCommand]
    private void UseSelectedInChat()
    {
        var hits = SelectedHits();
        AutomatonDebug.Log($"ConversationSearchViewModel.UseSelectedInChat: Entry - {hits.Count} hit(s)");
        if (hits.Count == 0)
        {
            StatusText = "Select one or more matches to use in the chat.";
            return;
        }

        var block = new System.Text.StringBuilder();
        var transcripts = new Dictionary<string, List<Dictionary<string, object?>>>(StringComparer.Ordinal);
        var placed = 0;
        var truncated = 0;

        foreach (var hit in hits)
        {
            var content = ResolveContent(hit, transcripts);
            if (string.IsNullOrWhiteSpace(content))
            {
                continue;
            }

            if (content.Length > MaxCharsPerMemory)
            {
                content = content[..MaxCharsPerMemory] + "\n... [truncated]";
                truncated++;
            }

            var when = hit.Group?.Summary?.UpdatedAt is string updated && DateTime.TryParse(updated, null, System.Globalization.DateTimeStyles.RoundtripKind, out var at)
                ? at.ToLocalTime().ToString("d MMM yyyy")
                : "date unknown";
            var title = hit.Group?.Title ?? hit.Group?.SessionId ?? "conversation";

            if (block.Length > 0)
            {
                block.AppendLine();
            }

            block.AppendLine($"[Memory from \"{title}\", {when}, {hit.RoleLabel}, {hit.OriginLabel}{(hit.Importance != null ? $", tagged {hit.Importance}/10" : string.Empty)}]");
            block.AppendLine(content.Trim());
            placed++;
        }

        if (placed == 0)
        {
            StatusText = "Nothing readable in the selection to use.";
            AutomatonDebug.Log("ConversationSearchViewModel.UseSelectedInChat: Exit - nothing resolved");
            return;
        }

        UseInChatRequested?.Invoke(this, block.ToString().TrimEnd());
        StatusText = $"Placed {placed} memor{(placed == 1 ? "y" : "ies")} in the chat input{(truncated > 0 ? $" ({truncated} shortened)" : string.Empty)}.";
        AutomatonDebug.Log($"ConversationSearchViewModel.UseSelectedInChat: Exit - placed={placed}, truncated={truncated}, chars={block.Length}");
    }

    /// <summary>
    /// The full stored text of a hit's message, read from the full transcript by id; the
    /// snippet when the row is not stored any more or the index never had an id for it.
    /// </summary>
    private static string ResolveContent(ConversationHitViewModel hit, Dictionary<string, List<Dictionary<string, object?>>> transcripts)
    {
        if (hit == null)
        {
            return string.Empty;
        }

        if (hit.CanTag)
        {
            try
            {
                if (!transcripts.TryGetValue(hit.StateId, out var rows))
                {
                    rows = ConfigDatabase.Instance.LoadFullTranscript(hit.StateId);
                    transcripts[hit.StateId] = rows;
                }

                var row = rows.FirstOrDefault(r => string.Equals(r["MessageId"] as string, hit.MessageId, StringComparison.Ordinal));
                var content = row?["Content"] as string;
                if (!string.IsNullOrWhiteSpace(content))
                {
                    return content;
                }
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogWarning($"ConversationSearchViewModel.ResolveContent: {hit.StateId}/{hit.MessageId}: {ex.Message}; using the snippet");
            }
        }

        return hit.Probe;
    }

    /// <summary>Removes the tag from every selected memory.</summary>
    [RelayCommand]
    private void ClearTagSelected()
    {
        AutomatonDebug.Log($"ConversationSearchViewModel.ClearTagSelected: Entry - selected={SelectedNodes.Count}");
        ApplyTag(null);
    }

    private void ApplyTag(int? score)
    {
        var hits = SelectedHits();
        if (hits.Count == 0)
        {
            StatusText = "Select one or more matches to tag.";
            AutomatonDebug.Log("ConversationSearchViewModel.ApplyTag: Exit - nothing selected");
            return;
        }

        var tagged = 0;
        var skipped = 0;
        var touched = new HashSet<ConversationHitGroupViewModel>();
        try
        {
            var db = ConfigDatabase.Instance;
            foreach (var hit in hits)
            {
                if (!hit.CanTag)
                {
                    skipped++;
                    continue;
                }

                var ok = score.HasValue
                    ? db.SetMemoryTag(hit.StateId, hit.MessageId!, score.Value)
                    : db.ClearMemoryTag(hit.StateId, hit.MessageId!) || true;
                if (!ok)
                {
                    skipped++;
                    continue;
                }

                hit.Importance = score;
                touched.Add(hit.Group);
                tagged++;
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"ConversationSearchViewModel.ApplyTag: {ex.Message}");
            StatusText = $"Could not save the tag: {ex.Message}";
            return;
        }

        foreach (var group in touched)
        {
            group.RefreshImportance();
        }

        StatusText = score.HasValue
            ? $"Tagged {tagged} memor{(tagged == 1 ? "y" : "ies")} as {score} / 10{(skipped > 0 ? $" ({skipped} could not be tagged)" : string.Empty)}."
            : $"Cleared the tag on {tagged} memor{(tagged == 1 ? "y" : "ies")}{(skipped > 0 ? $" ({skipped} could not be tagged)" : string.Empty)}.";
        AutomatonDebug.Log($"ConversationSearchViewModel.ApplyTag: Exit - score={score?.ToString() ?? "cleared"}, tagged={tagged}, skipped={skipped}");

        if (SortMode == SortImportance)
        {
            ApplySort();
        }
    }

    // ── When ───────────────────────────────────────────────────────────────
    // A window of conversation activity, either end optional. Not remembered between
    // openings: a date range is about one search, not a preference.

    [ObservableProperty]
    private DateTimeOffset? _fromDate;

    [ObservableProperty]
    private DateTimeOffset? _toDate;

    public bool HasDateRange => FromDate != null || ToDate != null;

    private SearchDateRange SelectedDates() => new(FromDate, ToDate);

    partial void OnFromDateChanged(DateTimeOffset? value) => OnDatesChanged();

    partial void OnToDateChanged(DateTimeOffset? value) => OnDatesChanged();

    private void OnDatesChanged()
    {
        OnPropertyChanged(nameof(HasDateRange));
        AutomatonDebug.Log($"ConversationSearchViewModel.OnDatesChanged: from={FromDate?.ToString("yyyy-MM-dd") ?? "-"}, to={ToDate?.ToString("yyyy-MM-dd") ?? "-"}");
        if (!string.IsNullOrWhiteSpace(Query) && HasSearched)
        {
            _ = SearchAsync();
        }
    }

    [RelayCommand]
    private void ClearDates()
    {
        AutomatonDebug.Log("ConversationSearchViewModel.ClearDates: Entry");
        FromDate = null;
        ToDate = null;
    }

    partial void OnIncludeCompressedChanged(bool value) => SaveSwitch(IncludeCompressedKey, value);

    partial void OnUseSemanticChanged(bool value) => SaveSwitch(UseSemanticKey, value);

    /// <summary>
    /// Raised when a transcript finishes loading and a message should be scrolled into view.
    /// The payload is the message to reveal, or null when there is nothing to reveal.
    /// </summary>
    public event EventHandler<TranscriptMessageViewModel?>? ScrollToMessageRequested;

    /// <summary>
    /// Raised when text should be placed on the clipboard, which only the view can do.
    /// </summary>
    public event EventHandler<string>? CopyRequested;

    /// <summary>
    /// Raised with a block of text to put into the current chat's input box - the memories the
    /// reader picked, each headed by where it came from. The main window owns that box.
    /// </summary>
    public event EventHandler<string>? UseInChatRequested;

    public ConversationSearchViewModel()
    {
        AutomatonDebug.Log("ConversationSearchViewModel.ctor: Entry");
        LoadSwitches();
        AutomatonDebug.Log("ConversationSearchViewModel.ctor: Exiting");
    }

    /// <summary>
    /// Selecting a hit loads its conversation; selecting a group header loads that
    /// conversation too, positioned at its first match.
    /// </summary>
    partial void OnSelectedNodeChanged(object? value)
    {
        AutomatonDebug.Log($"ConversationSearchViewModel.OnSelectedNodeChanged: Entry - nodeType={value?.GetType().Name ?? "null"}");

        if (value is ConversationHitViewModel hit)
        {
            _ = LoadTranscriptForHitAsync(hit);
            AutomatonDebug.Log("ConversationSearchViewModel.OnSelectedNodeChanged: Exiting - loading transcript for hit");
            return;
        }

        if (value is ConversationHitGroupViewModel group)
        {
            var firstHit = group.Hits.FirstOrDefault();
            if (firstHit != null)
            {
                _ = LoadTranscriptForHitAsync(firstHit);
                AutomatonDebug.Log("ConversationSearchViewModel.OnSelectedNodeChanged: Exiting - loading transcript for group's first hit");
                return;
            }
        }

        AutomatonDebug.Log("ConversationSearchViewModel.OnSelectedNodeChanged: Exiting - nothing to load");
    }

    [RelayCommand]
    private async Task SearchAsync()
    {
        var query = Query?.Trim() ?? string.Empty;
        AutomatonDebug.Log($"ConversationSearchViewModel.SearchAsync: Entry - query='{query}'");

        if (string.IsNullOrWhiteSpace(query))
        {
            _allGroups = new List<ConversationHitGroupViewModel>();
            Groups = new ObservableCollection<ConversationHitGroupViewModel>();
            HighlightTerms = Array.Empty<string>();
            HasSearched = false;
            StatusText = "Type a search term and press Enter.";
            ClearTranscript("Select a match to read its conversation.");
            AutomatonDebug.Log("ConversationSearchViewModel.SearchAsync: Exit - blank query");
            return;
        }

        CancellationToken token;

        lock (_searchLock)
        {
            _searchCancellation?.Cancel();
            _searchCancellation = new CancellationTokenSource();
            token = _searchCancellation.Token;
        }

        IsSearching = true;
        StatusText = $"Searching for \"{query}\"...";
        ClearTranscript("Select a match to read its conversation.");

        try
        {
            var built = await Task.Run(() => BuildGroups(query, token), token);

            if (token.IsCancellationRequested)
            {
                AutomatonDebug.Log("ConversationSearchViewModel.SearchAsync: Exit - superseded by a newer search");
                return;
            }

            HighlightTerms = ExtractTerms(query);
            _allGroups = built.Groups.ToList();
            Groups = new ObservableCollection<ConversationHitGroupViewModel>(SortGroups(_allGroups, SortMode, SortDescending));
            foreach (var group in Groups)
            {
                group.SortHits(SortMode, SortDescending);
            }

            HasSearched = true;

            StatusText = built.HitCount == 0
                ? $"No matches for \"{query}\"."
                : $"{built.HitCount} match{(built.HitCount == 1 ? "" : "es")} in {built.Groups.Count} conversation{(built.Groups.Count == 1 ? "" : "s")}.";

            if (built.HitCount == 0)
            {
                var nothingTicked = !IncludeRaw && !IncludeCompressed && !(UseSemantic && SemanticAvailable);
                StatusText = nothingTicked
                    ? "Tick at least one of Full messages, Summaries or By meaning."
                    : StatusText;
                ClearTranscript(nothingTicked
                    ? "Nothing is ticked to search."
                    : $"No conversation contains \"{query}\".");
            }

            AutomatonDebug.Log($"ConversationSearchViewModel.SearchAsync: Exiting - {built.HitCount} hit(s) across {built.Groups.Count} conversation(s)");
        }
        catch (OperationCanceledException)
        {
            AutomatonDebug.Log("ConversationSearchViewModel.SearchAsync: Exit - cancelled");
        }
        catch (Exception ex)
        {
            AutomatonDebug.Log(AutomatonDebug.DEBUG_ERROR,
                $"[ConversationSearchViewModel] Search failed for '{query}': {ex.Message}");
            StatusText = $"Search failed: {ex.Message}";
        }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                IsSearching = false;
            }
        }
    }

    /// <summary>
    /// Runs the query and turns the flat hit list into conversation groups. Runs off the UI
    /// thread, so it builds plain lists and leaves collection assignment to the caller.
    /// </summary>
    private SearchOutcome BuildGroups(string query, CancellationToken token)
    {
        var origins = SelectedOrigins();
        var semantic = UseSemantic && SemanticAvailable;
        var dates = SelectedDates();
        AutomatonDebug.Log($"ConversationSearchViewModel.BuildGroups: Entry - query='{query}', origins={string.Join("+", origins)}, semantic={semantic}, dates={dates.FromKey ?? "-"}..{dates.ToExclusiveKey ?? "-"}");

        if (origins.Count == 0 && !semantic)
        {
            AutomatonDebug.Log("ConversationSearchViewModel.BuildGroups: Exit - no source is ticked");
            return new SearchOutcome(new List<ConversationHitGroupViewModel>(), 0);
        }

        var hits = ConversationSearchService.Instance
            .SearchMessagesAsync(query, MaxHits, semantic: semantic, cancellationToken: token, origins: origins, dates: dates)
            .GetAwaiter().GetResult();
        token.ThrowIfCancellationRequested();

        if (hits.Count == 0)
        {
            AutomatonDebug.Log("ConversationSearchViewModel.BuildGroups: Exit - no hits");
            return new SearchOutcome(new List<ConversationHitGroupViewModel>(), 0);
        }

        var sessionIds = hits
            .Select(h => h.ConversationId)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var summaries = ConversationHistoryReader.LoadSummaries(sessionIds);
        token.ThrowIfCancellationRequested();

        AutomatonDebug.Log($"ConversationSearchViewModel.BuildGroups: {hits.Count} hit(s), {sessionIds.Count} conversation(s), {summaries.Count} summary/summaries resolved");

        var groups = new List<ConversationHitGroupViewModel>();
        var groupsBySession = new Dictionary<string, ConversationHitGroupViewModel>(StringComparer.Ordinal);
        var hitCount = 0;

        // Hits arrive in rank order; keeping that order means the strongest match determines
        // where its conversation sits in the list. Each hit remembers its position so the
        // list can be put back in this order after being sorted another way.
        var position = 0;
        foreach (var hit in hits)
        {
            token.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(hit.ConversationId))
            {
                continue;
            }

            if (!groupsBySession.TryGetValue(hit.ConversationId, out var group))
            {
                summaries.TryGetValue(hit.ConversationId, out var summary);
                group = new ConversationHitGroupViewModel(hit.ConversationId, summary) { BestRank = position };
                groupsBySession[hit.ConversationId] = group;
                groups.Add(group);
            }

            group.Hits.Add(new ConversationHitViewModel(group, hit) { Rank = position });
            position++;
            hitCount++;
        }

        foreach (var group in groups)
        {
            group.RefreshHitCount();
            group.RefreshImportance();
        }

        AutomatonDebug.Log($"ConversationSearchViewModel.BuildGroups: Exiting - {groups.Count} group(s), {hitCount} hit(s)");
        return new SearchOutcome(groups, hitCount);
    }

    private async Task LoadTranscriptForHitAsync(ConversationHitViewModel hit)
    {
        AutomatonDebug.Log($"ConversationSearchViewModel.LoadTranscriptForHitAsync: Entry - sessionId='{hit?.Group?.SessionId ?? "null"}'");

        if (hit == null)
        {
            AutomatonDebug.Log("ConversationSearchViewModel.LoadTranscriptForHitAsync: Exit - null hit");
            return;
        }

        var sessionId = hit.Group?.SessionId;
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            AutomatonDebug.Log("ConversationSearchViewModel.LoadTranscriptForHitAsync: Exit - hit has no session id");
            return;
        }

        IsLoadingTranscript = true;

        try
        {
            var probe = hit.Probe;
            var transcript = await Task.Run(() => ConversationHistoryReader.LoadTranscript(sessionId, probe));

            if (transcript == null)
            {
                ClearTranscript("This conversation is no longer stored — only the indexed snippet remains.");
                TranscriptTitle = hit.Group?.Title ?? sessionId;
                TranscriptSubtitle = "Not found in conversation history";
                AutomatonDebug.Log($"ConversationSearchViewModel.LoadTranscriptForHitAsync: Exit - no stored transcript for '{sessionId}'");
                return;
            }

            var messages = new ObservableCollection<TranscriptMessageViewModel>();
            foreach (var message in transcript.Messages)
            {
                messages.Add(new TranscriptMessageViewModel(message));
            }

            TranscriptMessages = messages;
            HasTranscript = messages.Count > 0;
            TranscriptTitle = hit.Group?.Title ?? sessionId;
            TranscriptSubtitle = BuildTranscriptSubtitle(transcript, messages.Count);

            var target = FindMatchedMessage(messages, hit);
            if (target != null)
            {
                target.IsMatch = true;
            }

            AutomatonDebug.Log($"ConversationSearchViewModel.LoadTranscriptForHitAsync: Loaded {messages.Count} message(s), matchedIndex={target?.Index ?? -1}");

            // Let the layout settle before asking the view to bring the message into view,
            // otherwise the container for that item does not exist yet.
            await Dispatcher.UIThread.InvokeAsync(() => ScrollToMessageRequested?.Invoke(this, target), DispatcherPriority.Background);

            AutomatonDebug.Log("ConversationSearchViewModel.LoadTranscriptForHitAsync: Exiting");
        }
        catch (Exception ex)
        {
            AutomatonDebug.Log(AutomatonDebug.DEBUG_ERROR,
                $"[ConversationSearchViewModel] Failed to load transcript for '{sessionId}': {ex.Message}");
            ClearTranscript($"Could not load this conversation: {ex.Message}");
        }
        finally
        {
            IsLoadingTranscript = false;
        }
    }

    /// <summary>
    /// Locates the message a hit came from. The snippet core is a verbatim substring of the
    /// indexed message, so containment finds it; role narrows it when the same text appears
    /// more than once. Falls back to any message carrying a search term.
    /// </summary>
    private TranscriptMessageViewModel? FindMatchedMessage(
        IReadOnlyList<TranscriptMessageViewModel> messages,
        ConversationHitViewModel hit)
    {
        if (messages == null || messages.Count == 0 || hit == null)
        {
            return null;
        }

        // A hit found by meaning knows exactly which message it came from, because the chunk it
        // was cut from recorded the position. That is better than the probe below rather than a
        // fallback for it: the probe infers the message by finding the snippet as a substring,
        // which only works because FTS5 returns a contiguous run of the original text.
        if (!string.IsNullOrWhiteSpace(hit.MessageId))
        {
            var byId = messages.FirstOrDefault(m => string.Equals(m.MessageId, hit.MessageId, StringComparison.Ordinal));
            if (byId != null)
            {
                return byId;
            }
        }

        if (hit.MessageIndex >= 0 && hit.MessageIndex < messages.Count)
        {
            var byIndex = messages[hit.MessageIndex];
            if (string.Equals(byIndex.Role, hit.Role, StringComparison.OrdinalIgnoreCase) && byIndex.IsCompressed == hit.IsCompressed)
            {
                return byIndex;
            }

            // The role or the origin disagreeing means the transcript is not the one the index
            // row was built from - a stale index, or a different stored row for this session.
            // A summary and a system prompt share a role, which is why origin is checked too.
            // Fall through rather than scrolling somewhere confidently wrong.
            AutomatonDebug.LogWarning($"ConversationSearchViewModel.FindMatchedMessage: message {hit.MessageIndex} is '{byIndex.Role}' ({byIndex.OriginLabel}) but the hit says '{hit.Role}' ({hit.OriginLabel}); ignoring the position");
        }

        var probe = hit.Probe;

        if (!string.IsNullOrWhiteSpace(probe))
        {
            var sameRole = messages.FirstOrDefault(m =>
                string.Equals(m.Role, hit.Role, StringComparison.OrdinalIgnoreCase)
                && m.Content.Contains(probe, StringComparison.Ordinal));

            if (sameRole != null)
            {
                return sameRole;
            }

            var anyRole = messages.FirstOrDefault(m => m.Content.Contains(probe, StringComparison.Ordinal));
            if (anyRole != null)
            {
                return anyRole;
            }
        }

        foreach (var term in HighlightTerms)
        {
            if (string.IsNullOrWhiteSpace(term))
            {
                continue;
            }

            var match = messages.FirstOrDefault(m => m.Content.Contains(term, StringComparison.OrdinalIgnoreCase));
            if (match != null)
            {
                return match;
            }
        }

        return null;
    }

    private static string BuildTranscriptSubtitle(ConversationTranscript transcript, int messageCount)
    {
        var parts = new List<string>();

        // ProjectName is usually null because ConversationState.ProjectId holds a working
        // directory rather than a Projects row id, so fall back to showing that path.
        var project = !string.IsNullOrWhiteSpace(transcript.ProjectName)
            ? transcript.ProjectName
            : transcript.ProjectId;

        if (!string.IsNullOrWhiteSpace(project))
        {
            parts.Add(project!);
        }

        if (DateTime.TryParse(transcript.UpdatedAt, out var updated))
        {
            parts.Add(updated.ToLocalTime().ToString("d MMM yyyy HH:mm"));
        }

        parts.Add($"{messageCount} message{(messageCount == 1 ? "" : "s")}");

        if (transcript.IsArchived)
        {
            parts.Add("archived");
        }

        return string.Join("  ·  ", parts);
    }

    private void ClearTranscript(string placeholder)
    {
        TranscriptMessages = new ObservableCollection<TranscriptMessageViewModel>();
        HasTranscript = false;
        TranscriptTitle = string.Empty;
        TranscriptSubtitle = string.Empty;
        TranscriptPlaceholder = placeholder;
    }

    /// <summary>
    /// Splits the query into the bare terms used to highlight the transcript, dropping the
    /// FTS operators and quoting that mean nothing outside a MATCH expression.
    /// </summary>
    private static IReadOnlyList<string> ExtractTerms(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return Array.Empty<string>();
        }

        var operators = new HashSet<string>(StringComparer.Ordinal) { "AND", "OR", "NOT", "NEAR" };

        // The same words the search itself uses, so "the" is neither searched for nor lit up.
        var meaningful = new HashSet<string>(ConversationSearchService.MeaningfulTerms(query), StringComparer.OrdinalIgnoreCase);

        return query
            .Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Trim('"', '\'', '(', ')', '*'))
            .Where(t => t.Length > 0 && !operators.Contains(t) && meaningful.Contains(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    [RelayCommand]
    private void CopyTranscript()
    {
        AutomatonDebug.Log("ConversationSearchViewModel.CopyTranscript: Entry");

        if (TranscriptMessages.Count == 0)
        {
            AutomatonDebug.Log("ConversationSearchViewModel.CopyTranscript: Exit - no transcript loaded");
            return;
        }

        var text = string.Join(
            Environment.NewLine + Environment.NewLine,
            TranscriptMessages.Select(m => $"[{m.RoleLabel}]{Environment.NewLine}{m.Content}"));

        CopyRequested?.Invoke(this, text);
        AutomatonDebug.Log($"ConversationSearchViewModel.CopyTranscript: Exiting - copied {text.Length} char(s)");
    }

    [RelayCommand]
    private void CopyMessage(TranscriptMessageViewModel? message)
    {
        AutomatonDebug.Log($"ConversationSearchViewModel.CopyMessage: Entry - index={message?.Index ?? -1}");

        if (message == null)
        {
            AutomatonDebug.Log("ConversationSearchViewModel.CopyMessage: Exit - null message");
            return;
        }

        CopyRequested?.Invoke(this, message.Content ?? string.Empty);
        AutomatonDebug.Log("ConversationSearchViewModel.CopyMessage: Exiting");
    }

    private readonly record struct SearchOutcome(List<ConversationHitGroupViewModel> Groups, int HitCount);
}

/// <summary>
/// A conversation containing at least one match — the top level of the hit tree.
/// </summary>
public partial class ConversationHitGroupViewModel : ObservableObject
{
    [ObservableProperty]
    private string _hitCountLabel = string.Empty;

    public ConversationHitGroupViewModel(string sessionId, ConversationSummary? summary)
    {
        SessionId = sessionId ?? string.Empty;
        Summary = summary;

        Title = !string.IsNullOrWhiteSpace(summary?.Title)
            ? summary!.Title
            : "(conversation no longer stored)";

        Subtitle = BuildSubtitle(summary);
        IsMissing = summary == null;
    }

    public string SessionId { get; }

    public ConversationSummary? Summary { get; }

    public string Title { get; }

    public string Subtitle { get; }

    /// <summary>
    /// True when the index still holds the conversation but nothing is stored for it, which
    /// happens when a conversation was deleted without its index rows being cleaned up.
    /// </summary>
    public bool IsMissing { get; }

    public ObservableCollection<ConversationHitViewModel> Hits { get; } = new();

    /// <summary>Position of this conversation's best hit in the search's own order; lower is better.</summary>
    public int BestRank { get; init; }

    /// <summary>When the conversation was last saved, for sorting by date. MinValue when unknown.</summary>
    public DateTime LastActive => DateTime.TryParse(Summary?.UpdatedAt, null, System.Globalization.DateTimeStyles.RoundtripKind, out var at)
        ? at.ToUniversalTime()
        : DateTime.MinValue;

    /// <summary>The highest tag on any of this conversation's hits, or -1 when none is tagged.</summary>
    [ObservableProperty]
    private int _maxImportance = -1;

    public string ImportanceLabel => MaxImportance < 0 ? string.Empty : $"\u2605 {MaxImportance}";

    public bool HasImportance => MaxImportance >= 0;

    public void RefreshHitCount()
    {
        HitCountLabel = Hits.Count == 1 ? "1 match" : $"{Hits.Count} matches";
    }

    public void RefreshImportance()
    {
        MaxImportance = Hits.Count == 0 ? -1 : Hits.Max(h => h.Importance ?? -1);
        OnPropertyChanged(nameof(ImportanceLabel));
        OnPropertyChanged(nameof(HasImportance));
    }

    /// <summary>
    /// Orders this conversation's hits to match the list's mode: by tag when sorting by
    /// importance, otherwise by the search's own rank. Date, matches and title are properties
    /// of the conversation, not the hit, so they leave hits in rank order.
    /// </summary>
    public void SortHits(string mode, bool descending)
    {
        IEnumerable<ConversationHitViewModel> ordered = mode == ConversationSearchViewModel.SortImportance
            ? (descending ? Hits.OrderByDescending(h => h.Importance ?? -1) : Hits.OrderBy(h => h.Importance ?? -1)).ThenBy(h => h.Rank)
            : mode == ConversationSearchViewModel.SortRelevance && !descending
                ? Hits.OrderByDescending(h => h.Rank)
                : Hits.OrderBy(h => h.Rank);

        var list = ordered.ToList();
        if (list.SequenceEqual(Hits))
        {
            return;
        }

        Hits.Clear();
        foreach (var hit in list)
        {
            Hits.Add(hit);
        }
    }

    private static string BuildSubtitle(ConversationSummary? summary)
    {
        if (summary == null)
        {
            return "not in conversation history";
        }

        var parts = new List<string>();

        var project = !string.IsNullOrWhiteSpace(summary.ProjectName)
            ? summary.ProjectName
            : summary.ProjectId;

        if (!string.IsNullOrWhiteSpace(project))
        {
            parts.Add(project!);
        }

        if (DateTime.TryParse(summary.UpdatedAt, out var updated))
        {
            parts.Add(updated.ToLocalTime().ToString("d MMM yyyy"));
        }

        if (summary.IsArchived)
        {
            parts.Add("archived");
        }

        return string.Join("  ·  ", parts);
    }
}

/// <summary>One score on the tag menu.</summary>
public sealed record TagChoice(int Score)
{
    public string Label => Score switch
    {
        0 => "0 \u2014 irrelevant",
        10 => "10 \u2014 important memory",
        _ => Score.ToString(),
    };
}

/// <summary>
/// A single matching message under a <see cref="ConversationHitGroupViewModel"/>.
/// </summary>
public partial class ConversationHitViewModel : ObservableObject
{
    /// <summary>The reader's tag, 0..10, or null when untagged. Saved as soon as it changes.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ImportanceLabel))]
    [NotifyPropertyChangedFor(nameof(HasImportance))]
    [NotifyPropertyChangedFor(nameof(IsIrrelevant))]
    private int? _importance;

    public string ImportanceLabel => Importance == null ? string.Empty : $"\u2605 {Importance}";

    public bool HasImportance => Importance != null;

    public bool IsIrrelevant => Importance == 0;

    /// <summary>Position in the search's own order; lower is better.</summary>
    public int Rank { get; init; }

    /// <summary>The stored row this hit came from; with <see cref="MessageId"/>, the key a tag is saved under.</summary>
    public string StateId { get; }

    /// <summary>False for an index row with no stored message behind it, which cannot be tagged.</summary>
    public bool CanTag => !string.IsNullOrWhiteSpace(StateId) && !string.IsNullOrWhiteSpace(MessageId);

    public ConversationHitViewModel(ConversationHitGroupViewModel group, ConversationMessageHit hit)
    {
        Group = group;
        StateId = hit?.StateId ?? string.Empty;
        _importance = hit?.Importance;
        Role = hit?.Role ?? string.Empty;
        MarkedSnippet = hit?.MarkedSnippet ?? string.Empty;
        Probe = BuildProbe(MarkedSnippet);
        RoleLabel = TranscriptMessageViewModel.BuildRoleLabel(Role);
        MessageIndex = hit?.MessageIndex ?? -1;
        MessageId = hit?.MessageId;
        IsSemantic = hit?.MatchKind == MatchKinds.Semantic;
        Origin = SearchOrigins.Normalize(hit?.Origin);
        IsCompressed = Origin == SearchOrigins.Compressed;
        OriginLabel = IsCompressed ? "compressed" : "raw";
    }

    public ConversationHitGroupViewModel Group { get; }

    public string Role { get; }

    public string RoleLabel { get; }

    /// <summary>
    /// Snippet with the search-match markers still in place, for the highlighting text block.
    /// </summary>
    public string MarkedSnippet { get; }

    /// <summary>
    /// The snippet with markers and edge ellipses removed. FTS5's snippet() returns a
    /// contiguous run of the original text, so this is a verbatim substring of the indexed
    /// message and can be used to find that message in a loaded transcript.
    /// </summary>
    public string Probe { get; }

    /// <summary>
    /// The matched message's position in the transcript, or -1 when this hit came from keyword
    /// search and so has a probe instead.
    /// </summary>
    public int MessageIndex { get; }

    /// <summary>The matched message's id, when the index recorded one.</summary>
    public string? MessageId { get; }

    /// <summary>True when this was found by meaning, so its snippet has no highlighted terms.</summary>
    public bool IsSemantic { get; }

    /// <summary>"raw" or "compressed"; see <see cref="SearchOrigins"/>.</summary>
    public string Origin { get; }

    /// <summary>True when the matched text is a compaction summary rather than a message as sent.</summary>
    public bool IsCompressed { get; }

    /// <summary>The origin as the list shows it beside the role.</summary>
    public string OriginLabel { get; }

    private static string BuildProbe(string markedSnippet)
    {
        if (string.IsNullOrEmpty(markedSnippet))
        {
            return string.Empty;
        }

        var plain = markedSnippet
            .Replace(ConversationSearchService.HighlightStart, string.Empty, StringComparison.Ordinal)
            .Replace(ConversationSearchService.HighlightEnd, string.Empty, StringComparison.Ordinal);

        if (plain.StartsWith("...", StringComparison.Ordinal))
        {
            plain = plain[3..];
        }

        if (plain.EndsWith("...", StringComparison.Ordinal))
        {
            plain = plain[..^3];
        }

        return plain;
    }
}

/// <summary>
/// One message of the transcript shown in the right-hand pane.
/// </summary>
public partial class TranscriptMessageViewModel : ObservableObject
{
    /// <summary>
    /// True for the message the selected hit came from, so the view can mark it.
    /// </summary>
    [ObservableProperty]
    private bool _isMatch;

    public TranscriptMessageViewModel(ConversationTranscriptMessage message)
    {
        Index = message?.Index ?? 0;
        MessageId = message?.MessageId ?? string.Empty;
        Role = message?.Role ?? string.Empty;
        Content = message?.Content ?? string.Empty;
        IsCompressed = message?.IsCompressed ?? false;
        OriginLabel = IsCompressed ? "compressed" : "raw";
        RoleLabel = IsCompressed ? "Compaction summary" : BuildRoleLabel(Role);
        IsUser = string.Equals(Role, "user", StringComparison.OrdinalIgnoreCase);
        IsAssistant = string.Equals(Role, "assistant", StringComparison.OrdinalIgnoreCase);
        IsTool = string.Equals(Role, "tool", StringComparison.OrdinalIgnoreCase);
        IsSystem = string.Equals(Role, "system", StringComparison.OrdinalIgnoreCase);
    }

    public int Index { get; }

    /// <summary>The stored message's id, empty when the transcript came from the legacy JSON.</summary>
    public string MessageId { get; }

    public string Role { get; }

    public string RoleLabel { get; }

    public string Content { get; }

    public bool IsUser { get; }

    public bool IsAssistant { get; }

    public bool IsTool { get; }

    public bool IsSystem { get; }

    /// <summary>True when this entry is a compaction summary, shown after the raw messages it condensed.</summary>
    public bool IsCompressed { get; }

    /// <summary>"raw" or "compressed", shown beside the role.</summary>
    public string OriginLabel { get; }

    public static string BuildRoleLabel(string role)
    {
        if (string.IsNullOrWhiteSpace(role))
        {
            return "Message";
        }

        return role.ToLowerInvariant() switch
        {
            "user" => "You",
            "assistant" => "Automaton",
            "tool" => "Tool",
            "system" => "System",
            _ => char.ToUpperInvariant(role[0]) + role[1..]
        };
    }
}
