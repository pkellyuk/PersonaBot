using Automaton.Cli.Pages;
using Automaton.Cli.Services;
using Automaton.Cli.Shell;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Terminal.Gui;
using Xunit;
using Tui = Terminal.Gui.Application;

namespace Automaton.Cli.Tests;

[Collection("Tui")]
public sealed class CapabilitiesPageTests : IDisposable
{
    private readonly SynchronizationContext? _previous = SynchronizationContext.Current;
    private readonly AppShell _shell = new();
    private readonly ToolRegistry _registry = new();
    private readonly Probe _read = new("read"), _worker = new("background_worker"), _mcp = new("mcp_fixture_inspect");
    private readonly AppConfig _config = new() { DefaultProvider = "fixture", Llm = new() { Provider = "fixture", Model = "offline" },
        Providers = new() { ["fixture"] = new() { Type = "mock", DefaultModel = "offline", IsCloud = true, ApiKey = "SECRET_KEY" } } };
    public CapabilitiesPageTests()
    {
        Tui.Init(new FakeDriver()); _shell.InitializeUi(); SynchronizationContext.SetSynchronizationContext(_previous);
        _registry.RegisterAsync(_read).GetAwaiter().GetResult(); _registry.RegisterAsync(_worker).GetAwaiter().GetResult(); _registry.RegisterAsync(_mcp).GetAwaiter().GetResult();
        _registry.RegisterAsync(new Probe("question")).GetAwaiter().GetResult();
        _shell.Capabilities.Configure(() => _config, _registry, () => [new("fixture", "connected", [_mcp.Id])]);
        UiActionTestDriver.ChooseShell("Tools and diagnostics"); Until(() => Rows.Any(row => row.Key == "tool:read"));
    }
    public void Dispose() { _shell.Dispose(); Tui.Shutdown(); SynchronizationContext.SetSynchronizationContext(_previous); }
    private static void Pump() { for (var i = 0; i < 6; i++) { Tui.Top.LayoutSubviews(); Tui.MainLoop.MainIteration(); } }
    private static void Until(Func<bool> ready) { for (var i = 0; i < 600 && !ready(); i++) { Pump(); Thread.Sleep(5); } Assert.True(ready()); }
    private static IEnumerable<View> Find(View view) => view.Subviews.SelectMany(child => new[] { child }.Concat(Find(child)));
    private ListView List => _shell.Capabilities.Root.Subviews.OfType<ListView>().Single();
    private PageListItem[] Rows => List.Source?.ToList().Cast<PageListItem>().ToArray() ?? [];
    private void Select(string key) { List.SelectedItem = Array.FindIndex(Rows, row => row.Key == key); Assert.True(List.SelectedItem >= 0); List.SetFocus(); }
    private static void Click(Button button) { button.SetFocus(); button.ProcessKey(new(Key.Enter, new())); Pump(); }
    private string[] OpenMenu()
    {
        Click(_shell.Capabilities.Root.Subviews.OfType<Button>().Single(button => button.Text.ToString() == "Actions"));
        return Find(_shell.Capabilities.Root.Subviews.OfType<Dialog>().Single()).OfType<ListView>().Single().Source.ToList().Cast<object>().Select(item => item.ToString()!).ToArray();
    }
    private void Choose(string title)
    {
        var entries = OpenMenu(); var index = Array.IndexOf(entries, title); Assert.True(index >= 0);
        var choices = Find(_shell.Capabilities.Root.Subviews.OfType<Dialog>().Single()).OfType<ListView>().Single();
        choices.SelectedItem = index; choices.SetFocus(); choices.ProcessKey(new(Key.Enter, new())); Pump();
    }

    [Theory]
    [InlineData(50, 20)]
    [InlineData(80, 25)]
    public void Menu_navigation_and_read_only_details_work_at_supported_sizes_without_executing_a_tool(int width, int height)
    {
        ((FakeDriver)Tui.Driver).SetBufferSize(width, height); Tui.Top.Frame = new(0, 0, width, height); Pump(); Select("tool:read");
        Tui.Top.ProcessKey(new(Key.Enter, new())); Until(() => _shell.Capabilities.HasActiveDialog);
        var detail = Find(_shell.Capabilities.Root).OfType<TextView>().Single(); Assert.True(detail.ReadOnly); Assert.True(detail.WordWrap);
        Assert.Contains("permissions", detail.Text.ToString()); Assert.DoesNotContain("SECRET_KEY", detail.Text.ToString());
        var close = Find(_shell.Capabilities.Root).OfType<Button>().Single(button => button.Text.ToString() == "Close");
        Assert.InRange(close.Frame.Bottom, 1, close.SuperView!.Bounds.Height); Click(close);
        Assert.Equal(0, _read.Calls + _worker.Calls + _mcp.Calls);
    }

    [Fact]
    public void Actions_changes_mode_and_reports_only_current_additional_registry_entries()
    {
        Assert.Contains(Rows, row => row.Key == "tool:background_worker" && row.Text.Contains("conditional"));
        Assert.Contains(Rows, row => row.Key == "extra:" + _mcp.Id && row.Text.Contains("host-registered"));
        Assert.Contains(Rows, row => row.Key == "mcp:fixture" && row.Text.Contains("connected"));
        Choose("Show run capabilities"); Until(() => Rows.Any(row => row.Key == "tool:background_worker" && row.Text.Contains("unavailable")));
        Assert.Contains(Rows, row => row.Key == "tool:question" && row.Text.Contains("input-required"));
        _registry.UnregisterAsync(_mcp.Id).GetAwaiter().GetResult();
        Click(_shell.Capabilities.Root.Subviews.OfType<Button>().Single(button => button.Text.ToString() == "Refresh"));
        Until(() => Rows.All(row => row.Key != "extra:" + _mcp.Id));
        Choose("Show chat capabilities"); Until(() => Rows.Any(row => row.Key == "tool:background_worker" && row.Text.Contains("conditional")));
        Assert.Equal(0, _read.Calls + _worker.Calls + _mcp.Calls);
    }

    [Fact]
    public void Details_menu_keeps_its_captured_row_and_bare_letters_do_not_change_mode()
    {
        Select("tool:read"); var completion = _shell.Capabilities.ActionCompletion;
        foreach (var key in "rc") Tui.Top.ProcessKey(new((Key)key, new())); Pump(); Assert.Same(completion, _shell.Capabilities.ActionCompletion);
        Assert.Contains(Rows, row => row.Key == "tool:background_worker" && row.Text.Contains("conditional")); Select("tool:read");
        var entries = OpenMenu(); Select("check:model");
        var choices = Find(_shell.Capabilities.Root.Subviews.OfType<Dialog>().Single()).OfType<ListView>().Single();
        choices.SelectedItem = Array.IndexOf(entries, "Details"); choices.SetFocus(); choices.ProcessKey(new(Key.Enter, new())); Pump();
        Until(() => Find(_shell.Capabilities.Root).OfType<TextView>().Any());
        Assert.StartsWith("read [available]", Find(_shell.Capabilities.Root).OfType<TextView>().Single().Text.ToString());
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Resize_keeps_the_selected_row_visible_without_changing_its_identity(bool last)
    {
        ((FakeDriver)Tui.Driver).SetBufferSize(80, 40); Tui.Top.Frame = new(0, 0, 80, 40); Pump();
        List.SelectedItem = last ? Rows.Length - 1 : 0; List.SetFocus(); Pump(); var key = Rows[List.SelectedItem].Key;
        ((FakeDriver)Tui.Driver).SetBufferSize(50, 20); Tui.Top.Frame = new(0, 0, 50, 20); Pump();
        Assert.Equal(key, Rows[List.SelectedItem].Key);
        Assert.InRange(List.SelectedItem, List.TopItem, List.TopItem + List.Bounds.Height - 1);
    }

    [Fact]
    public void Ordinary_layout_does_not_snap_a_manually_scrolled_view_back_to_selection()
    {
        Select("tool:read"); Pump(); List.TopItem = 0; Pump(); Assert.Equal(0, List.TopItem);
    }

    [Fact]
    public void Additional_tool_and_server_metadata_is_bounded_with_visible_omitted_counts()
    {
        for (var i = 0; i < 120; i++) _registry.RegisterAsync(new Probe("custom_" + i)).GetAwaiter().GetResult();
        _shell.Capabilities.Configure(() => _config, _registry, () => Enumerable.Range(0, 40).Select(index => new CliMcpStatus("fixture-" + index, "connected", [])).ToArray());
        Until(() => Rows.Any(row => row.Text.StartsWith("8 MCP statuses omitted")));
        Assert.Contains(Rows, row => row.Text.StartsWith("21 additional registered tools omitted"));
        Assert.True(Rows.Length <= CliToolCatalog.Builtins.Count + 137);
    }

    private sealed class Probe(string id) : ITool
    {
        internal int Calls; public string Id => id; public string Description => "Fixture"; public JsonSchema Parameters => new();
        public Task<ToolResult> ExecuteAsync(string args, ToolContext context) { Calls++; return Task.FromResult(new ToolResult()); }
    }
}
