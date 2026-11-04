using System.Reflection;
using Automaton.Cli.Pages;
using Automaton.Cli.Shell;
using Automaton.Cli.Widgets;
using Automaton.Core.Interfaces;
using Terminal.Gui;
using Xunit;
using Tui = Terminal.Gui.Application;

namespace Automaton.Cli.Tests;

[Collection("Tui")]
public sealed class RuntimeWidgetEditingTests : IDisposable
{
    private readonly SynchronizationContext? _previous = SynchronizationContext.Current;
    private readonly AppShell _shell;
    public RuntimeWidgetEditingTests()
    {
        Tui.Init(new FakeDriver()); _shell = new(); _shell.InitializeUi(); Pump();
        SynchronizationContext.SetSynchronizationContext(_previous);
    }
    public void Dispose() { _shell.Dispose(); Tui.Shutdown(); SynchronizationContext.SetSynchronizationContext(_previous); }
    private static void Pump() { for (var i = 0; i < 4; i++) { Tui.MainLoop.MainIteration(); Tui.Top.LayoutSubviews(); } }
    private static async Task<T> Result<T>(Task<T> task)
    {
        var end = DateTime.UtcNow.AddSeconds(3);
        while (!task.IsCompleted && DateTime.UtcNow < end) { Pump(); Thread.Sleep(1); }
        return await task.WaitAsync(TimeSpan.FromSeconds(1));
    }
    private T Widget<T>() where T : View
    {
        var host = (View)typeof(ChatPage).GetField("_widgetHost", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_shell.Chat)!;
        return host.Subviews.OfType<T>().Single();
    }
    private Task<UiWidgetSnapshot> Create(string type) => Result(_shell.Chat.CreateRuntimeWidgetAsync(new()
    { Id = "fixture", Type = type, Text = "", Width = 18, Height = type == "textarea" ? 3 : 1 }));
    private Task<UiWidgetSnapshot> Snapshot() => Read();
    private async Task<UiWidgetSnapshot> Read() => Assert.Single(await Result(_shell.Chat.ListRuntimeWidgetsAsync()));
    private static void Press(Key key) { Tui.Top.ProcessKey(new(key, new())); Pump(); }

    [Fact]
    public async Task Checkbox_events_report_the_new_value_and_sparse_updates_keep_the_user_choice()
    {
        await Create("checkbox"); var check = Widget<CheckBox>(); check.SetFocus();
        Assert.True(check.ProcessKey(new(Key.Space, new()))); Pump();
        var snapshot = await Snapshot();
        Assert.True(snapshot.IsChecked); Assert.Equal("checked", snapshot.LastEvent); Assert.Equal(1, snapshot.EventCount);
        var updated = await Result(_shell.Chat.UpdateRuntimeWidgetAsync("fixture", new() { Width = 20 }));
        Assert.True(updated.IsChecked);
        Assert.True(check.ProcessKey(new(Key.Space, new()))); Pump();
        snapshot = await Snapshot();
        Assert.False(snapshot.IsChecked); Assert.Equal("unchecked", snapshot.LastEvent); Assert.Equal(2, snapshot.EventCount);
    }

    [Theory]
    [InlineData("label")]
    [InlineData("button")]
    [InlineData("checkbox")]
    [InlineData("textfield")]
    [InlineData("textarea")]
    [InlineData("frame")]
    public async Task Requested_geometry_matches_the_live_control_and_survives_text_updates(string type)
    {
        var created = await Result(_shell.Chat.CreateRuntimeWidgetAsync(new()
        { Id = "fixture", Type = type, Text = "Short", X = 1, Y = 2, Width = 18, Height = 3 }));
        var view = Widget<View>();
        Assert.Equal(new Rect(created.X, created.Y, created.Width, created.Height), view.Frame);
        var updated = await Result(_shell.Chat.UpdateRuntimeWidgetAsync("fixture", new() { Text = "Replacement", Width = 22 }));
        Assert.Equal(new Rect(updated.X, updated.Y, updated.Width, updated.Height), view.Frame);
    }

    [Theory]
    [InlineData(Key.Enter)]
    [InlineData(Key.Space)]
    public async Task Button_keyboard_activation_reports_exactly_one_click_without_typing_into_chat(Key key)
    {
        await Create("button"); var button = Widget<Button>(); button.SetFocus(); Pump();
        Press(key);
        var snapshot = await Snapshot();
        Assert.Equal("clicked", snapshot.LastEvent); Assert.Equal(1, snapshot.EventCount);
        Assert.True(button.HasFocus);
        Assert.Empty(Find(_shell.Chat.Root).OfType<ComposerView>().Single().Text);
    }

    [Theory]
    [InlineData(Key.Enter)]
    [InlineData(Key.Space)]
    public async Task Checkbox_keyboard_activation_keeps_focus_and_does_not_type_into_chat(Key key)
    {
        await Create("checkbox"); var check = Widget<CheckBox>(); check.SetFocus(); Pump();
        Press(key);
        Assert.True(check.Checked); Assert.True(check.HasFocus);
        Assert.Empty(Find(_shell.Chat.Root).OfType<ComposerView>().Single().Text);
        Assert.Equal("checked", (await Snapshot()).LastEvent);
    }

    [Theory]
    [InlineData("textfield")]
    [InlineData("textarea")]
    public async Task Typing_belongs_to_the_focused_widget_editor(string type)
    {
        await Create(type); var editor = type == "textfield" ? (View)Widget<TextField>() : Widget<TextView>();
        editor.SetFocus(); Pump();
        Press((Key)'x');
        Assert.True(editor.HasFocus);
        Assert.Equal("x", (await Snapshot()).Text);
        Assert.Empty(Find(_shell.Chat.Root).OfType<ComposerView>().Single().Text);
    }

    [Theory]
    [InlineData("textfield")]
    [InlineData("textarea")]
    public async Task Tab_moves_out_of_a_widget_editor_without_inserting_text(string type)
    {
        await Create(type); var editor = type == "textfield" ? (View)Widget<TextField>() : Widget<TextView>();
        editor.SetFocus(); Pump(); Press(Key.Tab);
        Assert.False(editor.HasFocus);
        Assert.Equal("", (await Snapshot()).Text);
    }

    [Theory]
    [InlineData("textfield")]
    [InlineData("textarea")]
    public async Task Layout_only_updates_preserve_the_editing_position(string type)
    {
        await Create(type);
        if (type == "textfield")
        {
            var editor = Widget<TextField>(); editor.Text = "abcdef"; editor.SetFocus(); editor.CursorPosition = 2;
            await Result(_shell.Chat.UpdateRuntimeWidgetAsync("fixture", new() { Width = 24 }));
            Assert.Equal(2, editor.CursorPosition);
        }
        else
        {
            var editor = Widget<TextView>(); editor.Text = "abcdef"; editor.SetFocus(); editor.CursorPosition = new(2, 0);
            await Result(_shell.Chat.UpdateRuntimeWidgetAsync("fixture", new() { Width = 24 }));
            Assert.Equal(new Point(2, 0), editor.CursorPosition);
        }
    }

    [Theory]
    [InlineData("textfield")]
    [InlineData("textarea")]
    public async Task Changing_layout_preserves_unspecified_user_text(string type)
    {
        await Create(type);
        const string edit = "User edit α 😀";
        if (type == "textfield") Widget<TextField>().Text = edit; else Widget<TextView>().Text = edit;
        var updated = await Result(_shell.Chat.UpdateRuntimeWidgetAsync("fixture", new() { Width = 24, IsReadOnly = true }));
        Assert.Equal(edit, updated.Text); Assert.True(updated.IsReadOnly);
        updated = await Result(_shell.Chat.UpdateRuntimeWidgetAsync("fixture", new() { Text = "Explicit replacement" }));
        Assert.Equal("Explicit replacement", updated.Text);
    }

    private static IEnumerable<View> Find(View root) => root.Subviews.SelectMany(child => new[] { child }.Concat(Find(child)));
}
