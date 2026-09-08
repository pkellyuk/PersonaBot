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
    // Three independent switches, none exclusive: which origins keyword search reads (raw
    // messages, compaction summaries) and whether hits found by meaning are merged in. They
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
        ? "Also return messages that mean what you typed, even when they share no word with it."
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
            Groups = new ObservableCollection<ConversationHitGroupViewModel>(built.Groups);
            HasSearched = true;

            StatusText = built.HitCount == 0
                ? $"No matches for \"{query}\"."
                : $"{built.HitCount} match{(built.HitCount == 1 ? "" : "es")} in {built.Groups.Count} conversation{(built.Groups.Count == 1 ? "" : "s")}.";

            if (built.HitCount == 0)
            {
                var nothingTicked = !IncludeRaw && !IncludeCompressed;
                StatusText = nothingTicked
                    ? "Tick Full messages or Summaries to search something."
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
        AutomatonDebug.Log($"ConversationSearchViewModel.BuildGroups: Entry - query='{query}', origins={string.Join("+", origins)}, semantic={semantic}");

        if (origins.Count == 0)
        {
            AutomatonDebug.Log("ConversationSearchViewModel.BuildGroups: Exit - neither full messages nor summaries are ticked");
            return new SearchOutcome(new List<ConversationHitGroupViewModel>(), 0);
        }

        var hits = ConversationSearchService.Instance
            .SearchMessagesAsync(query, MaxHits, semantic: semantic, cancellationToken: token, origins: origins)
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
        // where its conversation sits in the list.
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
                group = new ConversationHitGroupViewModel(hit.ConversationId, summary);
                groupsBySession[hit.ConversationId] = group;
                groups.Add(group);
            }

            group.Hits.Add(new ConversationHitViewModel(group, hit));
            hitCount++;
        }

        foreach (var group in groups)
        {
            group.RefreshHitCount();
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

        return query
            .Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Trim('"', '\'', '(', ')', '*'))
            .Where(t => t.Length > 0 && !operators.Contains(t))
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

    public void RefreshHitCount()
    {
        HitCountLabel = Hits.Count == 1 ? "1 match" : $"{Hits.Count} matches";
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

/// <summary>
/// A single matching message under a <see cref="ConversationHitGroupViewModel"/>.
/// </summary>
public class ConversationHitViewModel
{
    public ConversationHitViewModel(ConversationHitGroupViewModel group, ConversationMessageHit hit)
    {
        Group = group;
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
