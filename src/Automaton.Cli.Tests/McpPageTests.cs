using System.Reflection;
using Automaton.Cli.Pages;
using Automaton.Cli.Services;
using Automaton.Cli.Shell;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Terminal.Gui;
using Xunit;
using Tui = Terminal.Gui.Application;
using CliApplication = Automaton.Cli.Services.Application;

namespace Automaton.Cli.Tests;

[Collection("SearchHistoryUi")]
public sealed class McpPageTests : IDisposable
{
    private readonly SynchronizationContext? _previous = SynchronizationContext.Current;
    private readonly AppShell _shell;
    private readonly string _folder = Directory.CreateDirectory(Path.Combine(CliTestEnvironment.HomeDirectory, "mcp-ui", Guid.NewGuid().ToString("N"))).FullName;
    public McpPageTests()
    {
        Tui.Init(new FakeDriver()); _shell = new AppShell(); _shell.InitializeUi(); Pump(); SynchronizationContext.SetSynchronizationContext(_previous);
    }
    public void Dispose() { _shell.Dispose(); Tui.Shutdown(); SynchronizationContext.SetSynchronizationContext(_previous); }
    private static void Pump() { for (var i = 0; i < 8; i++) Tui.MainLoop.MainIteration(); }
    private static IEnumerable<View> Descendants(View view) => view.Subviews.SelectMany(child => new[] { child }.Concat(Descendants(child)));
    private static T Field<T>(object value, Type owner, string name) => (T)owner.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(value)!;
    private void Press(char key) { UiActionTestDriver.TryAction(_shell.Mcp, (Key)key); Pump(); }
    private async Task Until(Func<bool> condition)
    {
        var end = DateTime.UtcNow.AddSeconds(5);
        while (!condition() && DateTime.UtcNow < end) { Pump(); await Task.Delay(5); }
        Pump(); Assert.True(condition());
    }
    private async Task Idle() => await Until(() => Field<int>(_shell.Mcp, typeof(WorkspaceListPage), "_busy") == 0);
    private async Task<McpConfigurationTests.Store> Configure(CliApplication app)
    {
        app.ConfigureMcpPage(_shell); var server = McpFixtures.Stdio(_folder); server.Environment["API_TOKEN"] = "private-value";
        var store = new McpConfigurationTests.Store(new() { McpServers = [server] });
        _shell.Mcp.Configuration = new CliMcpConfiguration(store); _shell.Navigate("mcp");
        await Until(() => Field<ListView>(_shell.Mcp, typeof(ListPageBase), "_listView").Source?.Count == 1);
        return store;
    }
    private static CliApplication App() => new(new AppConfig { DefaultProvider = "mock", Providers = new() { ["mock"] = new() { Type = "mock", DefaultModel = "model" } } });

    [Fact]
    public async Task Page_lists_without_launching_and_connect_disconnect_enable_and_reconnect_are_explicit()
    {
        await using var app = App(); var store = await Configure(app); var host = _shell.Mcp.Host!;
        Assert.False(File.Exists(Path.Combine(_folder, "fixture.log")));
        Press('v'); await Idle(); await Until(() => Field<Dialog?>(_shell.Mcp, typeof(ListPageBase), "_details") != null);
        var dialog = Field<Dialog>(_shell.Mcp, typeof(ListPageBase), "_details"); var details = Assert.Single(Descendants(dialog).OfType<TextView>()).Text.ToString();
        Assert.Contains("API_TOKEN", details); Assert.DoesNotContain("private-value", details);
        _shell.Mcp.HandleDialogKeys(new View.KeyEventEventArgs(new KeyEvent(Key.Esc, new KeyModifiers())));
        Press('c'); await Idle(); Assert.Equal("connected", Assert.Single(host.Statuses()).State);
        Press('x'); await Idle(); McpFixtures.AssertExited(_folder);
        Press('e'); await Idle(); Assert.False(store.Current.McpServers[0].Enabled);
        Press('c'); await Idle(); Assert.Single(McpFixtures.Records(_folder), item => item.GetProperty("method").GetString() == "started");
        Press('e'); await Idle(); Assert.True(store.Current.McpServers[0].Enabled);
        Assert.Single(McpFixtures.Records(_folder), item => item.GetProperty("method").GetString() == "started");
        Press('c'); await Idle(); Press('g'); await Idle();
        Assert.Equal(3, McpFixtures.Records(_folder).Count(item => item.GetProperty("method").GetString() == "started"));
        await app.DisposeAsync(); McpFixtures.AssertExited(_folder);
    }

    [Fact]
    public async Task Visible_test_action_uses_a_temporary_connection_without_replacing_the_runtime_registry()
    {
        await using var app = App(); await Configure(app); var runtimeRegistry = Automaton.Core.Services.ToolRegistry.Current;
        UiActionTestDriver.TryAction(_shell.Mcp, (Key)'f'); Pump(); await Idle();
        await Until(() => Field<Dialog?>(_shell.Mcp, typeof(ListPageBase), "_details") != null);
        Assert.Same(runtimeRegistry, Automaton.Core.Services.ToolRegistry.Current); Assert.Empty(_shell.Mcp.Host!.Statuses());
        Assert.Single(McpFixtures.Records(_folder), item => item.GetProperty("method").GetString() == "started"); McpFixtures.AssertExited(_folder);
    }

    [Fact]
    public async Task Application_shutdown_waits_for_activation_cleanup_before_releasing_owned_services()
    {
        var app = App(); var gate = Field<CliTurnCoordinator>(app, typeof(CliApplication), "_turns");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = false;
        var operation = gate.TryActivateAsync(async () => { entered.SetResult(); await release.Task; finished = true; }, default);
        await entered.Task; var disposing = app.DisposeAsync().AsTask();
        try { Assert.False(disposing.IsCompleted); Assert.False(finished); }
        finally { release.SetResult(); await operation; await disposing.WaitAsync(TimeSpan.FromSeconds(5)); }
        Assert.True(finished);
    }

    [Fact]
    public async Task Definition_save_and_remove_use_redacted_review_and_explicit_buttons_without_starting_a_server()
    {
        await using var app = App(); var store = await Configure(app); var server = McpFixtures.Stdio(_folder, name: "reviewed"); server.Environment["API_TOKEN"] = "private-review-value";
        var file = Path.Combine(_folder, "definition.json"); await File.WriteAllTextAsync(file, System.Text.Json.JsonSerializer.Serialize(server));
        async Task StartSave()
        {
            Press('n'); await Until(() => _shell.Mcp.Root.Subviews.OfType<TextField>().Any());
            var input = _shell.Mcp.Root.Subviews.OfType<TextField>().Single(); input.Text = file; input.SetFocus(); Tui.Top.ProcessKey(new(Key.Enter, new()));
            await Until(() => Descendants(_shell.Mcp.Root).OfType<TextView>().Any());
            var text = Descendants(_shell.Mcp.Root).OfType<TextView>().Single().Text.ToString(); Assert.Contains("API_TOKEN", text); Assert.DoesNotContain("private-review-value", text);
        }
        await StartSave(); await UiActionTestDriver.ConfirmAsync(_shell.Mcp, "Cancel"); await Idle(); Assert.Equal(0, store.Writes);
        await StartSave(); await UiActionTestDriver.ConfirmAsync(_shell.Mcp, "Save"); await Idle(); Assert.Equal(1, store.Writes); Assert.False(File.Exists(Path.Combine(_folder, "reviewed.log")));
        var list = Field<ListView>(_shell.Mcp, typeof(ListPageBase), "_listView"); await Until(() => list.Source?.Count == 2);
        list.SelectedItem = list.Source.ToList().Cast<PageListItem>().ToList().FindIndex(row => row.Key == "REVIEWED");
        Press('d'); await UiActionTestDriver.ConfirmAsync(_shell.Mcp, "Cancel"); await Idle(); Assert.Equal(2, store.Current.McpServers!.Count);
        Press('d'); await UiActionTestDriver.ConfirmAsync(_shell.Mcp, "Remove"); await Idle(); Assert.Single(store.Current.McpServers!); Assert.False(File.Exists(Path.Combine(_folder, "reviewed.log")));
    }

    [Fact]
    public async Task Active_turn_refuses_server_start_and_navigation_cancels_pending_configuration_prompts()
    {
        await using var app = App(); var store = await Configure(app);
        var gate = Field<CliTurnCoordinator>(app, typeof(CliApplication), "_turns");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = gate.RunAsync(_shell.Chat, new ToolContext(), default, async _ => { entered.SetResult(); await release.Task; });
        await entered.Task;
        try
        {
            Press('c'); await Idle();
            Assert.Contains("Stop the current turn", Field<Label>(_shell.Mcp, typeof(ListPageBase), "_footer").Text.ToString());
            Assert.False(File.Exists(Path.Combine(_folder, "fixture.log")));
        }
        finally { release.SetResult(); await running; }
        Press('n'); await Until(() => Field<object?>(_shell.Mcp, typeof(ListPageBase), "_promptTcs") != null);
        _shell.Navigate("chat"); await Idle(); Assert.Equal(0, store.Writes); Assert.False(File.Exists(Path.Combine(_folder, "fixture.log")));
    }
}
