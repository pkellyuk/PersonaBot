using System.Reflection;
using Automaton.Cli.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Microsoft.Data.Sqlite;
using Terminal.Gui;
using Xunit;
using Tui = Terminal.Gui.Application;

namespace Automaton.Cli.Tests;

[Collection("Tui")]
public sealed class SettingsCategoryTests : IDisposable
{
    private readonly string? _savedPrompt = CliPromptTemplates.Read();
    private readonly SynchronizationContext? _context = SynchronizationContext.Current;
    public SettingsCategoryTests() { Tui.Init(new FakeDriver()); SynchronizationContext.SetSynchronizationContext(_context); SetPrompt(null); }
    public void Dispose() { SetPrompt(_savedPrompt); ConfigDatabase.Instance.Execute("DELETE FROM Config WHERE Key='cli-settings-atomic-probe'"); Tui.Shutdown(); SynchronizationContext.SetSynchronizationContext(_context); }
    private static void SetPrompt(string? text)
    {
        ConfigDatabase.Instance.Execute("DELETE FROM Settings WHERE Key=@key", new SqliteParameter("@key", CliPromptTemplates.Key));
        if (text != null) ConfigDatabase.Instance.Execute("INSERT INTO Settings (Key,Value,UpdatedAt) VALUES (@key,@text,@at)",
            new SqliteParameter("@key", CliPromptTemplates.Key), new SqliteParameter("@text", text), new SqliteParameter("@at", DateTime.UtcNow.ToString("O")));
    }
    private static T Field<T>(object form, string name) => (T)form.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(form)!;
    private static IEnumerable<View> Descendants(View view) => view.Subviews.SelectMany(child => new[] { child }.Concat(Descendants(child)));
    private static void Click(View view, string caption)
    {
        var button = Descendants(view).OfType<Button>().Single(item => item.Text.ToString() == caption);
        button.ProcessKey(new KeyEvent(Key.Enter, new KeyModifiers()));
    }
    private static (SettingsDialog Form, View View) Form(int width = 80, int height = 24)
    {
        var form = new SettingsDialog(CliConfigurationEditTests.Configuration(), new(), new(), "test.db", promptEdit: CliPromptTemplates.BeginEdit());
        var view = form.BuildView(); Tui.Top.Width = width; Tui.Top.Height = height; Tui.Top.Add(view);
        for (var i = 0; i < 3; i++) { Tui.Top.LayoutSubviews(); Tui.MainLoop.MainIteration(); }
        return (form, view);
    }

    [Theory]
    [InlineData(50, 20)]
    [InlineData(80, 24)]
    [InlineData(120, 32)]
    public void Categorized_settings_use_the_available_width_with_a_persistent_save_button(int width, int height)
    {
        var (form, view) = Form(width, height);
        var tabs = Descendants(view).OfType<TabView>().Single();
        Assert.Equal(new[] { "General", "Permissions", "Providers", "Model options", "Prompts", "Connection", "Logging", "Device" }, tabs.Tabs.Select(tab => tab.Text.ToString()));
        Assert.True(tabs.Frame.Width <= view.Bounds.Width);
        var save = Descendants(view).OfType<Button>().Single(button => button.Text.ToString() == "Save");
        Assert.True(save.CanFocus); Assert.True(save.SuperView.Frame.Bottom <= view.Bounds.Height);
        Assert.DoesNotContain(Descendants(view).OfType<ScrollView>(), scroll => scroll.ContentSize.Width > width);
        foreach (var tab in tabs.Tabs)
        {
            tabs.SelectedTab = tab;
            for (var i = 0; i < 3; i++) { Tui.Top.LayoutSubviews(); Tui.MainLoop.MainIteration(); }
            foreach (var field in Descendants(view).OfType<TextField>())
            {
                var parents = new List<string>(); for (View? current = field; current != null; current = current.SuperView) parents.Add($"{current.GetType().Name}:{current.Frame}");
                Assert.True(field.Frame.Width > 0, $"{tab.Text}: {string.Join(" / ", parents)}");
                Assert.True(field.Frame.Right <= field.SuperView.Bounds.Width, $"{tab.Text}: field={field.Frame} parent={field.SuperView.Bounds}");
            }
        }
    }

    [Fact]
    public void Prompt_edit_is_a_draft_until_the_host_accepts_Save_and_Reset_only_clears_the_draft()
    {
        SetPrompt("Original instructions"); var (form, view) = Form();
        Field<TextView>(form, "_promptField").Text = "Changed instructions";
        Assert.Equal("Original instructions", CliPromptTemplates.Read());
        Click(view, "Save"); Assert.Equal("Changed instructions", form.Result!.PromptEdit!.Edited);
        Assert.Equal("Original instructions", form.Result.PromptEdit.Original);
        Assert.Equal("Original instructions", CliPromptTemplates.Read());
        var (reset, resetView) = Form();
        var tabs = Descendants(resetView).OfType<TabView>().Single(); tabs.SelectedTab = tabs.Tabs.Single(tab => tab.Text.ToString() == "Prompts");
        Tui.Top.LayoutSubviews(); Click(resetView, "Reset default"); Click(resetView, "Save");
        Assert.Equal("", reset.Result!.PromptEdit!.Edited); Assert.Equal("Original instructions", CliPromptTemplates.Read());
    }

    [Theory]
    [InlineData(50, "Prompts", "_promptField")]
    [InlineData(80, "Prompts", "_promptField")]
    [InlineData(50, "Model options", "_providerParametersField")]
    [InlineData(80, "Model options", "_providerParametersField")]
    public void Multiline_settings_accept_native_Unicode_key_pairs_without_corrupting_the_draft(int width, string category, string name)
    {
        SetPrompt("Saved original");
        var (form, view) = Form(width, 24);
        var tabs = Descendants(view).OfType<TabView>().Single();
        tabs.SelectedTab = tabs.Tabs.Single(tab => tab.Text.ToString() == category);
        Tui.Top.LayoutSubviews();
        var field = Field<TextView>(form, name);
        field.Text = ""; field.SetFocus();
        void Press(Key key)
        {
            var input = new KeyEvent(key, new());
            if (!Tui.Top.ProcessHotKey(input)) Tui.Top.ProcessKey(input);
            Tui.Top.LayoutSubviews(); Tui.MainLoop.MainIteration();
        }
        Press((Key)'α'); Press(Key.Enter);
        Press((Key)0xd83d); Press((Key)0xde00);
        field.Redraw(field.Bounds);
        var expected = "α" + Environment.NewLine + "😀";
        Assert.Equal(expected, field.Text.ToString());
        Assert.Equal("Saved original", CliPromptTemplates.Read());
        if (category == "Prompts")
        {
            Click(view, "Save");
            Assert.Equal(expected, form.Result!.PromptEdit!.Edited);
            Assert.Equal("Saved original", CliPromptTemplates.Read());
        }
    }

    [Fact]
    public void Focusing_a_low_provider_field_scrolls_it_into_view_and_returning_to_the_list_reveals_the_top()
    {
        var (form, view) = Form(50, 20);
        var tabs = Descendants(view).OfType<TabView>().Single(); tabs.SelectedTab = tabs.Tabs.Single(tab => tab.Text.ToString() == "Providers");
        for (var i = 0; i < 3; i++) { Tui.Top.LayoutSubviews(); Tui.MainLoop.MainIteration(); }
        var scroll = Descendants(view).OfType<ScrollView>().Single();
        Field<TextField>(form, "_providerMaxContextField").SetFocus(); Assert.True(scroll.ContentOffset.Y < 0);
        Field<ListView>(form, "_providerListView").SetFocus(); Assert.Equal(0, scroll.ContentOffset.Y);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("65536")]
    [InlineData("invalid")]
    public void Invalid_active_connection_ports_do_not_produce_a_save_result(string port)
    {
        var (form, view) = Form(); Field<RadioGroup>(form, "_remoteModeRadioGroup").SelectedItem = (int)ConnectionMode.Master;
        Field<TextField>(form, "_remoteSharedKeyField").Text = "fixture-key";
        Field<TextField>(form, "_remoteListenPortField").Text = port; Click(view, "Save"); Assert.Null(form.Result);
    }

    [Fact]
    public void General_defaults_validate_before_exposing_a_save_result()
    {
        var (form, view) = Form(); Field<TextField>(form, "_temperatureField").Text = "NaN";
        Click(view, "Save"); Assert.Null(form.Result);
        Field<TextField>(form, "_temperatureField").Text = "0.35";
        Field<TextField>(form, "_maxTokensField").Text = "2048";
        Click(view, "Save"); Assert.Equal(2048, form.Result!.Config!.Llm.MaxTokens); Assert.Equal(0.35, form.Result.Config.Llm.Temperature);
    }

    [Fact]
    public void Prompt_conflicts_refuse_configuration_changes_and_no_op_edits_preserve_a_concurrent_prompt()
    {
        SetPrompt("first"); var edit = CliPromptTemplates.BeginEdit(); SetPrompt("concurrent");
        var original = CliConfigurationEditTests.Configuration(); var live = CliConfigurationEdit.Clone(original); var changed = CliConfigurationEdit.Clone(original); changed.Theme = "Grape";
        var service = new ProbeConfig(original);
        Assert.Throws<InvalidOperationException>(() => CliConfigurationEdit.Save(service, live, original, changed, edit with { Edited = "mine" }));
        Assert.Equal("Dark", live.Theme); Assert.Equal(0, service.Saves); Assert.Equal("concurrent", CliPromptTemplates.Read());
        CliConfigurationEdit.Save(service, live, original, changed, edit);
        Assert.Equal("Grape", live.Theme); Assert.Equal("concurrent", CliPromptTemplates.Read());
    }

    [Fact]
    public void Failed_configuration_write_rolls_back_prompt_and_database_changes_without_applying_runtime_values()
    {
        SetPrompt("before"); var edit = CliPromptTemplates.BeginEdit();
        var original = CliConfigurationEditTests.Configuration(); var live = CliConfigurationEdit.Clone(original); var edited = CliConfigurationEdit.Clone(original); edited.Theme = "Grape";
        var service = new ProbeConfig(original) { Fail = true };
        Assert.Throws<IOException>(() => CliConfigurationEdit.Save(service, live, original, edited, edit with { Edited = "after" }));
        Assert.Equal("before", CliPromptTemplates.Read()); Assert.Equal("Dark", live.Theme);
        Assert.Empty(ConfigDatabase.Instance.Query("SELECT Value FROM Config WHERE Key='cli-settings-atomic-probe'"));
    }

    [Fact]
    public void Custom_instructions_refresh_without_duplicating_or_removing_saved_system_memory()
    {
        var memory = new Message { Id = "memory", Role = "system", Content = "[Compressed shorthand context] retained memory" };
        var user = new Message { Id = "user", Role = "user", Content = "Saved input" };
        var context = new ToolContext { ProjectId = "p", ProjectName = "Project", ProjectPath = "C:/project", Directory = "C:/project", Messages = [memory, user] };
        SetPrompt("Use [PROJECTNAME] at [PROJECTDIRECTORY]"); CliPromptTemplates.Apply(context); CliPromptTemplates.Apply(context);
        var prompt = Assert.Single(context.Messages, item => item.Id == CliPromptTemplates.MessageId);
        Assert.Equal("Use Project at C:/project", prompt.Content); Assert.Same(memory, context.Messages[0]); Assert.Contains(user, context.Messages);
        SetPrompt("New instructions"); CliPromptTemplates.Apply(context);
        Assert.Equal("New instructions", Assert.Single(context.Messages, item => item.Id == CliPromptTemplates.MessageId).Content);
        SetPrompt(null); CliPromptTemplates.Apply(context); Assert.Equal(new[] { memory, user }, context.Messages);
    }

    private sealed class ProbeConfig(AppConfig stored) : IConfigService
    {
        internal bool Fail; internal int Saves;
        public AppConfig LoadConfig(string? directory = null) => CliConfigurationEdit.Clone(stored);
        public AppConfig LoadOrCreateConfig(string? directory = null) => LoadConfig(directory);
        public void SaveConfig(AppConfig config, string? directory = null)
        {
            Saves++; ConfigDatabase.Instance.Execute("INSERT OR REPLACE INTO Config (Key,Value,UpdatedAt) VALUES ('cli-settings-atomic-probe','written',@at)", new SqliteParameter("@at", DateTime.UtcNow.ToString("O")));
            if (Fail) throw new IOException("Simulated save failure");
        }
        public string GetConfigPath() => "test.db";
        public string GetCachedConfigPath() => "test.db";
    }
}
