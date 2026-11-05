using System.Collections;
using System.Reflection;
using Automaton.AI.Interfaces;
using Automaton.Cli.Pages;
using Automaton.Cli.Services;
using Automaton.Cli.Shell;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Services.Search;
using Terminal.Gui;
using Xunit;
using Tui = Terminal.Gui.Application;
using CliApplication = Automaton.Cli.Services.Application;

namespace Automaton.Cli.Tests;

[CollectionDefinition("SearchHistoryUi", DisableParallelization = true)]
public sealed class SearchHistoryUiCollection { }

[Collection("SearchHistoryUi")]
public sealed partial class SearchHistoryPageTests : IDisposable
{
    private readonly SynchronizationContext? _previous = SynchronizationContext.Current;
    private readonly AppShell _shell;
    private readonly CliWorkspaceService _workspace = new();
    private readonly string _folder = Directory.CreateDirectory(Path.Combine(CliTestEnvironment.HomeDirectory, "search-ui", Guid.NewGuid().ToString("N"))).FullName;
    public SearchHistoryPageTests()
    {
        Tui.Init(new FakeDriver()); _shell = new AppShell(); _shell.InitializeUi(); Pump();
        SynchronizationContext.SetSynchronizationContext(_previous);
    }
    public void Dispose() { _shell.Dispose(); Tui.Shutdown(); SynchronizationContext.SetSynchronizationContext(_previous); }

    private async Task<CliChat> Save(string name, params string[] content)
    {
        var project = _workspace.AddProject(_folder);
        var chat = await _workspace.CreateChatAsync(project.Id, name);
        var persistence = new CliConversationPersistence(chat.StateId, project.Id);
        var state = Assert.IsType<ConversationState>(await persistence.LoadStateAsync());
        state.Messages = content.Select((body, index) => new Message { Id = name + "-" + index, Role = "assistant", Content = body }).ToList();
        Assert.True(await persistence.SaveStateAsync(state));
        return chat;
    }

    [Fact]
    public async Task Search_prompts_pages_filters_and_opens_exact_local_message_and_archived_chapter()
    {
        var query = "search" + Guid.NewGuid().ToString("N");
        var chat = await Save("Paged", Enumerable.Range(0, 25).Select(i => query + " result " + i).ToArray());
        var archived = await Save("Archived", query + " historical");
        ConfigDatabase.Instance.RecordFullTranscript(archived.StateId, [], [query + " earlier chapter"]);
        await _workspace.SetArchivedAsync(archived.StateId, true);
        _shell.Navigate("search"); Pump(); Key((Key)'q'); await Answer(query);
        await Until(() => SearchRows.Count == 20);
        Assert.All(SearchRows, item => Assert.Equal(chat.StateId, item.Hit!.StateId));
        Key((Key)'n'); await Until(() => SearchRows.Count == 5 && SearchRows[0].Page.Offset == 20);
        Key((Key)'p'); await Until(() => SearchRows.Count == 20 && SearchRows[0].Page.Offset == 0);
        var selected = SearchRows[0].Hit!;
        Key(Terminal.Gui.Key.Enter); await Until(() => Current == _shell.History && HistoryRows.Count == 1);
        Assert.Equal(selected.MessageId, HistoryRows[0].Message!.MessageId);
        Assert.Equal(selected.StateId, HistoryRows[0].Page.StateId);
        Key(Terminal.Gui.Key.Enter); await Until(() => _shell.History.Root.Subviews.OfType<Dialog>().Any());
        Assert.Contains(query, Details()); Key(Terminal.Gui.Key.Esc); Key(Terminal.Gui.Key.Esc);
        await Until(() => Current == _shell.Search && SearchRows.Count == 20);
        Key((Key)'u'); await Until(() => SearchRows.Count > 0 && SearchRows[0].Request.Archive == "all");
        Key((Key)'u'); await Until(() => SearchRows.Count == 2 && SearchRows[0].Request.Archive == "archived");
        Key((Key)'i'); await Until(() => SearchRows.Count == 1 && SearchRows[0].Request.Origin == "raw");
        Key((Key)'i'); await Until(() => SearchRows.Count == 1 && SearchRows[0].Request.Origin == "compressed");
        Key(Terminal.Gui.Key.Enter); await Until(() => Current == _shell.History && HistoryRows.Count == 1);
        Assert.Equal("chapters", HistoryRows[0].Page.Store);
        Assert.Equal(query + " earlier chapter", HistoryRows[0].Message!.Content);
        string? opened = null; _shell.History.OpenRequested = id => { opened = id; return Task.CompletedTask; };
        Key((Key)'o'); await Until(() => opened != null); Assert.Equal(archived.StateId, opened);
    }

    [Fact]
    public async Task History_reads_bounded_body_chunks_and_whole_transcript_pages_and_returns_to_its_origin()
    {
        var chat = await Save("Large", new string('α', 4000));
        // Build a surrogate-pair-containing tail without relying on UTF-16 offsets.
        var db = ConfigDatabase.Instance;
        db.RecordFullTranscript(chat.StateId, Enumerable.Range(1, 24).Select(i => new Dictionary<string, object?>
            { ["messageId"] = "extra-" + i, ["role"] = "user", ["content"] = "More " + i }).ToList(), ["Saved chapter"]);
        db.RecordFullTranscript(chat.StateId, [new Dictionary<string, object?>
            { ["messageId"] = "Large-0", ["role"] = "assistant", ["content"] = new string('α', 4000) + "😀tail\u001b[31m" }], []);
        _shell.ShowLocalHistory(new(chat.StateId, MessageId: "Large-0"));
        await Until(() => HistoryRows.Count == 1 && HistoryRows[0].Message!.HasMoreContent);
        Assert.Equal(4000, HistoryRows[0].Message!.Content.Length);
        Key((Key)']'); await Until(() => HistoryRows.Count == 1 && HistoryRows[0].Request.ContentOffset == 4000);
        Assert.StartsWith("😀tail", HistoryRows[0].Message!.Content);
        Key(Terminal.Gui.Key.Enter); await Until(() => _shell.History.Root.Subviews.OfType<Dialog>().Any());
        Assert.DoesNotContain('\u001b', Details()); Key(Terminal.Gui.Key.Esc);
        Key((Key)'['); await Until(() => HistoryRows.Count == 1 && HistoryRows[0].Request.ContentOffset == 0);
        Key((Key)'f'); await Until(() => HistoryRows.Count == 20 && HistoryRows[0].Request.MessageId == null);
        Key((Key)'n'); await Until(() => HistoryRows.Count == 5 && HistoryRows[0].Page.Offset == 20);
        Key((Key)'p'); await Until(() => HistoryRows.Count == 20 && HistoryRows[0].Page.Offset == 0);
        Key((Key)'c'); await Until(() => HistoryRows.Count == 1 && HistoryRows[0].Page.Store == "chapters");
        Key(Terminal.Gui.Key.Esc); await Until(() => Current == _shell.Chat);
        _shell.Chats.SetProject(chat.ProjectId); _shell.Navigate("chats");
        await Select(_shell.Chats, item => item.Tag is CliChat row && row.StateId == chat.StateId);
        Key((Key)'j'); await Until(() => Current == _shell.History && HistoryRows.Count == 20);
        Key(Terminal.Gui.Key.Esc); await Until(() => Current == _shell.Chats);
    }

    [Fact]
    public async Task Query_change_and_navigation_cancel_waiters_and_late_results_never_activate_a_chat()
    {
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _shell.Search.ReadPage = async (request, token) =>
        {
            if (request.Query == "first")
            {
                firstEntered.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, token); }
                catch (OperationCanceledException) { cancelled.TrySetResult(); throw; }
            }
            return new("local", "test", "current", 0, 20, false, [new() { StateId = "correct-state", MessageId = "correct-message", MarkedSnippet = request.Query }]);
        };
        _shell.Search.SetQuery("first"); _shell.Navigate("search");
        await Until(() => firstEntered.Task.IsCompleted);
        Key((Key)'q'); await Answer("second");
        await Until(() => cancelled.Task.IsCompleted && SearchRows.Count == 1 && SearchRows[0].Request.Query == "second");
        Key((Key)'q'); await Until(() => _shell.Search.Root.Subviews.OfType<TextField>().Any());
        _shell.Navigate("chat"); Pump();
        Assert.Empty(_shell.Search.Root.Subviews.OfType<TextField>());
        Assert.Equal(_shell.Chat, Current);
        Assert.Empty(_shell.History.Root.Subviews.OfType<Dialog>());
    }

    [Fact]
    public async Task Legacy_embedded_summary_search_opens_its_exact_chapter_without_rewriting_the_source()
    {
        var query = "oldsummary" + Guid.NewGuid().ToString("N");
        var chat = await Save("Legacy");
        var persistence = new CliConversationPersistence(chat.StateId, chat.ProjectId);
        var state = Assert.IsType<ConversationState>(await persistence.LoadStateAsync());
        var merged = "Base instructions\n\n[Compressed shorthand context]\n" + query;
        state.Messages = [new() { Id = "system", Role = "system", Content = merged }, new() { Id = "user", Role = "user", Content = "Later input" }];
        Assert.True(await persistence.SaveStateAsync(state));
        var db = ConfigDatabase.Instance;
        db.Execute("DELETE FROM ConversationMessagesFull WHERE StateId=@id", new Microsoft.Data.Sqlite.SqliteParameter("@id", chat.StateId));
        db.Execute("DELETE FROM ConversationSummaries WHERE StateId=@id", new Microsoft.Data.Sqlite.SqliteParameter("@id", chat.StateId));
        db.Execute("UPDATE ConversationState SET Revision=Revision+1 WHERE Id=@id", new Microsoft.Data.Sqlite.SqliteParameter("@id", chat.StateId));
        _shell.Search.SetQuery(query); _shell.Navigate("search");
        await Until(() => SearchRows.Count == 1 && SearchRows[0].Hit!.Origin == "compressed");
        var hit = SearchRows[0].Hit!;
        Assert.Equal("legacy-summary/" + chat.StateId + "/2", hit.MessageId);
        Key(Terminal.Gui.Key.Enter); await Until(() => Current == _shell.History && HistoryRows.Count == 1);
        Assert.Equal(hit.MessageId, HistoryRows[0].Message!.MessageId);
        Assert.Equal("[Compressed shorthand context]\n" + query, HistoryRows[0].Message!.Content);
        Assert.Equal(merged, (await persistence.LoadStateAsync())!.Messages[0].Content);
    }

    [Fact]
    public async Task Running_host_owns_the_index_in_standalone_mode_and_releases_it_after_shutdown()
    {
        await using (var app = NewApplication())
        {
            app.InitializeSearchIndex(_shell.Chat, new() { QuietPeriod = TimeSpan.Zero });
            var indexer = Assert.IsType<SearchIndexer>(SearchIndexer.Current);
            var chat = await Save("Hosted", "hostneedle" + Guid.NewGuid().ToString("N"));
            var body = new CliHistoryService().Read(chat.StateId, false, 0, 1, null, 0, 4000, default).Messages[0].Content;
            var service = new CliSearchService();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var page = await service.SearchInteractiveAsync(body, 0, 20, chat.ProjectId, "active", "all", indexer, timeout.Token);
            Assert.Equal(chat.StateId, Assert.Single(page.Hits).StateId); Assert.Equal("current", page.Freshness);
            Assert.Throws<InvalidOperationException>(() => service.Search(body, 0, 20, chat.ProjectId, "active", "all", false, default));
        }
        Assert.Null(SearchIndexer.Current);
        using var lease = new FileStream(SearchDatabase.PathFor(ConfigDatabase.Instance.DatabasePath) + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    [Fact]
    public async Task Resume_from_search_uses_the_existing_complete_turn_switch_gate_and_slash_commands_open_local_pages()
    {
        var initial = await Save("Initial", "initial");
        var query = "target" + Guid.NewGuid().ToString("N"); var target = await Save("Target", query);
        await using var app = NewApplication();
        var context = new ToolContext(); IAIProvider provider = await app.SwitchToSavedChatAsync(_shell.Chat, context, initial.StateId);
        app.ConfigureWorkspacePages(_shell, context, () => provider, next => provider = next);
        var slash = typeof(CliApplication).GetMethod("TryHandleSlashCommandAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await ((Task)slash.Invoke(app, ["/search " + query, _shell, _shell.Chat, context, provider])!);
        await Until(() => Current == _shell.Search && SearchRows.Count == 1);
        var turns = (CliTurnCoordinator)typeof(CliApplication).GetField("_turns", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(app)!;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = turns.RunAsync(_shell.Chat, context, default, async _ => { entered.TrySetResult(); await finish.Task; });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        try
        {
            Key((Key)'o'); await Until(() => Footer(_shell.Search).Contains("current turn", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(initial.StateId, context.ConversationStateId);
        }
        finally { finish.TrySetResult(); await run.WaitAsync(TimeSpan.FromSeconds(3)); }
        Key((Key)'o'); await Until(() => Current == _shell.Chat && context.ConversationStateId == target.StateId);
        await ((Task)slash.Invoke(app, ["/history", _shell, _shell.Chat, context, provider])!);
        await Until(() => Current == _shell.History && HistoryRows.Count == 1);
        Assert.Equal(target.StateId, HistoryRows[0].Page.StateId);
    }

    private CliApplication NewApplication() => new(new AppConfig { DefaultProvider = "mock", Providers = new()
        { ["mock"] = new ProviderConfig { Type = "mock", DefaultModel = "model" } } });
    private IShellPage? Current => Tui.Top.Subviews.OfType<ContentHost>().Single().Current;
    private List<CliSearchSelection> SearchRows => Rows(_shell.Search).Select(item => item.Tag).OfType<CliSearchSelection>().Where(item => item.Hit != null).ToList();
    private List<CliHistorySelection> HistoryRows => Rows(_shell.History).Select(item => item.Tag).OfType<CliHistorySelection>().Where(item => item.Message != null).ToList();
    private static List<PageListItem> Rows(ListPageBase page) => page.Root.Subviews.OfType<ListView>().Single().Source?.ToList() is IList list ? list.Cast<PageListItem>().ToList() : [];
    private string Details() => string.Join("\n", Descendants(_shell.History.Root).OfType<TextView>().Select(view => view.Text.ToString()));
    private static IEnumerable<View> Descendants(View root) => root.Subviews.SelectMany(view => new[] { view }.Concat(Descendants(view)));
    private static string Footer(ListPageBase page) => page.Root.Subviews.OfType<Label>().First().Text.ToString() ?? "";
    private async Task Select(ListPageBase page, Func<PageListItem, bool> predicate)
    {
        await Until(() => Rows(page).Any(predicate));
        var list = page.Root.Subviews.OfType<ListView>().Single(); list.SelectedItem = Rows(page).FindIndex(item => predicate(item)); list.SetFocus();
    }
    private async Task Answer(string answer)
    {
        await Until(() => Current?.Root.Subviews.OfType<TextField>().Any() == true);
        Current!.Root.Subviews.OfType<TextField>().Single().Text = answer; Key(Terminal.Gui.Key.Enter); Pump();
    }
    private static void Key(Key key) => UiActionTestDriver.ActionOrKey(key);
    private static void Pump() { for (var i = 0; i < 8; i++) Tui.MainLoop?.MainIteration(); }
    private static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(8);
        while (!condition() && DateTime.UtcNow < deadline) { Pump(); await Task.Delay(10); }
        Pump(); Assert.True(condition(), "Search/history UI did not reach the expected state.");
    }
}
